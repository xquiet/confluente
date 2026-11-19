// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// Base for every log destination. A sink is an <see cref="ILoggerProvider"/>,
/// so the same instance serves the gateway's own loggers and the ASP.NET
/// host's framework loggers; each sink filters on its own minimum level.
/// </summary>
/// <remarks>
/// An event a sink cannot deliver — the journal socket is gone, syslog is
/// unreachable, the queue overflowed, a write threw — is diverted to the
/// <see cref="Fallback"/> text file instead of being lost. The file also gets
/// one line when the sink degrades and one when it recovers, so a gap in the
/// journal or on the syslog server can be explained from the file alone.
/// </remarks>
public abstract class LogSink : ILoggerProvider
{
    private long _lost;
    private long _diverted;
    private long _divertedSinceDegraded;
    private int _degraded;

    /// <summary>Creates a sink.</summary>
    /// <param name="minLevel">Lowest level this sink writes.</param>
    /// <param name="incidents">Whether <see cref="LogCategories.Incidents"/> events reach it.</param>
    protected LogSink(LogLevel minLevel, bool incidents)
    {
        MinLevel = minLevel;
        Incidents = incidents;
    }

    /// <summary>Lowest level this sink writes.</summary>
    public LogLevel MinLevel { get; }

    /// <summary>Whether incident events reach this sink.</summary>
    public bool Incidents { get; }

    /// <summary>Short description for the startup line, e.g. <c>syslog tls://logs:6514</c>.</summary>
    public abstract string Description { get; }

    /// <summary>
    /// Where undeliverable events go; null when there is no fallback (the
    /// fallback file itself, or <c>fallback: off</c>).
    /// </summary>
    public FileSink? Fallback { get; private set; }

    // The fallback is also a configured sink: an event it already accepted
    // on its own must not be written to it a second time.
    private bool _fallbackIsSink;

    /// <summary>Events that could not be delivered and had no fallback, or whose fallback write failed too.</summary>
    public long Lost => Interlocked.Read(ref _lost);

    /// <summary>Events delivered to <see cref="Fallback"/> instead of this sink.</summary>
    public long Diverted => Interlocked.Read(ref _diverted);

    /// <summary>Whether the last delivery attempt failed and events are being diverted.</summary>
    public bool Degraded => Volatile.Read(ref _degraded) == 1;

    /// <summary>
    /// Sets the fallback file. <paramref name="alsoConfiguredSink"/> marks a
    /// fallback that is one of the configured sinks (same path), so events it
    /// already wrote are not duplicated.
    /// </summary>
    public void UseFallback(FileSink? fallback, bool alsoConfiguredSink)
    {
        Fallback = ReferenceEquals(fallback, this) ? null : fallback;
        _fallbackIsSink = alsoConfiguredSink;
    }

    /// <summary>Whether an event of this category and level is written.</summary>
    public bool Accepts(string category, LogLevel level) =>
        level != LogLevel.None && level >= MinLevel
        && (Incidents || category != LogCategories.Incidents);

    /// <summary>Writes one event. Called only for accepted events; may throw.</summary>
    public abstract void Emit(LogRecord record);

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new SinkLogger(this, categoryName);

    /// <summary>Flushes and releases the sink.</summary>
    public virtual void Dispose() => GC.SuppressFinalize(this);

    /// <summary>
    /// Routes an undeliverable event to the fallback file. The first one
    /// after a healthy period is preceded by a notice naming this sink and
    /// the reason. Never throws.
    /// </summary>
    protected internal void Divert(LogRecord record, string reason)
    {
        var fallback = Fallback;
        if (fallback is null)
        {
            Interlocked.Increment(ref _lost);
            return;
        }
        if (Interlocked.Exchange(ref _degraded, 1) == 0)
            WriteFallback(fallback, Notice(LogLevel.Warning,
                $"{Description} unavailable ({reason}) — writing its events here until it recovers"));
        Interlocked.Increment(ref _divertedSinceDegraded);
        if (_fallbackIsSink && fallback.Accepts(record.Category, record.Level))
        {
            Interlocked.Increment(ref _diverted);
            return;
        }
        if (WriteFallback(fallback, record, diverted: true)) Interlocked.Increment(ref _diverted);
        else Interlocked.Increment(ref _lost);
    }

    /// <summary>
    /// Marks a successful delivery; after a degraded period, writes a
    /// recovery notice to the fallback file. Never throws.
    /// </summary>
    protected internal void Delivered()
    {
        if (Volatile.Read(ref _degraded) == 0 || Interlocked.Exchange(ref _degraded, 0) == 0) return;
        var n = Interlocked.Exchange(ref _divertedSinceDegraded, 0);
        if (Fallback is { } fallback)
            WriteFallback(fallback, Notice(LogLevel.Information,
                $"{Description} recovered; {n} event(s) were written here meanwhile"));
    }

    private static LogRecord Notice(LogLevel level, string message) =>
        new(DateTimeOffset.Now, level, LogCategories.Gateway, message, [], null);

    // The fallback writes what the failed sink would have written: its own
    // level filter does not apply.
    private static bool WriteFallback(FileSink fallback, LogRecord record, bool diverted = false)
    {
        try
        {
            if (diverted) fallback.EmitDiverted(record);
            else fallback.Emit(record);
            return true;
        }
        catch (Exception) { return false; }
    }

    private sealed class SinkLogger(LogSink sink, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => sink.Accepts(category, logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!sink.Accepts(category, logLevel)) return;
            // Logging is bookkeeping: a sink that cannot format or write must
            // never fail the request that raised the event.
            LogRecord record;
            try { record = LogRecord.From(category, logLevel, state, exception, formatter, DateTimeOffset.Now); }
            catch (Exception)
            {
                Interlocked.Increment(ref sink._lost);
                return;
            }
            try { sink.Emit(record); }
            catch (Exception ex) { sink.Divert(record, ex.Message); }
        }
    }
}

/// <summary>An event queued for a background sender, with its encoded frame.</summary>
/// <param name="Record">The event — kept so an undeliverable one can be diverted.</param>
/// <param name="Frame">The bytes to send.</param>
public readonly record struct PendingEvent(LogRecord Record, byte[] Frame);

/// <summary>
/// Bounded hand-off from the logging call to a background sender. The caller
/// never blocks: an item that cannot be queued (full) or sent (the send
/// threw, or shutdown came first) is reported to <c>onLost</c>, which the
/// sinks route to the fallback file. An unreachable syslog server or a
/// stalled journal costs a detour, never request latency.
/// </summary>
/// <typeparam name="T">Queued item.</typeparam>
public sealed class BackgroundQueue<T> : IDisposable
{
    private readonly Channel<T> _channel;
    private readonly Func<T, CancellationToken, Task> _send;
    private readonly Action<T, string> _onLost;
    private readonly Action _onDelivered;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;

    /// <summary>Starts the background sender.</summary>
    /// <param name="send">Delivers one item; an exception reports it lost.</param>
    /// <param name="onLost">Receives each item that was not delivered, with the reason.</param>
    /// <param name="onDelivered">Called after each successful send.</param>
    /// <param name="capacity">Items buffered before new ones are reported lost.</param>
    public BackgroundQueue(Func<T, CancellationToken, Task> send, Action<T, string>? onLost = null,
        Action? onDelivered = null, int capacity = 10_000)
    {
        _send = send;
        _onLost = onLost ?? ((_, _) => { });
        _onDelivered = onDelivered ?? (() => { });
        _channel = Channel.CreateBounded<T>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropWrite },
            item => _onLost(item, "queue full"));
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Queues an item without blocking.</summary>
    public void Enqueue(T item)
    {
        // In DropWrite mode a full channel still accepts (and reports the item
        // through the drop callback); TryWrite fails only once Dispose has
        // completed the writer. Report rather than vanish.
        if (!_channel.Writer.TryWrite(item)) _onLost(item, "shutting down");
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(_cts.Token))
            {
                try
                {
                    await _send(item, _cts.Token);
                    _onDelivered();
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    _onLost(item, "shutdown before delivery");
                    return;
                }
                catch (Exception ex) { _onLost(item, ex.Message); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Stops accepting items and gives the sender up to two seconds to drain
    /// what is queued — long enough for a fatal startup message to reach
    /// syslog, short enough that a dead server cannot hang shutdown. Whatever
    /// is still queued after that is reported lost (to the fallback file).
    /// </summary>
    public void Dispose()
    {
        _channel.Writer.TryComplete();
        if (_pump.Wait(TimeSpan.FromSeconds(2))) return;
        // The token source is cancelled, never disposed: a pump still inside
        // a send reads its token, and a disposed source would turn that into
        // an ObjectDisposedException.
        _cts.Cancel();
        _pump.Wait(TimeSpan.FromMilliseconds(500));
        while (_channel.Reader.TryRead(out var item)) _onLost(item, "shutdown before delivery");
    }
}

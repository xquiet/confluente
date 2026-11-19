// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// Category names the gateway logs under. Sinks key formatting and the
/// incident opt-in off these; anything else (<c>Microsoft.*</c>) is framework
/// output.
/// </summary>
public static class LogCategories
{
    /// <summary>Startup, configuration, failovers, upstream errors.</summary>
    public const string Gateway = "Confluente";

    /// <summary>The one-line-per-served-request summary.</summary>
    public const string Requests = "Confluente.Requests";

    /// <summary>
    /// One event per <c>incidents.jsonl</c> row. A sink receives these only
    /// when it sets <c>incidents: true</c>, because the gateway category
    /// already carries a human line for most of them.
    /// </summary>
    public const string Incidents = "Confluente.Incidents";
}

/// <summary>
/// One log event, normalized for the sinks: message and field values already
/// scrubbed of credential-shaped text, field names in snake_case.
/// </summary>
/// <param name="Timestamp">When the event was raised.</param>
/// <param name="Level">Severity.</param>
/// <param name="Category">Logger category — see <see cref="LogCategories"/>.</param>
/// <param name="Message">Human-readable text, scrubbed.</param>
/// <param name="Fields">Structured fields (snake_case name, non-null value).</param>
/// <param name="Exception">Scrubbed exception text, or null.</param>
public sealed record LogRecord(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    string Message,
    IReadOnlyList<KeyValuePair<string, object>> Fields,
    string? Exception)
{
    /// <summary>
    /// Builds a record from what <see cref="ILogger.Log{TState}"/> received.
    /// Structured state — a message template's arguments or a
    /// <see cref="LogEvent"/> — becomes <see cref="Fields"/>; nulls are dropped.
    /// </summary>
    /// <remarks>
    /// Scrubbing happens here, once, for every sink. Log lines can now leave
    /// the machine (remote syslog), so an upstream body echoing a key must not
    /// depend on each call site remembering to scrub it.
    /// </remarks>
    public static LogRecord From<TState>(string category, LogLevel level, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter, DateTimeOffset now)
    {
        // One ILogger.Log call reaches every sink in turn, on this thread,
        // with the same state. Reusing the record makes it one event across
        // sinks: the same timestamp everywhere, and one fallback line when
        // several sinks fail to deliver it. The 50 ms bound keeps a later,
        // separate call with an equal state from being mistaken for it.
        if (t_record is { } last && last.Category == category && last.Level == level
            && ReferenceEquals(t_exception, exception)
            && t_state is TState previous && EqualityComparer<TState>.Default.Equals(previous, state)
            && (now - last.Timestamp).Duration() < TimeSpan.FromMilliseconds(50))
            return last;
        var record = Build(category, level, state, exception, formatter, now);
        t_state = state;
        t_exception = exception;
        t_record = record;
        return record;
    }

    [ThreadStatic] private static object? t_state;
    [ThreadStatic] private static Exception? t_exception;
    [ThreadStatic] private static LogRecord? t_record;

    private static LogRecord Build<TState>(string category, LogLevel level, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter, DateTimeOffset now)
    {
        var fields = new List<KeyValuePair<string, object>>();
        if (state is IReadOnlyList<KeyValuePair<string, object?>> kvs)
            foreach (var (key, value) in kvs)
            {
                if (value is null || key == "{OriginalFormat}") continue;
                fields.Add(new(SnakeCase(key), value is string s ? SecretScrub.Scrub(s) : value));
            }
        return new LogRecord(now, level, category, SecretScrub.Scrub(formatter(state, exception)), fields,
            exception is null ? null : SecretScrub.Scrub(exception.ToString()));
    }

    /// <summary>Lowercase level name: trace, debug, info, warning, error, critical.</summary>
    public static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warning",
        LogLevel.Error => "error",
        LogLevel.Critical => "critical",
        _ => "none"
    };

    /// <summary>
    /// Syslog severity (RFC 5424 §6.2.1) for a level: critical 2, error 3,
    /// warning 4, info 6, debug/trace 7. journald's PRIORITY uses the same scale.
    /// </summary>
    public static int Severity(LogLevel level) => level switch
    {
        LogLevel.Critical => 2,
        LogLevel.Error => 3,
        LogLevel.Warning => 4,
        LogLevel.Information => 6,
        _ => 7
    };

    /// <summary>
    /// Text form of a field value: invariant culture, lowercase booleans,
    /// lists joined with commas.
    /// </summary>
    public static string FormatValue(object value) => value switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        System.Collections.IEnumerable e => string.Join(",", e.Cast<object?>().Where(o => o != null).Select(o => FormatValue(o!))),
        _ => value.ToString() ?? ""
    };

    /// <summary>
    /// <c>RequestId</c> → <c>request_id</c>; already-snake names pass through.
    /// Framework message templates use PascalCase; the gateway's own fields
    /// are snake_case, matching the ledger.
    /// </summary>
    public static string SnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_' && !char.IsUpper(name[i - 1])) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Structured log state: a ready-made message plus named fields. Passed as
/// the <c>TState</c> of <see cref="ILogger.Log{TState}"/> so sinks that carry
/// fields (journald, RFC 5424 structured data, JSON) get them, while the
/// console prints only <see cref="Message"/>.
/// </summary>
/// <remarks>
/// Preferred over message templates for the gateway's own events: templates
/// render a null argument as "(null)" and force every number through the
/// template's formatting, while these messages are written exactly as the
/// console has always shown them.
/// </remarks>
public sealed class LogEvent : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly KeyValuePair<string, object?>[] _fields;

    /// <summary>Creates an event.</summary>
    /// <param name="message">The human-readable line.</param>
    /// <param name="fields">Named fields; null values are dropped by the sinks.</param>
    public LogEvent(string message, (string Key, object? Value)[] fields)
    {
        Message = message;
        _fields = fields.Select(f => new KeyValuePair<string, object?>(f.Key, f.Value)).ToArray();
    }

    /// <summary>The human-readable line.</summary>
    public string Message { get; }

    /// <inheritdoc/>
    public int Count => _fields.Length;

    /// <inheritdoc/>
    public KeyValuePair<string, object?> this[int index] => _fields[index];

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)_fields).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    public override string ToString() => Message;
}

/// <summary>
/// Shorthands for logging a <see cref="LogEvent"/> at a given level.
/// </summary>
public static class LogEventExtensions
{
    /// <summary>Logs <paramref name="message"/> with structured <paramref name="fields"/>.</summary>
    public static void Event(this ILogger log, LogLevel level, string message, params (string Key, object? Value)[] fields)
    {
        if (!log.IsEnabled(level)) return;
        log.Log(level, default, new LogEvent(message, fields), null, static (s, _) => s.Message);
    }

    /// <summary>Information-level <see cref="Event"/>.</summary>
    public static void Info(this ILogger log, string message, params (string Key, object? Value)[] fields) =>
        log.Event(LogLevel.Information, message, fields);

    /// <summary>Warning-level <see cref="Event"/>.</summary>
    public static void Warn(this ILogger log, string message, params (string Key, object? Value)[] fields) =>
        log.Event(LogLevel.Warning, message, fields);

    /// <summary>Error-level <see cref="Event"/>.</summary>
    public static void Error(this ILogger log, string message, params (string Key, object? Value)[] fields) =>
        log.Event(LogLevel.Error, message, fields);

    /// <summary>Critical-level <see cref="Event"/>.</summary>
    public static void Critical(this ILogger log, string message, params (string Key, object? Value)[] fields) =>
        log.Event(LogLevel.Critical, message, fields);
}

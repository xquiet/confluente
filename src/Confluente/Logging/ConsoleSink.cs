// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// The terminal format the gateway has always printed: <c>[confluente] …</c>
/// lines, warnings and errors on stderr, the rest on stdout. The default when
/// the gateway is not running under systemd.
/// </summary>
public sealed class ConsoleSink : LogSink
{
    private readonly TextWriter _out;
    private readonly TextWriter _err;
    private readonly object _lock = new();

    /// <summary>Creates a console sink.</summary>
    /// <param name="minLevel">Lowest level written.</param>
    /// <param name="incidents">Whether incident events are written.</param>
    /// <param name="stdout">Override for <see cref="Console.Out"/> (tests).</param>
    /// <param name="stderr">Override for <see cref="Console.Error"/> (tests).</param>
    public ConsoleSink(LogLevel minLevel, bool incidents, TextWriter? stdout = null, TextWriter? stderr = null)
        : base(minLevel, incidents)
    {
        _out = stdout ?? Console.Out;
        _err = stderr ?? Console.Error;
    }

    /// <inheritdoc/>
    public override string Description => "console";

    /// <inheritdoc/>
    public override void Emit(LogRecord record)
    {
        var line = Format(record);
        lock (_lock)
            (record.Level >= LogLevel.Warning ? _err : _out).WriteLine(line);
    }

    /// <summary>
    /// One console line. Request summaries carry the local wall-clock time
    /// (the console has no other timestamp); warnings and errors are labelled;
    /// framework events name their category.
    /// </summary>
    public static string Format(LogRecord r)
    {
        var label = r.Level switch
        {
            LogLevel.Critical or LogLevel.Error => "error: ",
            LogLevel.Warning => "warning: ",
            _ => ""
        };
        string text;
        if (r.Category == LogCategories.Requests)
            text = $"{r.Timestamp.ToLocalTime():HH:mm:ss} {label}{r.Message}";
        else if (r.Category.StartsWith(LogCategories.Gateway, StringComparison.Ordinal))
            text = label + r.Message;
        else
            text = $"{(label.Length > 0 ? label : LogRecord.LevelName(r.Level) + ": ")}{r.Category}: {r.Message}";
        return r.Exception is null ? "[confluente] " + text : $"[confluente] {text}\n{r.Exception}";
    }
}

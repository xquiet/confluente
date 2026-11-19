// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// Plain-text log file: one line per event, rotated daily and pruned with
/// the ledger's rules (<c>confluente.log</c> rolls over to
/// <c>confluente-YYYY-MM-DD.log</c>). Used two ways — as a sink in its own
/// right (<c>type: file</c>, "file mode"), and as the fallback every other
/// sink diverts to when it cannot deliver.
/// </summary>
/// <remarks>
/// The file is opened on the first event, not at startup: a fallback that is
/// never needed leaves no empty file behind, and a directory that turns out
/// unwritable fails that event (counted as lost) instead of the startup.
/// </remarks>
public sealed class FileSink : LogSink
{
    /// <summary>File name used when no path is configured.</summary>
    public const string DefaultFileName = "confluente.log";

    private readonly int _retentionDays;
    private readonly Func<DateTime>? _utcNow;
    private readonly bool _restrictDir;
    private readonly object _openLock = new();
    private JsonlLog? _log;
    // Records recently written as a fallback. Two sinks failing at once
    // divert the same record; it belongs in the file once.
    private readonly LogRecord?[] _recentDiverted = new LogRecord?[64];
    private int _nextDiverted;

    /// <summary>Creates the sink; nothing is opened until the first event.</summary>
    /// <param name="minLevel">Lowest level written.</param>
    /// <param name="incidents">Whether incident events are written.</param>
    /// <param name="path">Absolute path of the current file.</param>
    /// <param name="retentionDays">Days of rotated files kept; <c>0</c> keeps all.</param>
    /// <param name="restrictDir">
    /// Make the directory owner-only — true for the gateway's own ledger
    /// directory, false for one the user chose.
    /// </param>
    /// <param name="utcNow">Clock override for tests.</param>
    public FileSink(LogLevel minLevel, bool incidents, string path, int retentionDays,
        bool restrictDir = false, Func<DateTime>? utcNow = null)
        : base(minLevel, incidents)
    {
        FilePath = path;
        _retentionDays = retentionDays;
        _restrictDir = restrictDir;
        _utcNow = utcNow;
    }

    /// <summary>Absolute path of the current file.</summary>
    public string FilePath { get; }

    /// <inheritdoc/>
    public override string Description => $"file {FilePath}";

    /// <inheritdoc/>
    public override void Emit(LogRecord record) => Open().Append(Format(record));

    /// <summary>
    /// Writes an event another sink could not deliver, unless the same event
    /// (as diverted by a second failing sink) is already in the file.
    /// </summary>
    public void EmitDiverted(LogRecord record)
    {
        lock (_recentDiverted)
        {
            foreach (var seen in _recentDiverted)
                if (ReferenceEquals(seen, record)) return;
            _recentDiverted[_nextDiverted] = record;
            _nextDiverted = (_nextDiverted + 1) % _recentDiverted.Length;
        }
        Emit(record);
    }

    private JsonlLog Open()
    {
        if (_log is { } log) return log;
        lock (_openLock)
        {
            if (_log is null)
            {
                var ext = Path.GetExtension(FilePath);
                _log = new JsonlLog(Path.GetDirectoryName(FilePath)!, Path.GetFileNameWithoutExtension(FilePath),
                    _retentionDays, _utcNow, ext.Length > 0 ? ext : ".log", _restrictDir);
            }
            return _log;
        }
    }

    /// <summary>
    /// One text line: local timestamp with offset, level, a short source
    /// (<c>gateway</c>, <c>request</c>, <c>incident</c>, or the framework
    /// category), the message, and the exception on following lines.
    /// <c>2026-11-19 18:55:30.509 +01:00 WARNING [gateway] price for 'x' is stale</c>
    /// </summary>
    public static string Format(LogRecord r)
    {
        var source = r.Category switch
        {
            LogCategories.Requests => "request",
            LogCategories.Incidents => "incident",
            _ when r.Category.StartsWith(LogCategories.Gateway, StringComparison.Ordinal) => "gateway",
            _ => r.Category
        };
        var line = r.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)
            + " " + LogRecord.LevelName(r.Level).ToUpperInvariant() + $" [{source}] " + r.Message;
        return r.Exception is null ? line : line + "\n" + r.Exception;
    }
}

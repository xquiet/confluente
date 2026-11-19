// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// One JSON object per event, on stdout or appended to a file — the shape
/// log shippers (Vector, Fluent Bit) ingest without a parser.
/// </summary>
/// <remarks>
/// Keys: <c>ts</c> (UTC, round-trip), <c>level</c>, <c>category</c>,
/// <c>message</c>, then every structured field flattened in snake_case, then
/// <c>exception</c> when present. A field whose name collides with one of the
/// fixed keys is dropped rather than allowed to overwrite it.
/// </remarks>
public sealed class JsonSink : LogSink
{
    private static readonly HashSet<string> Reserved = ["ts", "level", "category", "message", "exception"];

    // Log files are never embedded in HTML, so the default encoder's escaping
    // of "->" and every non-ASCII character only makes lines harder to read.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string? _path;
    private readonly TextWriter? _writer;
    private readonly object _lock = new();

    /// <summary>Creates the sink.</summary>
    /// <param name="minLevel">Lowest level written.</param>
    /// <param name="incidents">Whether incident events are written.</param>
    /// <param name="path">Absolute file path, or null for stdout.</param>
    /// <param name="stdout">Override for <see cref="Console.Out"/> (tests).</param>
    public JsonSink(LogLevel minLevel, bool incidents, string? path, TextWriter? stdout = null)
        : base(minLevel, incidents)
    {
        _path = path;
        _writer = path is null ? stdout ?? Console.Out : null;
        if (path is not null) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    /// <inheritdoc/>
    public override string Description => _path is null ? "json stdout" : $"json {_path}";

    /// <inheritdoc/>
    public override void Emit(LogRecord record)
    {
        var line = Format(record);
        lock (_lock)
        {
            if (_writer is not null)
            {
                _writer.WriteLine(line);
                return;
            }
            // Open-append-close per event, like the ledger: a logrotate
            // rename is followed on the next write with no reopen signal.
            var created = !File.Exists(_path);
            File.AppendAllText(_path!, line + "\n");
            // Events carry costs, request ids and error details: owner-only,
            // the same rule as the ledger files.
            if (created && OperatingSystem.IsLinux())
                File.SetUnixFileMode(_path!, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>The JSON line for one event (no trailing newline).</summary>
    public static string Format(LogRecord r)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("ts", r.Timestamp.UtcDateTime.ToString("o"));
            w.WriteString("level", LogRecord.LevelName(r.Level));
            w.WriteString("category", r.Category);
            w.WriteString("message", r.Message);
            var seen = new HashSet<string>(Reserved);
            foreach (var (name, value) in r.Fields)
            {
                if (!seen.Add(name)) continue;
                w.WritePropertyName(name);
                WriteValue(w, value);
            }
            if (r.Exception is not null) w.WriteString("exception", r.Exception);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // Numbers and booleans stay typed so a shipper can aggregate them
    // (sum cost_usd, histogram latency_ms) without a conversion stage.
    private static void WriteValue(Utf8JsonWriter w, object value)
    {
        switch (value)
        {
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case double d when double.IsFinite(d): w.WriteNumberValue(d); break;
            case float f when float.IsFinite(f): w.WriteNumberValue(f); break;
            case decimal m: w.WriteNumberValue(m); break;
            case string s: w.WriteStringValue(s); break;
            case System.Collections.IEnumerable e:
                w.WriteStartArray();
                foreach (var item in e)
                    if (item is null) w.WriteNullValue(); else WriteValue(w, item);
                w.WriteEndArray();
                break;
            default: w.WriteStringValue(LogRecord.FormatValue(value)); break;
        }
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// Native systemd journal sink: speaks the journal's datagram protocol on
/// <c>/run/systemd/journal/socket</c>, so every event lands with its real
/// PRIORITY and each structured field as a queryable journal field
/// (<c>journalctl --user -u confluente CONFLUENTE_MODEL=glm-5.3</c>).
/// </summary>
/// <remarks>
/// Implemented on the wire protocol rather than libsystemd so the gateway
/// keeps zero native dependencies; the format is documented in
/// systemd.journal-fields(7) and the "Native Journal Protocol" page.
/// </remarks>
public sealed class JournaldSink : LogSink
{
    /// <summary>The journal's native socket.</summary>
    public const string DefaultSocket = "/run/systemd/journal/socket";

    // Datagram size is bounded by the socket send buffer; a field this long
    // is a stack trace or an upstream body, and its head is what matters.
    private const int MaxValueBytes = 48 * 1024;

    private readonly string _identifier;
    private readonly string _socketPath;
    private readonly ILogTransport _transport;
    private readonly BackgroundQueue<PendingEvent> _queue;

    /// <summary>Creates the sink; the socket is opened on the first event.</summary>
    /// <param name="minLevel">Lowest level written.</param>
    /// <param name="incidents">Whether incident events are written.</param>
    /// <param name="identifier">SYSLOG_IDENTIFIER — what <c>journalctl -t</c> matches.</param>
    /// <param name="socketPath">Journal socket; <see cref="DefaultSocket"/> when empty.</param>
    public JournaldSink(LogLevel minLevel, bool incidents, string identifier, string socketPath = "")
        : base(minLevel, incidents)
    {
        _identifier = identifier;
        _socketPath = socketPath.Length > 0 ? socketPath : DefaultSocket;
        _transport = DatagramTransport.Unix(_socketPath);
        _queue = new BackgroundQueue<PendingEvent>((e, ct) => _transport.SendAsync(e.Frame, ct),
            (e, reason) => Divert(e.Record, reason), Delivered);
    }

    /// <inheritdoc/>
    public override string Description => _socketPath == DefaultSocket ? "journald" : $"journald {_socketPath}";

    /// <inheritdoc/>
    public override void Emit(LogRecord record) => _queue.Enqueue(new(record, Encode(Fields(record, _identifier))));

    /// <summary>
    /// The journal fields for one event: MESSAGE, PRIORITY, SYSLOG_IDENTIFIER,
    /// CONFLUENTE_CATEGORY, one <c>CONFLUENTE_*</c> field per structured
    /// field, and CONFLUENTE_EXCEPTION when present.
    /// </summary>
    public static List<KeyValuePair<string, string>> Fields(LogRecord r, string identifier)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("MESSAGE", r.Message),
            new("PRIORITY", LogRecord.Severity(r.Level).ToString()),
            new("SYSLOG_IDENTIFIER", identifier),
            new("CONFLUENTE_CATEGORY", r.Category),
        };
        foreach (var (name, value) in r.Fields)
            if (FieldName(name) is { } key)
                fields.Add(new(key, LogRecord.FormatValue(value)));
        if (r.Exception is not null) fields.Add(new("CONFLUENTE_EXCEPTION", r.Exception));
        return fields;
    }

    /// <summary>
    /// <c>request_id</c> → <c>CONFLUENTE_REQUEST_ID</c>. Journal field names
    /// allow only A–Z, 0–9 and underscore, at most 64 characters; anything
    /// else is dropped. Null when nothing usable remains.
    /// </summary>
    public static string? FieldName(string name)
    {
        var sb = new StringBuilder("CONFLUENTE_");
        foreach (var c in LogRecord.SnakeCase(name))
            if (c is >= 'a' and <= 'z') sb.Append(char.ToUpperInvariant(c));
            else if (c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_') sb.Append(c);
        if (sb.Length == "CONFLUENTE_".Length) return null;
        return sb.Length > 64 ? sb.ToString(0, 64) : sb.ToString();
    }

    /// <summary>
    /// Serializes fields into one native-protocol datagram. A value without a
    /// newline is <c>NAME=value\n</c>; one with a newline (a stack trace, a
    /// multi-line message) uses the binary form: <c>NAME\n</c>, a 64-bit
    /// little-endian length, the raw bytes, <c>\n</c>.
    /// </summary>
    public static byte[] Encode(IEnumerable<KeyValuePair<string, string>> fields)
    {
        using var ms = new MemoryStream();
        Span<byte> len = stackalloc byte[8];
        foreach (var (name, value) in fields)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > MaxValueBytes) bytes = bytes[..MaxValueBytes];
            ms.Write(Encoding.ASCII.GetBytes(name));
            if (Array.IndexOf(bytes, (byte)'\n') < 0)
            {
                ms.WriteByte((byte)'=');
                ms.Write(bytes);
            }
            else
            {
                ms.WriteByte((byte)'\n');
                BinaryPrimitives.WriteUInt64LittleEndian(len, (ulong)bytes.Length);
                ms.Write(len);
                ms.Write(bytes);
            }
            ms.WriteByte((byte)'\n');
        }
        return ms.ToArray();
    }

    /// <summary>
    /// True when this process was started by systemd with its stdout or
    /// stderr connected to the journal.
    /// </summary>
    /// <remarks>
    /// <c>JOURNAL_STREAM</c> alone is not proof: desktop sessions launch the
    /// terminal emulator under systemd, and every shell inside it inherits the
    /// variable while writing to a pty. systemd.exec(5) says to compare the
    /// variable's <c>device:inode</c> against the actual stream, which is what
    /// this does — the journal stream is a socket, and
    /// <c>/proc/self/fd/N</c> names its inode as <c>socket:[N]</c>.
    /// </remarks>
    /// <param name="journalStream">The <c>JOURNAL_STREAM</c> value.</param>
    /// <param name="fdTarget">Resolves <c>/proc/self/fd/N</c> to its link target (test seam).</param>
    /// <param name="socketExists">Whether the journal socket exists (test seam).</param>
    public static bool Detect(string? journalStream, Func<int, string?>? fdTarget = null, Func<bool>? socketExists = null)
    {
        if (string.IsNullOrEmpty(journalStream)) return false;
        var colon = journalStream.IndexOf(':');
        if (colon < 0) return false;
        var inode = journalStream[(colon + 1)..];
        fdTarget ??= fd =>
        {
            try { return new FileInfo($"/proc/self/fd/{fd}").LinkTarget; }
            catch (Exception) { return null; }
        };
        socketExists ??= () => File.Exists(DefaultSocket);
        var connected = fdTarget(2) == $"socket:[{inode}]" || fdTarget(1) == $"socket:[{inode}]";
        return connected && socketExists();
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _queue.Dispose();
        _transport.Dispose();
        base.Dispose();
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>Where a syslog sink delivers: a unix socket or a network server.</summary>
/// <param name="Scheme"><c>unix</c>, <c>udp</c>, <c>tcp</c> or <c>tls</c>.</param>
/// <param name="Host">Server host (network schemes).</param>
/// <param name="Port">Server port (network schemes).</param>
/// <param name="Path">Socket path (<c>unix</c>).</param>
public sealed record SyslogTarget(string Scheme, string Host, int Port, string Path)
{
    /// <summary>The local syslog socket.</summary>
    public const string DefaultTarget = "unix:/dev/log";

    /// <summary>True for the network schemes.</summary>
    public bool IsNetwork => Scheme != "unix";

    /// <summary>
    /// Parses <c>unix:/dev/log</c>, <c>udp://host[:514]</c>,
    /// <c>tcp://host[:514]</c> or <c>tls://host[:6514]</c>. Empty means
    /// <see cref="DefaultTarget"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">Unrecognized or malformed target.</exception>
    public static SyslogTarget Parse(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) target = DefaultTarget;
        if (target.StartsWith("unix:", StringComparison.Ordinal))
        {
            var path = "/" + target["unix:".Length..].TrimStart('/');
            if (path == "/") throw new InvalidDataException($"syslog target '{target}' names no socket path");
            return new SyslogTarget("unix", "", 0, path);
        }
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            throw new InvalidDataException(
                $"syslog target '{target}' is not unix:/path, udp://host:port, tcp://host:port or tls://host:port");
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("udp" or "tcp" or "tls"))
            throw new InvalidDataException($"syslog target scheme '{uri.Scheme}' is not unix, udp, tcp or tls");
        var port = uri.IsDefaultPort || uri.Port <= 0 ? (scheme == "tls" ? 6514 : 514) : uri.Port;
        return new SyslogTarget(scheme, uri.IdnHost.Trim('[', ']'), port, "");
    }

    /// <summary>Whether the host is this machine (loopback address or <c>localhost</c>).</summary>
    public bool IsLoopback =>
        !IsNetwork || Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(Host, out var ip) && IPAddress.IsLoopback(ip));

    /// <inheritdoc/>
    public override string ToString() =>
        !IsNetwork ? $"unix:{Path}" : Host.Contains(':') ? $"{Scheme}://[{Host}]:{Port}" : $"{Scheme}://{Host}:{Port}";
}

/// <summary>
/// Syslog sink for rsyslog, syslog-ng or journald's syslog socket: RFC 5424
/// (with structured data) or RFC 3164 (BSD) messages over a unix socket, UDP,
/// TCP, or TCP with TLS (RFC 5425).
/// </summary>
public sealed class SyslogSink : LogSink
{
    /// <summary>
    /// SD-ID of the structured-data element carrying the event fields.
    /// 32473 is the private enterprise number RFC 5612 reserves for
    /// documentation; rsyslog and syslog-ng parse any <c>name@number</c> id.
    /// </summary>
    public const string SdId = "confluente@32473";

    private static readonly Dictionary<string, int> Facilities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kern"] = 0, ["user"] = 1, ["mail"] = 2, ["daemon"] = 3, ["auth"] = 4, ["syslog"] = 5,
        ["lpr"] = 6, ["news"] = 7, ["uucp"] = 8, ["cron"] = 9, ["authpriv"] = 10, ["ftp"] = 11,
        ["local0"] = 16, ["local1"] = 17, ["local2"] = 18, ["local3"] = 19,
        ["local4"] = 20, ["local5"] = 21, ["local6"] = 22, ["local7"] = 23,
    };

    // UDP payloads beyond this are fragmented or dropped on most paths; the
    // head of an oversized event is more useful than nothing.
    private const int MaxDatagramBytes = 8192;

    private readonly SyslogTarget _target;
    private readonly bool _rfc5424;
    private readonly int _facility;
    private readonly string _appName;
    private readonly string _hostName;
    private readonly int _pid = Environment.ProcessId;
    private readonly ILogTransport _transport;
    private readonly BackgroundQueue<PendingEvent> _queue;

    /// <summary>Creates the sink; nothing connects until the first event.</summary>
    /// <param name="minLevel">Lowest level written.</param>
    /// <param name="incidents">Whether incident events are written.</param>
    /// <param name="target">Destination.</param>
    /// <param name="format"><c>rfc5424</c> or <c>rfc3164</c>.</param>
    /// <param name="facility">Facility name, e.g. <c>user</c>, <c>daemon</c>, <c>local3</c>.</param>
    /// <param name="appName">APP-NAME / TAG.</param>
    /// <param name="transport">Delivery; built from <paramref name="target"/> by <see cref="LogSetup"/>.</param>
    public SyslogSink(LogLevel minLevel, bool incidents, SyslogTarget target, string format, string facility,
        string appName, ILogTransport transport)
        : base(minLevel, incidents)
    {
        _target = target;
        _rfc5424 = format == "rfc5424";
        _facility = FacilityCode(facility);
        _appName = appName;
        _hostName = SafeHostName();
        _transport = transport;
        _queue = new BackgroundQueue<PendingEvent>((e, ct) => transport.SendAsync(e.Frame, ct),
            (e, reason) => Divert(e.Record, reason), Delivered);
    }

    /// <inheritdoc/>
    public override string Description => $"syslog {(_rfc5424 ? "rfc5424" : "rfc3164")} {_target}";

    /// <inheritdoc/>
    public override void Emit(LogRecord record)
    {
        var text = _rfc5424
            ? Rfc5424(record, _facility, _hostName, _appName, _pid)
            : Rfc3164(record, _facility, _target.IsNetwork ? _hostName : null, _appName, _pid);
        _queue.Enqueue(new(record, Frame(text, _target)));
    }

    /// <summary>Numeric facility for a name.</summary>
    /// <exception cref="InvalidDataException">Unknown facility.</exception>
    public static int FacilityCode(string name) =>
        Facilities.TryGetValue(name, out var code) ? code
            : throw new InvalidDataException(
                $"unknown syslog facility '{name}' (user, daemon, auth, authpriv, syslog, local0–local7, …)");

    /// <summary>
    /// Wire bytes for one message: as-is for datagrams (capped for UDP),
    /// octet-counted <c>"LEN SP MSG"</c> for TCP and TLS so a multi-line
    /// message cannot be split into several.
    /// </summary>
    public static byte[] Frame(string message, SyslogTarget target)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        if (target.Scheme == "udp" && bytes.Length > MaxDatagramBytes) bytes = bytes[..MaxDatagramBytes];
        if (target.Scheme is "unix" or "udp") return bytes;
        var prefix = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + " ");
        return [.. prefix, .. bytes];
    }

    /// <summary>
    /// RFC 5424 message: <c>&lt;PRI&gt;1 TIMESTAMP HOST APP PROCID MSGID [SD] MSG</c>.
    /// MSGID names the category (<c>gateway</c>, <c>request</c>,
    /// <c>incident</c>, <c>framework</c>) so a server can route on it; the
    /// event fields travel as one <see cref="SdId"/> structured-data element.
    /// </summary>
    public static string Rfc5424(LogRecord r, int facility, string hostName, string appName, int pid)
    {
        var sb = new StringBuilder(256);
        sb.Append('<').Append(facility * 8 + LogRecord.Severity(r.Level)).Append(">1 ");
        sb.Append(r.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)).Append(' ');
        sb.Append(Header(hostName, 255)).Append(' ');
        sb.Append(Header(appName, 48)).Append(' ');
        sb.Append(pid.ToString(CultureInfo.InvariantCulture)).Append(' ');
        sb.Append(MsgId(r.Category)).Append(' ');
        var any = false;
        foreach (var (name, value) in r.Fields)
        {
            var param = ParamName(name);
            if (param.Length == 0) continue;
            sb.Append(any ? " " : "[" + SdId + " ");
            any = true;
            sb.Append(param).Append("=\"").Append(EscapeParam(LogRecord.FormatValue(value))).Append('"');
        }
        sb.Append(any ? "]" : "-");
        sb.Append(' ').Append(Body(r));
        return sb.ToString();
    }

    /// <summary>
    /// RFC 3164 (BSD) message: <c>&lt;PRI&gt;Mmm dd HH:mm:ss [HOST ]TAG[PID]: MSG</c>
    /// in local time. Local sockets omit the host, as glibc's syslog() does —
    /// rsyslog's imuxsock and journald parse exactly that shape.
    /// </summary>
    public static string Rfc3164(LogRecord r, int facility, string? hostName, string appName, int pid)
    {
        var local = r.Timestamp.ToLocalTime();
        var stamp = local.ToString("MMM", CultureInfo.InvariantCulture) + " "
            + local.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2) + " "
            + local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var host = hostName is null ? "" : Header(hostName, 255) + " ";
        return $"<{facility * 8 + LogRecord.Severity(r.Level)}>{stamp} {host}{Header(appName, 32)}[{pid}]: {Body(r)}";
    }

    private static string Body(LogRecord r) => r.Exception is null ? r.Message : r.Message + "\n" + r.Exception;

    private static string MsgId(string category) => category switch
    {
        LogCategories.Requests => "request",
        LogCategories.Incidents => "incident",
        _ when category.StartsWith(LogCategories.Gateway, StringComparison.Ordinal) => "gateway",
        _ => "framework"
    };

    // Header fields are printable US-ASCII without spaces (RFC 5424 §6);
    // "-" is the NILVALUE.
    private static string Header(string value, int max)
    {
        var sb = new StringBuilder(Math.Min(value.Length, max));
        foreach (var c in value)
        {
            if (sb.Length == max) break;
            if (c is > ' ' and <= '~') sb.Append(c);
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    // SD-NAME: 1–32 printable ASCII, no '=', ' ', ']', '"'.
    private static string ParamName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in LogRecord.SnakeCase(name))
        {
            if (sb.Length == 32) break;
            if (c is > ' ' and <= '~' and not ('=' or ']' or '"')) sb.Append(c);
        }
        return sb.ToString();
    }

    // PARAM-VALUE escapes '"', '\' and ']' (RFC 5424 §6.3.3).
    private static string EscapeParam(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("]", "\\]");

    private static string SafeHostName()
    {
        try { return Dns.GetHostName(); }
        catch (Exception) { return Environment.MachineName; }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _queue.Dispose();
        _transport.Dispose();
        base.Dispose();
    }
}

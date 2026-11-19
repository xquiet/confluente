// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Confluente;
using Confluente.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Confluente.Tests;

public class LoggingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);

    private static LogRecord Rec(LogLevel level, string category, string message,
        params (string Key, object Value)[] fields) =>
        new(T0.AddTicks(1234560), level, category, message,
            fields.Select(f => new KeyValuePair<string, object>(f.Key, f.Value)).ToList(), null);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---- configuration ----

    [Fact]
    public void GatewayYaml_LoggingBlock_Parses()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "gateway.yaml"),
            "token: test-token-not-default\n" +
            "logging:\n" +
            "  level: warning\n" +
            "  sinks:\n" +
            "    - type: syslog\n" +
            "      target: tls://logs.example.lan\n" +
            "      facility: local3\n" +
            "      app_name: cfl\n" +
            "      ca_file: ca.pem\n" +
            "      server_name: logs\n" +
            "      incidents: true\n" +
            "    - type: json\n" +
            "      path: events.jsonl\n" +
            "      level: debug\n");
        File.WriteAllText(Path.Combine(dir, "providers.yaml"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "models.yaml"), "[]\n");

        var l = ConfigLoader.Load(dir).Gateway.Logging;

        Assert.Equal("warning", l.Level);
        Assert.Equal(2, l.Sinks.Count);
        Assert.Equal("syslog", l.Sinks[0].Type);
        Assert.Equal("tls://logs.example.lan", l.Sinks[0].Target);
        Assert.Equal("local3", l.Sinks[0].Facility);
        Assert.Equal("cfl", l.Sinks[0].AppName);
        Assert.Equal("ca.pem", l.Sinks[0].CaFile);
        Assert.Equal("logs", l.Sinks[0].ServerName);
        Assert.True(l.Sinks[0].Incidents);
        Assert.Equal("debug", l.Sinks[1].Level);
        Assert.Equal("events.jsonl", l.Sinks[1].Path);
    }

    [Theory]
    [InlineData("logging:\n")]
    [InlineData("logging:\n  sinks:\n")]
    [InlineData("logging:\n  sinks:\n    - type: syslog\n      target:\n      ca_file:\n")]
    public void GatewayYaml_EmptyLoggingValues_NormalizeToDefaults(string yaml)
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "gateway.yaml"), "token: test-token-not-default\n" + yaml);
        File.WriteAllText(Path.Combine(dir, "providers.yaml"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "models.yaml"), "[]\n");

        var l = ConfigLoader.Load(dir).Gateway.Logging;

        Assert.NotNull(l.Sinks);
        using var set = LogSetup.Build(l, dir, journalDetected: false);
        Assert.NotEmpty(set.Sinks);
    }

    [Fact]
    public void Build_NoSinks_ConsoleOffSystemd_JournaldUnderIt()
    {
        using (var plain = LogSetup.Build(new LoggingSettings(), TempDir(), journalDetected: false))
            Assert.IsType<ConsoleSink>(Assert.Single(plain.Sinks));
        using (var systemd = LogSetup.Build(new LoggingSettings { Level = "debug" }, TempDir(), journalDetected: true))
        {
            var sink = Assert.IsType<JournaldSink>(Assert.Single(systemd.Sinks));
            Assert.Equal(LogLevel.Debug, sink.MinLevel);
            Assert.False(sink.Incidents);
        }
    }

    [Fact]
    public void Build_SinkLevelOverridesDefault()
    {
        var s = new LoggingSettings
        {
            Level = "error",
            Sinks = { new LogSinkDef { Type = "console" }, new LogSinkDef { Type = "console", Level = "trace" } }
        };
        using var set = LogSetup.Build(s, TempDir());
        Assert.Equal(LogLevel.Error, set.Sinks[0].MinLevel);
        Assert.Equal(LogLevel.Trace, set.Sinks[1].MinLevel);
    }

    [Theory]
    [InlineData("type: carrier-pigeon", "unknown sink type 'carrier-pigeon'")]
    [InlineData("type: console|level: loud", "unknown level 'loud'")]
    [InlineData("type: syslog|facility: local9", "unknown syslog facility 'local9'")]
    [InlineData("type: syslog|target: http://x", "scheme 'http'")]
    [InlineData("type: syslog|format: rfc9999", "unknown format 'rfc9999'")]
    [InlineData("type: syslog|target: udp://x|ca_file: ca.pem", "need a tls:// target")]
    [InlineData("type: syslog|target: tls://x|cert_file: c.pem|key_file: k.pem", "file not found")]
    [InlineData("type: syslog|target: tls://x|key_file: k.pem", "key_file is set without cert_file")]
    public void Build_RejectsMisconfiguredSinkNamingIt(string spec, string expected)
    {
        var def = new LogSinkDef();
        foreach (var part in spec.Split('|'))
        {
            var (k, v) = (part[..part.IndexOf(':')], part[(part.IndexOf(':') + 2)..]);
            switch (k)
            {
                case "type": def.Type = v; break;
                case "level": def.Level = v; break;
                case "facility": def.Facility = v; break;
                case "target": def.Target = v; break;
                case "format": def.Format = v; break;
                case "ca_file": def.CaFile = v; break;
                case "cert_file": def.CertFile = v; break;
                case "key_file": def.KeyFile = v; break;
            }
        }
        var s = new LoggingSettings { Sinks = { new LogSinkDef { Type = "console" }, def } };

        var ex = Assert.Throws<InvalidDataException>(() => LogSetup.Build(s, TempDir()));
        Assert.Contains("logging.sinks[1]", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Build_WarnsOnPlaintextRemoteSyslogOnly()
    {
        var s = new LoggingSettings
        {
            Sinks =
            {
                new LogSinkDef { Type = "syslog", Target = "udp://logs.example.lan" },
                new LogSinkDef { Type = "syslog", Target = "tcp://127.0.0.1:1514" },
                new LogSinkDef { Type = "syslog", Target = "unix:/dev/log" },
            }
        };
        using var set = LogSetup.Build(s, TempDir());
        var w = Assert.Single(set.Warnings);
        Assert.Contains("logging.sinks[0]", w);
        Assert.Contains("unencrypted", w);
    }

    [Fact]
    public void Build_SyslogFormatDefaultsByTarget()
    {
        var s = new LoggingSettings
        {
            Sinks =
            {
                new LogSinkDef { Type = "syslog" },
                new LogSinkDef { Type = "syslog", Target = "tcp://127.0.0.1" },
            }
        };
        using var set = LogSetup.Build(s, TempDir());
        Assert.Equal("syslog rfc3164 unix:/dev/log", set.Sinks[0].Description);
        Assert.Equal("syslog rfc5424 tcp://127.0.0.1:514", set.Sinks[1].Description);
    }

    // ---- record normalization ----

    [Fact]
    public void Record_ScrubsMessageAndStringFields_DropsNulls()
    {
        var capture = new CaptureSink(LogLevel.Trace, incidents: true);
        using var factory = new LoggerFactory([capture]);
        factory.CreateLogger(LogCategories.Gateway).Warn("upstream said sk-ant-api01-abcdefghijkl",
            ("detail", "echo sk-proj-zyxwvutsrq"), ("model", null), ("status", 500));

        var r = Assert.Single(capture.Records);
        Assert.DoesNotContain("abcdefghijkl", r.Message);
        Assert.Contains("sk-«redacted»", r.Message);
        Assert.Equal(new[] { "detail", "status" }, r.Fields.Select(f => f.Key));
        Assert.DoesNotContain("zyxwvutsrq", (string)r.Fields[0].Value);
        Assert.Equal(500, r.Fields[1].Value);
    }

    [Fact]
    public void Record_FrameworkTemplateFieldsBecomeSnakeCase()
    {
        var capture = new CaptureSink(LogLevel.Trace, incidents: false);
        using var factory = new LoggerFactory([capture]);
        factory.CreateLogger("Microsoft.AspNetCore.Server.Kestrel").LogWarning("conn {ConnectionId} slow", "c1");

        var r = Assert.Single(capture.Records);
        Assert.Equal("conn c1 slow", r.Message);
        Assert.Equal("connection_id", Assert.Single(r.Fields).Key);
    }

    [Fact]
    public void Sink_IncidentsAreOptIn()
    {
        var off = new CaptureSink(LogLevel.Trace, incidents: false);
        var on = new CaptureSink(LogLevel.Trace, incidents: true);
        Assert.False(off.Accepts(LogCategories.Incidents, LogLevel.Warning));
        Assert.True(on.Accepts(LogCategories.Incidents, LogLevel.Warning));
        Assert.True(off.Accepts(LogCategories.Gateway, LogLevel.Warning));
        Assert.False(new CaptureSink(LogLevel.Error, true).Accepts(LogCategories.Gateway, LogLevel.Warning));
    }

    [Fact]
    public void IncidentLog_ForwardsToLoggerEvenWithFileDisabled()
    {
        var dir = TempDir();
        var capture = new CaptureSink(LogLevel.Trace, incidents: true);
        using var factory = new LoggerFactory([capture]);
        var log = new IncidentLog(dir, enabled: false, logger: factory.CreateLogger(LogCategories.Incidents));

        log.Append(new IncidentEntry
        {
            Ts = "t", Kind = "failover", Provider = "deepseek", Model = "deepseek-v4-flash", Status = 500,
            RequestId = "ab12cd34", Failovers = ["deepseek-v4-flash"]
        });

        Assert.False(File.Exists(Path.Combine(dir, "incidents.jsonl")));
        var r = Assert.Single(capture.Records);
        Assert.Equal(LogLevel.Warning, r.Level);
        Assert.Equal(LogCategories.Incidents, r.Category);
        Assert.Equal("incident failover: deepseek/deepseek-v4-flash 500 [ab12cd34]", r.Message);
        var f = r.Fields.ToDictionary(x => x.Key, x => x.Value);
        Assert.Equal("failover", f["kind"]);
        Assert.Equal("ab12cd34", f["request_id"]);
        Assert.Equal("deepseek-v4-flash", f["failovers"]);
        Assert.False(f.ContainsKey("classifier"));
    }

    // ---- console ----

    [Fact]
    public void Console_KeepsTheLegacyLineShape()
    {
        Assert.Equal("[confluente] routing: auto",
            ConsoleSink.Format(Rec(LogLevel.Information, LogCategories.Gateway, "routing: auto")));
        Assert.Equal("[confluente] warning: price for 'x' is stale",
            ConsoleSink.Format(Rec(LogLevel.Warning, LogCategories.Gateway, "price for 'x' is stale")));
        Assert.Equal("[confluente] error: cannot bind",
            ConsoleSink.Format(Rec(LogLevel.Critical, LogCategories.Gateway, "cannot bind")));
        var local = T0.AddTicks(1234560).ToLocalTime();
        Assert.Equal($"[confluente] {local:HH:mm:ss} [ab12cd34] auto -> zai/glm-5.3",
            ConsoleSink.Format(Rec(LogLevel.Information, LogCategories.Requests, "[ab12cd34] auto -> zai/glm-5.3")));
        Assert.Equal("[confluente] warning: Microsoft.AspNetCore: slow",
            ConsoleSink.Format(Rec(LogLevel.Warning, "Microsoft.AspNetCore", "slow")));
    }

    [Fact]
    public void Console_WarningsToStderr_RestToStdout()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var sink = new ConsoleSink(LogLevel.Information, false, o, e);
        sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "hello"));
        sink.Emit(Rec(LogLevel.Warning, LogCategories.Gateway, "careful"));
        Assert.Equal("[confluente] hello" + Environment.NewLine, o.ToString());
        Assert.Equal("[confluente] warning: careful" + Environment.NewLine, e.ToString());
    }

    // ---- journald ----

    [Fact]
    public void Journald_EncodesPlainAndBinaryFields()
    {
        var bytes = JournaldSink.Encode([new("MESSAGE", "hi"), new("CONFLUENTE_EXCEPTION", "a\nb")]);
        var expected = new List<byte>();
        expected.AddRange("MESSAGE=hi\n"u8.ToArray());
        expected.AddRange("CONFLUENTE_EXCEPTION\n"u8.ToArray());
        expected.AddRange(BitConverter.GetBytes(3UL)); // little-endian on every platform .NET runs here
        expected.AddRange("a\nb\n"u8.ToArray());
        Assert.Equal(expected.ToArray(), bytes);
    }

    [Fact]
    public void Journald_FieldsCarryPriorityIdentifierAndStructuredData()
    {
        var fields = JournaldSink.Fields(
            Rec(LogLevel.Warning, LogCategories.Gateway, "failing over", ("request_id", "ab12cd34"), ("status", 429)),
            "confluente").ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("failing over", fields["MESSAGE"]);
        Assert.Equal("4", fields["PRIORITY"]);
        Assert.Equal("confluente", fields["SYSLOG_IDENTIFIER"]);
        Assert.Equal("Confluente", fields["CONFLUENTE_CATEGORY"]);
        Assert.Equal("ab12cd34", fields["CONFLUENTE_REQUEST_ID"]);
        Assert.Equal("429", fields["CONFLUENTE_STATUS"]);
    }

    [Theory]
    [InlineData("request_id", "CONFLUENTE_REQUEST_ID")]
    [InlineData("RetryAfterSeconds", "CONFLUENTE_RETRY_AFTER_SECONDS")]
    [InlineData("we!rd-name", "CONFLUENTE_WERDNAME")]
    [InlineData("!!!", null)]
    public void Journald_FieldNamesAreSanitized(string name, string? expected) =>
        Assert.Equal(expected, JournaldSink.FieldName(name));

    [Fact]
    public void Journald_DetectRequiresStreamToMatchJournalStream()
    {
        string? Pty(int fd) => "/dev/pts/3";
        string? Journal(int fd) => fd == 2 ? "socket:[98765]" : "/dev/null";
        Assert.True(JournaldSink.Detect("8:98765", Journal, () => true));
        // Inherited by a shell in a desktop terminal: variable set, output on a pty.
        Assert.False(JournaldSink.Detect("8:98765", Pty, () => true));
        Assert.False(JournaldSink.Detect("8:98765", Journal, () => false));
        Assert.False(JournaldSink.Detect(null, Journal, () => true));
        Assert.False(JournaldSink.Detect("garbage", Journal, () => true));
    }

    [Fact]
    public async Task Journald_SendsDatagramToSocket()
    {
        // Short path: sun_path is capped at 108 bytes.
        var path = Path.Combine("/tmp", "cfj-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        using var server = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(path));
        try
        {
            using (var sink = new JournaldSink(LogLevel.Information, false, "confluente", path))
                sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "hello journal"));
            var buf = new byte[4096];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var n = await server.ReceiveAsync(buf, SocketFlags.None, cts.Token);
            var text = Encoding.UTF8.GetString(buf, 0, n);
            Assert.Contains("MESSAGE=hello journal\n", text);
            Assert.Contains("PRIORITY=6\n", text);
        }
        finally { File.Delete(path); }
    }

    // ---- syslog ----

    [Theory]
    [InlineData("", "unix", "", 0, "/dev/log")]
    [InlineData("unix:///run/rsyslog.sock", "unix", "", 0, "/run/rsyslog.sock")]
    [InlineData("udp://logs.lan", "udp", "logs.lan", 514, "")]
    [InlineData("tcp://logs.lan:1514", "tcp", "logs.lan", 1514, "")]
    [InlineData("tls://logs.lan", "tls", "logs.lan", 6514, "")]
    [InlineData("tls://[::1]:7000", "tls", "::1", 7000, "")]
    public void SyslogTarget_Parses(string text, string scheme, string host, int port, string path)
    {
        var t = SyslogTarget.Parse(text);
        Assert.Equal(new SyslogTarget(scheme, host, port, path), t);
    }

    [Fact]
    public void SyslogTarget_LoopbackAndDisplay()
    {
        Assert.True(SyslogTarget.Parse("udp://127.0.0.1").IsLoopback);
        Assert.True(SyslogTarget.Parse("tcp://localhost").IsLoopback);
        Assert.True(SyslogTarget.Parse("tls://[::1]").IsLoopback);
        Assert.False(SyslogTarget.Parse("udp://10.0.0.5").IsLoopback);
        Assert.Equal("tls://[::1]:6514", SyslogTarget.Parse("tls://[::1]").ToString());
    }

    [Fact]
    public void Syslog_Rfc5424WithStructuredData()
    {
        var r = Rec(LogLevel.Information, LogCategories.Requests, "served",
            ("request_id", "ab12cd34"), ("cost_usd", 0.0012), ("classifier", true));
        Assert.Equal(
            "<14>1 2026-11-19T10:00:00.123456Z host confluente 4242 request " +
            "[confluente@32473 request_id=\"ab12cd34\" cost_usd=\"0.0012\" classifier=\"true\"] served",
            SyslogSink.Rfc5424(r, facility: 1, "host", "confluente", 4242));
    }

    [Fact]
    public void Syslog_Rfc5424EscapesParamValuesAndUsesNilWithoutFields()
    {
        var r = Rec(LogLevel.Error, LogCategories.Gateway, "x", ("detail", "a\"b]c\\d"));
        Assert.Contains("detail=\"a\\\"b\\]c\\\\d\"]", SyslogSink.Rfc5424(r, 19, "h", "a", 1));
        Assert.StartsWith("<155>1 ", SyslogSink.Rfc5424(r, 19, "h", "a", 1)); // local3.err = 19*8+3
        var bare = Rec(LogLevel.Warning, "Microsoft.AspNetCore", "slow");
        Assert.EndsWith(" a 1 framework - slow", SyslogSink.Rfc5424(bare, 1, "h", "a", 1));
    }

    [Fact]
    public void Syslog_Rfc3164LocalOmitsHost()
    {
        var r = Rec(LogLevel.Warning, LogCategories.Gateway, "careful");
        var local = r.Timestamp.ToLocalTime();
        var stamp = local.ToString("MMM", System.Globalization.CultureInfo.InvariantCulture) + " "
            + local.Day.ToString().PadLeft(2) + " " + local.ToString("HH:mm:ss");
        Assert.Equal($"<12>{stamp} confluente[7]: careful", SyslogSink.Rfc3164(r, 1, null, "confluente", 7));
        Assert.Equal($"<12>{stamp} box confluente[7]: careful", SyslogSink.Rfc3164(r, 1, "box", "confluente", 7));
    }

    [Fact]
    public void Syslog_FramesOctetCountedOnStreamsOnly()
    {
        // The count is bytes, not characters: "é" is two bytes in UTF-8.
        Assert.Equal("6 héllo", Encoding.UTF8.GetString(SyslogSink.Frame("héllo", SyslogTarget.Parse("tcp://x"))));
        Assert.Equal("6 héllo", Encoding.UTF8.GetString(SyslogSink.Frame("héllo", SyslogTarget.Parse("tls://x"))));
        Assert.Equal("héllo", Encoding.UTF8.GetString(SyslogSink.Frame("héllo", SyslogTarget.Parse("udp://x"))));
        Assert.Equal("héllo", Encoding.UTF8.GetString(SyslogSink.Frame("héllo", SyslogTarget.Parse("unix:/dev/log"))));
    }

    [Fact]
    public async Task Syslog_DeliversOverUdp()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using (var sink = new SyslogSink(LogLevel.Information, false, SyslogTarget.Parse($"udp://127.0.0.1:{port}"),
                   "rfc5424", "daemon", "confluente", DatagramTransport.Udp("127.0.0.1", port)))
            sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "over udp"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var got = await server.ReceiveAsync(cts.Token);
        var text = Encoding.UTF8.GetString(got.Buffer);
        Assert.StartsWith("<30>1 ", text); // daemon.info = 3*8+6
        Assert.EndsWith(" gateway - over udp", text);
    }

    [Fact]
    public async Task Syslog_DeliversOctetCountedOverTcp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            using (var sink = new SyslogSink(LogLevel.Information, false, SyslogTarget.Parse($"tcp://127.0.0.1:{port}"),
                       "rfc5424", "user", "confluente", new StreamTransport("127.0.0.1", port, null)))
            {
                sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "line one\nline two"));
            }
            using var client = await accept.WaitAsync(TimeSpan.FromSeconds(5));
            var frame = await ReadFrame(client.GetStream());
            Assert.EndsWith(" gateway - line one\nline two", frame);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Syslog_TlsVerifiesAgainstCaFile()
    {
        var dir = TempDir();
        var (ca, server) = MakeCaAndServerCert();
        var caPath = Path.Combine(dir, "ca.pem");
        File.WriteAllText(caPath, ca.ExportCertificatePem());
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var c = await listener.AcceptTcpClientAsync();
                using var ssl = new SslStream(c.GetStream());
                await ssl.AuthenticateAsServerAsync(server);
                return await ReadFrame(ssl);
            });
            using var transport = new StreamTransport("127.0.0.1", port,
                StreamTransport.TlsOptions("localhost", caPath, "", ""));
            await transport.SendAsync(SyslogSink.Frame("over tls", SyslogTarget.Parse("tls://x")), CancellationToken.None);

            Assert.Equal("over tls", await serverTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Syslog_TlsRejectsServerOutsideCaFile()
    {
        var dir = TempDir();
        var (_, server) = MakeCaAndServerCert();
        var (otherCa, _) = MakeCaAndServerCert();
        var caPath = Path.Combine(dir, "other-ca.pem");
        File.WriteAllText(caPath, otherCa.ExportCertificatePem());
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                using var c = await listener.AcceptTcpClientAsync();
                using var ssl = new SslStream(c.GetStream());
                try { await ssl.AuthenticateAsServerAsync(server); } catch (Exception) { }
            });
            using var transport = new StreamTransport("127.0.0.1", port,
                StreamTransport.TlsOptions("localhost", caPath, "", ""));

            await Assert.ThrowsAnyAsync<Exception>(() =>
                transport.SendAsync("3 bad"u8.ToArray(), CancellationToken.None));
            Assert.Equal(1, transport.ConnectFailures);
            // Backing off: the next send fails fast without a new handshake.
            await Assert.ThrowsAsync<IOException>(() => transport.SendAsync("3 bad"u8.ToArray(), CancellationToken.None));
            Assert.Equal(1, transport.ConnectFailures);
        }
        finally { listener.Stop(); }
    }

    // ---- json ----

    [Fact]
    public void Json_TypedFlatFieldsAndReservedKeysProtected()
    {
        var r = Rec(LogLevel.Information, LogCategories.Requests, "served",
            ("request_id", "ab12cd34"), ("cost_usd", 0.0012), ("latency_ms", 1500L), ("classifier", true),
            ("message", "shadow attempt"));
        using var doc = JsonDocument.Parse(JsonSink.Format(r));
        var root = doc.RootElement;
        Assert.Equal("2026-11-19T10:00:00.1234560Z", root.GetProperty("ts").GetString());
        Assert.Equal("info", root.GetProperty("level").GetString());
        Assert.Equal("Confluente.Requests", root.GetProperty("category").GetString());
        Assert.Equal("served", root.GetProperty("message").GetString());
        Assert.Equal(0.0012, root.GetProperty("cost_usd").GetDouble());
        Assert.Equal(1500, root.GetProperty("latency_ms").GetInt64());
        Assert.True(root.GetProperty("classifier").GetBoolean());
        Assert.False(root.TryGetProperty("exception", out _));
    }

    [Fact]
    public void Json_AppendsOwnerOnlyFile()
    {
        var path = Path.Combine(TempDir(), "sub", "events.jsonl");
        var sink = new JsonSink(LogLevel.Information, false, path);
        sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "one"));
        sink.Emit(Rec(LogLevel.Warning, LogCategories.Gateway, "two"));
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Equal("two", JsonDocument.Parse(lines[1]).RootElement.GetProperty("message").GetString());
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    // ---- file sink and fallback ----

    [Fact]
    public void File_WritesTextLinesOwnerOnly_LeavesUserDirModeAlone()
    {
        var dir = TempDir();
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(dir, (UnixFileMode)0b111_101_101); // 0755
        var path = Path.Combine(dir, "gw.log");
        var sink = new FileSink(LogLevel.Information, false, path, 30);
        sink.Emit(Rec(LogLevel.Warning, LogCategories.Gateway, "careful"));
        sink.Emit(Rec(LogLevel.Information, LogCategories.Requests, "[ab12cd34] served"));

        var lines = File.ReadAllLines(path);
        var stamp = T0.AddTicks(1234560).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz");
        Assert.Equal(new[] { $"{stamp} WARNING [gateway] careful", $"{stamp} INFO [request] [ab12cd34] served" }, lines);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(dir));
        }
    }

    [Fact]
    public void File_IsNotCreatedUntilFirstEvent()
    {
        var path = Path.Combine(TempDir(), "never", "confluente.log");
        _ = new FileSink(LogLevel.Information, false, path, 30);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public void File_RotatesAndPrunesDotLogFiles()
    {
        var dir = TempDir();
        var now = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(dir, "confluente-2026-09-01.log"), "old\n");
        File.WriteAllText(Path.Combine(dir, "confluente-2026-11-10.log"), "recent\n");
        File.WriteAllText(Path.Combine(dir, "confluente.log"), "yesterday\n");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "confluente.log"), now.AddDays(-1));

        var sink = new FileSink(LogLevel.Information, false, Path.Combine(dir, "confluente.log"), 30, utcNow: () => now);
        sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "today"));

        Assert.False(File.Exists(Path.Combine(dir, "confluente-2026-09-01.log")));
        Assert.True(File.Exists(Path.Combine(dir, "confluente-2026-11-10.log")));
        Assert.Equal("yesterday\n", File.ReadAllText(Path.Combine(dir, "confluente-2026-11-18.log")));
        Assert.EndsWith("[gateway] today", File.ReadAllText(Path.Combine(dir, "confluente.log")).TrimEnd());
    }

    [Fact]
    public void Build_FileTypeDefaultsToLedgerDirAndIsTheFallback()
    {
        var cfg = TempDir();
        var ledger = Path.Combine(cfg, "ledger");
        var s = new LoggingSettings { Sinks = { new LogSinkDef { Type = "file" }, new LogSinkDef { Type = "console" } } };
        using var set = LogSetup.Build(s, cfg, ledger);

        var file = Assert.IsType<FileSink>(set.Sinks[0]);
        Assert.Equal(Path.Combine(ledger, "confluente.log"), file.FilePath);
        Assert.Same(file, set.Fallback);
        Assert.Same(file, set.Sinks[1].Fallback);
        Assert.Null(file.Fallback); // never its own fallback
        Assert.Equal($"file {file.FilePath}, console", set.Describe());
    }

    [Fact]
    public void Build_DefaultFallbackInLedgerDir_CustomPath_AndOff()
    {
        var cfg = TempDir();
        var ledger = Path.Combine(cfg, "ledger");
        using (var set = LogSetup.Build(new LoggingSettings(), cfg, ledger, journalDetected: true))
        {
            Assert.Equal(Path.Combine(ledger, "confluente.log"), set.Fallback!.FilePath);
            Assert.Same(set.Fallback, set.Sinks[0].Fallback);
            Assert.Equal($"journald (fallback {set.Fallback.FilePath})", set.Describe());
        }
        using (var set = LogSetup.Build(new LoggingSettings { Fallback = "logs/gw.log" }, cfg, ledger, journalDetected: false))
            Assert.Equal(Path.Combine(cfg, "logs", "gw.log"), set.Fallback!.FilePath);
        using (var set = LogSetup.Build(new LoggingSettings { Fallback = "off" }, cfg, ledger, journalDetected: false))
        {
            Assert.Null(set.Fallback);
            Assert.Null(set.Sinks[0].Fallback);
        }
    }

    [Fact]
    public void Build_RejectsNegativeRetention()
    {
        var ex = Assert.Throws<InvalidDataException>(() => LogSetup.Build(
            new LoggingSettings { Sinks = { new LogSinkDef { Type = "file", RetentionDays = -1 } } }, TempDir()));
        Assert.Contains("logging.sinks[0].retention_days", ex.Message);
    }

    [Fact]
    public async Task Fallback_CatchesJournaldOutage_ThenNotesRecovery()
    {
        var dir = TempDir();
        var fallbackPath = Path.Combine(dir, "confluente.log");
        var socketPath = Path.Combine("/tmp", "cfj-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        var fallback = new FileSink(LogLevel.Trace, true, fallbackPath, 30);
        using var sink = new JournaldSink(LogLevel.Information, false, "confluente", socketPath);
        sink.UseFallback(fallback, alsoConfiguredSink: false);

        // No journal socket yet: the event must land in the file, after a notice.
        sink.Emit(Rec(LogLevel.Warning, LogCategories.Gateway, "while down"));
        await WaitFor(() => File.Exists(fallbackPath) && File.ReadAllText(fallbackPath).Contains("while down"));
        var text = File.ReadAllText(fallbackPath);
        Assert.Contains($"WARNING [gateway] journald {socketPath} unavailable (", text);
        Assert.True(text.IndexOf("unavailable", StringComparison.Ordinal) < text.IndexOf("while down", StringComparison.Ordinal));
        Assert.True(sink.Degraded);
        Assert.Equal(1, sink.Diverted);

        using var server = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(socketPath));
        try
        {
            sink.Emit(Rec(LogLevel.Information, LogCategories.Gateway, "back up"));
            await WaitFor(() => File.ReadAllText(fallbackPath).Contains("recovered"));
            Assert.Contains("1 event(s) were written here meanwhile", File.ReadAllText(fallbackPath));
            Assert.DoesNotContain("back up", File.ReadAllText(fallbackPath));
            Assert.False(sink.Degraded);
        }
        finally { File.Delete(socketPath); }
    }

    [Fact]
    public async Task Fallback_CatchesUnreachableSyslog()
    {
        var fallbackPath = Path.Combine(TempDir(), "confluente.log");
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop(); // nothing listens there now

        using var sink = new SyslogSink(LogLevel.Information, false, SyslogTarget.Parse($"tcp://127.0.0.1:{port}"),
            "rfc5424", "user", "confluente", new StreamTransport("127.0.0.1", port, null));
        sink.UseFallback(new FileSink(LogLevel.Trace, true, fallbackPath, 30), alsoConfiguredSink: false);
        sink.Emit(Rec(LogLevel.Error, LogCategories.Gateway, "first"));
        sink.Emit(Rec(LogLevel.Error, LogCategories.Gateway, "second")); // fails fast while backing off

        await WaitFor(() => File.Exists(fallbackPath) && File.ReadAllText(fallbackPath).Contains("second"));
        var text = File.ReadAllText(fallbackPath);
        Assert.Single(text.Split('\n'), l => l.Contains("unavailable"));
        Assert.Contains("ERROR [gateway] first", text);
    }

    [Fact]
    public async Task Fallback_ThatIsAlsoASinkDoesNotDuplicate()
    {
        var cfg = TempDir();
        var socketPath = Path.Combine("/tmp", "cfj-" + Guid.NewGuid().ToString("N")[..8] + ".sock"); // never bound
        var s = new LoggingSettings
        {
            Sinks =
            {
                new LogSinkDef { Type = "journald", Socket = socketPath },
                new LogSinkDef { Type = "file", Level = "warning" },
            }
        };
        string path;
        using (var set = LogSetup.Build(s, cfg, cfg))
        {
            path = ((FileSink)set.Sinks[1]).FilePath;
            using var factory = set.CreateFactory();
            var log = factory.CreateLogger(LogCategories.Gateway);
            log.Warn("seen by both");      // the file sink already has it
            log.Info("journald only");     // below the file sink's level: diverted
            await WaitFor(() => File.Exists(path) && File.ReadAllText(path).Contains("journald only"));
        }
        var text = File.ReadAllText(path);
        Assert.Single(text.Split('\n'), l => l.Contains("seen by both"));
        Assert.Contains("INFO [gateway] journald only", text);
    }

    [Fact]
    public async Task Fallback_WritesAnEventOnceWhenSeveralSinksFail()
    {
        var cfg = TempDir();
        var s = new LoggingSettings
        {
            Sinks =
            {
                new LogSinkDef { Type = "journald", Socket = "/tmp/cfj-" + Guid.NewGuid().ToString("N")[..8] + ".sock" },
                new LogSinkDef { Type = "journald", Socket = "/tmp/cfj-" + Guid.NewGuid().ToString("N")[..8] + ".sock" },
            }
        };
        string path;
        using (var set = LogSetup.Build(s, cfg, cfg))
        {
            path = set.Fallback!.FilePath;
            using var factory = set.CreateFactory();
            var log = factory.CreateLogger(LogCategories.Gateway);
            log.Warn("one event");
            log.Warn("one event"); // a second, separate event with the same text
            await WaitFor(() => set.Sinks.All(x => x.Diverted == 2));
        }
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Count(l => l.EndsWith("[gateway] one event")));
        Assert.Equal(2, lines.Count(l => l.Contains("unavailable"))); // one notice per sink
    }

    [Fact]
    public async Task Queue_ReportsFailedFullAndUndrainedItemsAsLost()
    {
        var lost = new System.Collections.Concurrent.ConcurrentQueue<(int Item, string Reason)>();
        var gate = new TaskCompletionSource();
        var queue = new BackgroundQueue<int>(async (i, ct) =>
        {
            if (i == 0) throw new IOException("boom");
            await gate.Task.WaitAsync(ct); // item 1 blocks the pump
        }, (i, r) => lost.Enqueue((i, r)), capacity: 1);

        queue.Enqueue(0);
        await WaitFor(() => lost.Any(l => l.Item == 0));
        queue.Enqueue(1);              // taken by the pump, then stuck
        await Task.Delay(100);
        queue.Enqueue(2);              // fills the one slot
        queue.Enqueue(3);              // dropped: full
        queue.Dispose();               // 2 s drain fails; 1 is cancelled, 2 is undrained

        var byItem = lost.ToDictionary(l => l.Item, l => l.Reason);
        Assert.Equal("boom", byItem[0]);
        Assert.Equal("queue full", byItem[3]);
        Assert.Equal("shutdown before delivery", byItem[1]);
        Assert.Equal("shutdown before delivery", byItem[2]);
        queue.Enqueue(4);
        Assert.Contains(lost, l => l.Item == 4 && l.Reason == "shutting down");
    }

    [Fact]
    public void GatewayYaml_FallbackAndRetentionParse()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "gateway.yaml"),
            "token: test-token-not-default\nlogging:\n  fallback: off\n  retention_days: 7\n" +
            "  sinks:\n    - type: file\n      path: gw.log\n      retention_days: 90\n");
        File.WriteAllText(Path.Combine(dir, "providers.yaml"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "models.yaml"), "[]\n");

        var l = ConfigLoader.Load(dir).Gateway.Logging;
        Assert.True(l.FallbackDisabled);
        Assert.Equal(7, l.RetentionDays);
        Assert.Equal(90, l.Sinks[0].RetentionDays);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met within 5 s");
            await Task.Delay(20);
        }
    }

    // ---- helpers ----

    private sealed class CaptureSink(LogLevel min, bool incidents) : LogSink(min, incidents)
    {
        public List<LogRecord> Records { get; } = new();
        public override string Description => "capture";
        public override void Emit(LogRecord record) => Records.Add(record);
    }

    // Reads one octet-counted frame: digits, space, that many bytes.
    private static async Task<string> ReadFrame(Stream s)
    {
        var len = 0;
        var one = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(one) == 0) throw new EndOfStreamException();
            if (one[0] == (byte)' ') break;
            len = len * 10 + (one[0] - '0');
        }
        var buf = new byte[len];
        await s.ReadExactlyAsync(buf);
        return Encoding.UTF8.GetString(buf);
    }

    private static (X509Certificate2 Ca, X509Certificate2 Server) MakeCaAndServerCert()
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=Confluente Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = caReq.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

        using var leafKey = RSA.Create(2048);
        var leafReq = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        leafReq.CertificateExtensions.Add(san.Build());
        leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        leafReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var leafPublic = leafReq.Create(ca, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(8));
        using var leaf = leafPublic.CopyWithPrivateKey(leafKey);
        // Round-trip through PKCS#12 so the server key is a persisted one
        // SslStream can use on every platform.
        var server = X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pkcs12), null);
        return (ca, server);
    }
}

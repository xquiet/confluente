// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace Confluente.Logging;

/// <summary>
/// The <c>logging:</c> block of <c>gateway.yaml</c>.
/// </summary>
public sealed class LoggingSettings
{
    /// <summary>
    /// Default minimum level for every sink: <c>trace</c>, <c>debug</c>,
    /// <c>info</c>, <c>warning</c>, <c>error</c>, <c>critical</c>.
    /// </summary>
    public string Level { get; set; } = "info";

    /// <summary>
    /// Destinations, all written at once. Empty: <c>journald</c> when systemd
    /// started the gateway with its output on the journal, otherwise
    /// <c>console</c>.
    /// </summary>
    public List<LogSinkDef> Sinks { get; set; } = new();

    /// <summary>
    /// Text file that receives every event a sink fails to deliver, plus a
    /// notice when a sink degrades and when it recovers. Empty (default):
    /// <c>confluente.log</c> in the ledger directory. <c>off</c> disables it.
    /// </summary>
    public string Fallback { get; set; } = "";

    /// <summary>
    /// Days of rotated text log files kept (<c>type: file</c> sinks and the
    /// fallback). <c>0</c> keeps every file. Default 30.
    /// </summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Whether <see cref="Fallback"/> turns the fallback off.</summary>
    public bool FallbackDisabled =>
        Fallback.Trim().ToLowerInvariant() is "off" or "none" or "false" or "no";

    /// <summary>
    /// Replaces the nulls YAML produces for a key written with no value
    /// (<c>sinks:</c>, <c>target:</c>, a bare <c>-</c> list item) with the
    /// defaults, so validation reports a missing value instead of the
    /// gateway dying on a null reference.
    /// </summary>
    public LoggingSettings Normalize()
    {
        Level ??= "info";
        Fallback ??= "";
        Sinks = (Sinks ?? new()).Select(s => s ?? new LogSinkDef()).ToList();
        foreach (var s in Sinks)
        {
            s.Type ??= "";
            s.Target ??= "";
            s.Format ??= "";
            s.Facility ??= "user";
            s.AppName ??= "confluente";
            s.CaFile ??= "";
            s.CertFile ??= "";
            s.KeyFile ??= "";
            s.ServerName ??= "";
            s.Path ??= "";
            s.Socket ??= "";
        }
        return this;
    }
}

/// <summary>One entry of <c>logging.sinks</c>.</summary>
public sealed class LogSinkDef
{
    /// <summary><c>console</c>, <c>file</c>, <c>journald</c>, <c>syslog</c> or <c>json</c>.</summary>
    public string Type { get; set; } = "";

    /// <summary>Minimum level for this sink; overrides <see cref="LoggingSettings.Level"/>.</summary>
    public string? Level { get; set; }

    /// <summary>
    /// Also write one event per <c>incidents.jsonl</c> row (category
    /// <c>Confluente.Incidents</c>). Off by default: the gateway's own lines
    /// already describe most incidents in prose.
    /// </summary>
    public bool Incidents { get; set; }

    /// <summary>
    /// syslog: <c>unix:/dev/log</c> (default), <c>udp://host:514</c>,
    /// <c>tcp://host:514</c> or <c>tls://host:6514</c>.
    /// </summary>
    public string Target { get; set; } = "";

    /// <summary>
    /// syslog: <c>rfc5424</c> or <c>rfc3164</c>. Default: <c>rfc3164</c> on a
    /// unix socket (what imuxsock and journald parse), <c>rfc5424</c> on the
    /// network.
    /// </summary>
    public string Format { get; set; } = "";

    /// <summary>syslog: facility name. Default <c>user</c>.</summary>
    public string Facility { get; set; } = "user";

    /// <summary>syslog APP-NAME / journald SYSLOG_IDENTIFIER. Default <c>confluente</c>.</summary>
    public string AppName { get; set; } = "confluente";

    /// <summary>tls: PEM CA bundle the server certificate must chain to; empty = system store.</summary>
    public string CaFile { get; set; } = "";

    /// <summary>tls: PEM client certificate for mutual TLS.</summary>
    public string CertFile { get; set; } = "";

    /// <summary>tls: PEM private key for <see cref="CertFile"/> (keep it 0600).</summary>
    public string KeyFile { get; set; } = "";

    /// <summary>tls: name to verify on the server certificate; default the target host.</summary>
    public string ServerName { get; set; } = "";

    /// <summary>
    /// json: file to append to; empty or <c>-</c> = stdout. file: the text
    /// log; empty = <c>confluente.log</c> in the ledger directory.
    /// </summary>
    public string Path { get; set; } = "";

    /// <summary>file: rotated files kept; overrides <see cref="LoggingSettings.RetentionDays"/>.</summary>
    public int? RetentionDays { get; set; }

    /// <summary>journald: native socket path; default <c>/run/systemd/journal/socket</c>.</summary>
    public string Socket { get; set; } = "";
}

/// <summary>
/// The configured sinks, owned for the life of the process. Disposing it
/// drains the queued sinks, so a fatal startup message still reaches syslog.
/// </summary>
public sealed class LogSinkSet : IDisposable
{
    internal LogSinkSet(List<LogSink> sinks, List<string> warnings, FileSink? fallback)
    {
        Sinks = sinks;
        Warnings = warnings;
        Fallback = fallback;
    }

    /// <summary>The fallback text file, or null when disabled.</summary>
    public FileSink? Fallback { get; }

    /// <summary>
    /// Startup summary: the sinks, then the fallback file when it is not one
    /// of them — e.g. <c>journald (fallback /home/u/.config/confluente/ledger/confluente.log)</c>.
    /// </summary>
    public string Describe()
    {
        var text = string.Join(", ", Sinks.Select(s => s.Description));
        return Fallback is null || Sinks.Contains(Fallback) ? text : $"{text} (fallback {Fallback.FilePath})";
    }

    /// <summary>The sinks, in configuration order.</summary>
    public IReadOnlyList<LogSink> Sinks { get; }

    /// <summary>Configuration warnings to log once the sinks are up.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// A logger factory over these sinks with the gateway's filter rules —
    /// the same rules <see cref="LogSetup.Configure"/> gives the web host.
    /// The factory does not own the sinks; this set does.
    /// </summary>
    public ILoggerFactory CreateFactory()
    {
        var options = new LoggerFilterOptions { MinLevel = LogLevel.Trace };
        foreach (var rule in LogSetup.FrameworkRules)
            options.Rules.Add(new LoggerFilterRule(null, rule.Category, rule.Level, null));
        return new LoggerFactory(Sinks, options);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        // Sinks first: draining a queue may divert its last events to the
        // fallback file, which must still be usable then.
        foreach (var sink in Sinks) sink.Dispose();
        if (Fallback is not null && !Sinks.Contains(Fallback)) Fallback.Dispose();
    }
}

/// <summary>Builds and wires the sinks described by <see cref="LoggingSettings"/>.</summary>
public static class LogSetup
{
    /// <summary>
    /// Framework categories held back regardless of sink level: the host's
    /// "Hosting failed to start" stack on a bind conflict (the gateway reports
    /// that itself in one line), and the six info lines ASP.NET writes per
    /// request, which bury the gateway's one-line summary.
    /// </summary>
    public static readonly (string Category, LogLevel Level)[] FrameworkRules =
    [
        ("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Critical),
        ("Microsoft", LogLevel.Warning),
    ];

    /// <summary>
    /// Validates <paramref name="settings"/> and creates the sinks.
    /// </summary>
    /// <param name="settings">The <c>logging:</c> block.</param>
    /// <param name="configDir">Config directory; relative file paths resolve against it.</param>
    /// <param name="logDir">
    /// Default directory for text log files — the ledger directory, which
    /// the packaged unit can always write. Defaults to <paramref name="configDir"/>.
    /// </param>
    /// <param name="journalDetected">
    /// Whether systemd connected our output to the journal (test seam;
    /// defaults to <see cref="JournaldSink.Detect"/>).
    /// </param>
    /// <exception cref="InvalidDataException">A sink is misconfigured; the message names it.</exception>
    public static LogSinkSet Build(LoggingSettings settings, string configDir, string? logDir = null,
        bool? journalDetected = null)
    {
        var defaultLevel = ParseLevel(settings.Level, "logging.level");
        if (settings.RetentionDays < 0)
            throw new InvalidDataException("logging.retention_days: must be 0 (keep all) or more");
        logDir ??= configDir;
        var defaultFile = Path.Combine(logDir, FileSink.DefaultFileName);
        var sinks = new List<LogSink>();
        var warnings = new List<string>();
        FileSink? fallback = null;
        try
        {
            if (settings.Sinks.Count == 0)
            {
                var journal = journalDetected ?? JournaldSink.Detect(Environment.GetEnvironmentVariable("JOURNAL_STREAM"));
                sinks.Add(journal
                    ? new JournaldSink(defaultLevel, false, "confluente")
                    : new ConsoleSink(defaultLevel, false));
            }
            for (var i = 0; i < settings.Sinks.Count; i++)
                sinks.Add(Create(settings.Sinks[i], $"logging.sinks[{i}]", defaultLevel, configDir, defaultFile,
                    settings.RetentionDays, warnings));

            // Every sink falls back to one text file. A configured file sink
            // on the same path *is* the fallback — one writer per file, and
            // events it already took are not written twice.
            if (!settings.FallbackDisabled)
            {
                var path = settings.Fallback.Trim().Length > 0 ? Keys.ResolvePath(settings.Fallback.Trim(), configDir) : defaultFile;
                var existing = sinks.OfType<FileSink>().FirstOrDefault(f => f.FilePath == path);
                fallback = existing ?? new FileSink(LogLevel.Trace, true, path, settings.RetentionDays,
                    restrictDir: path == defaultFile);
                foreach (var sink in sinks)
                    sink.UseFallback(fallback, alsoConfiguredSink: existing is not null);
            }
        }
        catch
        {
            foreach (var s in sinks) s.Dispose();
            throw;
        }
        return new LogSinkSet(sinks, warnings, fallback);
    }

    /// <summary>
    /// Replaces the host's logging providers with <paramref name="sinks"/>
    /// and applies <see cref="FrameworkRules"/>. Sink levels do the rest, so
    /// the builder's own minimum is opened to Trace.
    /// </summary>
    public static void Configure(ILoggingBuilder builder, LogSinkSet sinks)
    {
        builder.ClearProviders();
        builder.SetMinimumLevel(LogLevel.Trace);
        foreach (var (category, level) in FrameworkRules)
            builder.AddFilter(category, level);
        foreach (var sink in sinks.Sinks)
            builder.AddProvider(sink);
    }

    /// <summary>Parses a level name.</summary>
    /// <exception cref="InvalidDataException">Unknown name.</exception>
    public static LogLevel ParseLevel(string? name, string where) => name?.Trim().ToLowerInvariant() switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "info" or "information" => LogLevel.Information,
        "warn" or "warning" => LogLevel.Warning,
        "error" => LogLevel.Error,
        "critical" => LogLevel.Critical,
        "none" or "off" => LogLevel.None,
        _ => throw new InvalidDataException(
            $"{where}: unknown level '{name}' (trace, debug, info, warning, error, critical, none)")
    };

    private static LogSink Create(LogSinkDef def, string where, LogLevel defaultLevel, string configDir,
        string defaultFile, int defaultRetention, List<string> warnings)
    {
        var level = def.Level is null ? defaultLevel : ParseLevel(def.Level, where + ".level");
        var app = string.IsNullOrWhiteSpace(def.AppName) ? "confluente" : def.AppName;
        switch (def.Type.Trim().ToLowerInvariant())
        {
            case "console":
                return new ConsoleSink(level, def.Incidents);

            case "file":
            {
                var retention = def.RetentionDays ?? defaultRetention;
                if (retention < 0) throw new InvalidDataException($"{where}.retention_days: must be 0 (keep all) or more");
                var path = def.Path.Trim().Length > 0 ? Keys.ResolvePath(def.Path.Trim(), configDir) : defaultFile;
                return new FileSink(level, def.Incidents, path, retention, restrictDir: path == defaultFile);
            }

            case "journald":
                return new JournaldSink(level, def.Incidents, app,
                    def.Socket.Length > 0 ? Keys.ResolvePath(def.Socket, configDir) : "");

            case "json":
                return new JsonSink(level, def.Incidents,
                    def.Path is "" or "-" ? null : Keys.ResolvePath(def.Path, configDir));

            case "syslog":
            {
                SyslogTarget target;
                try { target = SyslogTarget.Parse(def.Target); }
                catch (InvalidDataException ex) { throw new InvalidDataException($"{where}: {ex.Message}"); }
                var format = def.Format.Trim().ToLowerInvariant() switch
                {
                    "" => target.IsNetwork ? "rfc5424" : "rfc3164",
                    "rfc5424" or "5424" => "rfc5424",
                    "rfc3164" or "3164" or "bsd" => "rfc3164",
                    _ => throw new InvalidDataException($"{where}: unknown format '{def.Format}' (rfc5424, rfc3164)")
                };
                try { SyslogSink.FacilityCode(def.Facility); }
                catch (InvalidDataException ex) { throw new InvalidDataException($"{where}: {ex.Message}"); }
                var transport = Transport(def, target, where, configDir);
                if (target.Scheme is "udp" or "tcp" && !target.IsLoopback)
                    warnings.Add($"{where}: {target} sends log lines off this machine unencrypted — use tls:// " +
                                 "for a server reached over an untrusted network");
                return new SyslogSink(level, def.Incidents, target, format, def.Facility, app, transport);
            }

            default:
                throw new InvalidDataException(
                    $"{where}: unknown sink type '{def.Type}' (console, file, journald, syslog, json)");
        }
    }

    private static ILogTransport Transport(LogSinkDef def, SyslogTarget target, string where, string configDir)
    {
        var tlsSet = def.CaFile.Length + def.CertFile.Length + def.KeyFile.Length + def.ServerName.Length > 0;
        if (tlsSet && target.Scheme != "tls")
            throw new InvalidDataException($"{where}: ca_file/cert_file/key_file/server_name need a tls:// target");
        if (def.KeyFile.Length > 0 && def.CertFile.Length == 0)
            throw new InvalidDataException($"{where}: key_file is set without cert_file");
        switch (target.Scheme)
        {
            case "unix": return DatagramTransport.Unix(target.Path);
            case "udp": return DatagramTransport.Udp(target.Host, target.Port);
            case "tcp": return new StreamTransport(target.Host, target.Port, null);
        }
        // tls: load every file now, so a wrong path or a malformed PEM stops
        // startup with the file named — not a silent stream of failed sends.
        string Resolve(string p) => p.Length == 0 ? "" : Keys.ResolvePath(p, configDir);
        var ca = Resolve(def.CaFile);
        var cert = Resolve(def.CertFile);
        var key = Resolve(def.KeyFile);
        foreach (var f in new[] { ca, cert, key })
            if (f.Length > 0 && !File.Exists(f))
                throw new InvalidDataException($"{where}: file not found: {f}");
        try
        {
            var tls = StreamTransport.TlsOptions(
                def.ServerName.Length > 0 ? def.ServerName : target.Host, ca, cert, key);
            return new StreamTransport(target.Host, target.Port, tls);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            throw new InvalidDataException($"{where}: cannot load TLS material: {ex.Message}");
        }
    }
}

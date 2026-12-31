// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Confluente;
using Confluente.Dashboard;
using Confluente.Dashboard.Reading;
using Microsoft.Extensions.FileProviders;

if (args.Length > 0 && (args[0] == "--version" || args[0] == "-V" || args[0] == "version"))
{
    Console.WriteLine($"confluente-dashboard {Version()}");
    return;
}

// Same config directory as the gateway: the dashboard reads gateway.yaml for
// the ledger path and bind, and dashboard.yaml for its own settings.
var configDir = ResolveDir(args.Length > 0 ? args[0] : "config");
AppConfig gatewayCfg;
DashboardSettings cfg;
try
{
    gatewayCfg = ConfigLoader.Load(configDir);
    cfg = DashboardSettings.Load(configDir);
}
catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
{
    Console.Error.WriteLine($"[confluente-dashboard] configuration error: {ex.Message}");
    Environment.ExitCode = 1;
    return;
}

// Same rule as the gateway's token, for the same reason: every local process
// can reach a loopback port, so a weak token is no boundary at all. The
// dashboard serves the full spend history, so it refuses to start without a
// real one. A length floor as well as the empty check: sign-in is an
// unthrottled yes/no oracle, so a hand-typed `token: abc` is guessable in
// milliseconds. MinTokenLength is well under the documented 48-hex mint.
const int MinTokenLength = 16;
if (cfg.Token.Length < MinTokenLength)
{
    var why = cfg.Token.Length == 0
        ? "no token configured"
        : $"the configured token is too short ({cfg.Token.Length} chars; {MinTokenLength} minimum)";
    Console.Error.WriteLine(
        $"[confluente-dashboard] refusing to start: {why} in {Path.Combine(configDir, "dashboard.yaml")}. " +
        "Mint one: openssl rand -hex 24 > ~/.secrets/confluente-dashboard.key && chmod 600 ~/.secrets/confluente-dashboard.key " +
        "then set token_file to that path.");
    Environment.ExitCode = 1;
    return;
}

// Warn on a secret readable by anyone but its owner, as the gateway does for
// its own key files. A file written by hand under the default umask is
// group/other readable, and the token is the whole auth boundary here.
WarnLooseSecret(cfg.TokenFile, configDir);
WarnLooseSecret(cfg.GatewayTokenFile, configDir);

// ledger_dir is a gateway setting; relative values resolve against the config
// dir, not this process's CWD — the same rule the gateway applies, so both
// agree on which directory they mean.
var ledgerDir = Path.IsPathRooted(gatewayCfg.Gateway.LedgerDir)
    ? gatewayCfg.Gateway.LedgerDir
    : Path.GetFullPath(Path.Combine(configDir, gatewayCfg.Gateway.LedgerDir));

// Default the gateway URL to the gateway's own bind: the usual case is both
// on this machine, and making the user restate it invites the two drifting.
var gatewayUrl = cfg.GatewayUrl.Length > 0 ? cfg.GatewayUrl : gatewayCfg.Gateway.Bind.Split(';')[0];
var gatewayToken = cfg.ResolveGatewayToken(configDir, gatewayCfg.Gateway.Token);

var reports = new ReportStore(ledgerDir);
var http = new HttpClient();
var probe = new GatewayProbe(http, gatewayUrl, gatewayToken);

Console.WriteLine($"[confluente-dashboard] {Version()} listening on {cfg.Bind} (config {configDir})");
Console.WriteLine($"[confluente-dashboard] reading ledger {ledgerDir}" +
    (reports.Available ? "" : " — directory does not exist yet"));
Console.WriteLine($"[confluente-dashboard] gateway {gatewayUrl}" +
    (gatewayToken.Length == 0 ? " (no token: live state unavailable, liveness only)" : ""));

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls(cfg.Bind);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
var app = builder.Build();

// Poll the gateway on a timer in the background: one caller at a fixed rate,
// regardless of how many browser tabs are open. Every SSE client is fed from
// this one snapshot.
var lifetime = app.Lifetime;
_ = Task.Run(async () =>
{
    var ct = lifetime.ApplicationStopping;
    var period = TimeSpan.FromSeconds(Math.Max(1, cfg.PollSeconds));
    while (!ct.IsCancellationRequested)
    {
        await probe.PollAsync(cfg.WindowDays, ct);
        try { await Task.Delay(period, ct); }
        catch (OperationCanceledException) { break; }
    }
});

// Same DNS-rebinding guard the gateway runs, and for a stronger reason here:
// this surface is meant to be opened in a browser, so a page whose DNS flips
// to 127.0.0.1 after load would become same-origin with it. HostGuard is
// reused rather than re-derived so both agree on what counts as this machine.
var allowedHosts = HostGuard.AllowedHosts(cfg.Bind);
app.Use(async (ctx, next) =>
{
    if (!HostGuard.IsAllowed(ctx.Request.Host.Host, allowedHosts))
    {
        ctx.Response.StatusCode = (int)HttpStatusCode.MisdirectedRequest;
        await ctx.Response.WriteAsync("unrecognized Host header", ctx.RequestAborted);
        return;
    }
    // The page is self-contained — vendored Bootstrap, own modules, no CDN and
    // no inline script — so it can run under a CSP with no 'unsafe-inline'.
    // That is what makes any injected string inert rather than merely unlikely
    // to be script.
    ctx.Response.Headers["Content-Security-Policy"] =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
        "connect-src 'self'; font-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    await next();
});

// ---- static files ----

// Served from the assembly's own wwwroot. UseStaticFiles is given an explicit
// provider because the process may be launched from anywhere.
var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
if (Directory.Exists(webRoot))
{
    app.UseDefaultFiles(new DefaultFilesOptions
    {
        FileProvider = new PhysicalFileProvider(webRoot),
        DefaultFileNames = new List<string> { "index.html" }
    });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(webRoot),
        // The HTML shell is the auth gate's own page and must never be cached
        // stale; the vendored assets are versioned by the package and may be.
        OnPrepareResponse = c =>
        {
            var path = c.File.Name;
            c.Context.Response.Headers.CacheControl =
                path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "no-store" : "max-age=3600";
        }
    });
}

// ---- auth ----

// Bumped by every sign-out. Open SSE streams compare against the value they
// opened with and stop when it moves, which is the only way a connection whose
// headers are already on the wire can learn that the session ended.
var sessionEpoch = 0;

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

// Sign-in: the browser posts the token once and gets the cookie. Separate from
// the API so a wrong token yields a plain 401 the page can show, rather than
// every panel failing on its own.
app.MapPost("/api/session", async (HttpContext ctx) =>
{
    string sent;
    try
    {
        var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted);
        sent = body.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? "" : "";
    }
    catch (JsonException) { sent = ""; }

    if (sent.Length == 0 || !Auth.FixedTimeEquals(sent, cfg.Token))
    {
        ctx.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error = "invalid token" }, ctx.RequestAborted);
        return;
    }
    DashboardAuth.IssueCookie(ctx, cfg.Token);
    await ctx.Response.WriteAsJsonAsync(new { ok = true }, ctx.RequestAborted);
});

app.MapDelete("/api/session", (HttpContext ctx) =>
{
    DashboardAuth.ClearCookie(ctx);
    // Ends every open stream, not just this caller's: there is one session
    // here (one token, one user), so signing out means all of them.
    Interlocked.Increment(ref sessionEpoch);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/session", (HttpContext ctx) =>
    Results.Json(new { authenticated = DashboardAuth.IsAuthenticated(ctx, cfg.Token) }));

// ---- data ----

// One place that decides whether a data request is allowed, so a new endpoint
// cannot be added without one.
bool Denied(HttpContext ctx)
{
    if (DashboardAuth.IsAuthenticated(ctx, cfg.Token)) return false;
    ctx.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
    return true;
}

// Upper bound on a requested window. Clamped to ledger_retention_days the way
// the gateway's /stats is: past it the files have been pruned, so a larger
// number reports a shorter window than it claims — and it bounds how many
// distinct windows a caller can ask the report store to hold.
var maxWindowDays = gatewayCfg.Gateway.LedgerRetentionDays > 0
    ? gatewayCfg.Gateway.LedgerRetentionDays
    : 3650;

int WindowDays(HttpContext ctx) =>
    int.TryParse(ctx.Request.Query["days"], out var d) && d > 0
        ? Math.Min(d, maxWindowDays) : Math.Min(cfg.WindowDays, maxWindowDays);

// The whole view in one response: history from the files, live state from the
// gateway poll. One request rather than six, so every panel on the page is
// showing the same instant — panels that each fetched their own slice would
// disagree during a busy minute.
app.MapGet("/api/overview", (HttpContext ctx) =>
{
    if (Denied(ctx)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
    return Results.Json(Overview(WindowDays(ctx)));
});

app.MapGet("/api/report", (HttpContext ctx) =>
{
    if (Denied(ctx)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
    return Results.Json(reports.Report(WindowDays(ctx)));
});

app.MapGet("/api/live", (HttpContext ctx) =>
{
    if (Denied(ctx)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
    return Results.Json(Live());
});

// Server-Sent Events: the page opens one EventSource and receives a fresh
// overview each time the server polls. Plain text/event-stream, read with the
// browser's own EventSource — no library, no websocket upgrade to reason about.
app.MapGet("/api/stream", async (HttpContext ctx) =>
{
    if (Denied(ctx))
    {
        await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized" }, ctx.RequestAborted);
        return;
    }
    var days = WindowDays(ctx);
    var openedAtEpoch = Volatile.Read(ref sessionEpoch);
    ctx.Response.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    // Proxies that buffer would defeat the point; this is the conventional
    // opt-out and is harmless when nothing is in front.
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    var ct = ctx.RequestAborted;
    var period = TimeSpan.FromSeconds(Math.Max(1, cfg.PollSeconds));
    try
    {
        // Send immediately so the page paints without waiting a full period.
        await SendEvent(ctx, "overview", Overview(days), ct);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(period, ct);
            // Stop when a sign-out happened after this stream opened.
            // Re-running IsAuthenticated would be useless here: the request's
            // cookie header was captured at connect and never changes, and
            // cfg.Token is fixed at startup, so it would return the same
            // answer forever. A server-side epoch is the only thing a
            // long-lived connection can observe. The page closes its own
            // stream before signing out, but a stream opened by another tab
            // would otherwise outlive the session and keep pushing the ledger.
            if (Volatile.Read(ref sessionEpoch) != openedAtEpoch) break;
            await SendEvent(ctx, "overview", Overview(days), ct);
        }
    }
    // A closed tab aborts the request. Normal, not an error.
    catch (OperationCanceledException) { }
});

Dictionary<string, object?> Live()
{
    return new Dictionary<string, object?>
    {
        ["configured"] = probe.Configured,
        ["reachable"] = probe.Reachable,
        ["error"] = probe.Error,
        ["last_seen"] = probe.LastSeen?.ToString("o"),
        ["gateway_url"] = gatewayUrl,
        // Passed through verbatim: /stats is the gateway's own schema and
        // re-shaping it here would be a second place to keep in step. The
        // probe hands out a detached JsonElement, safe to serialize at any
        // later time.
        ["stats"] = probe.Snapshot
    };
}

Dictionary<string, object?> Overview(int days) => new()
{
    ["dashboard_version"] = Version(),
    ["generated_at"] = DateTime.UtcNow.ToString("o"),
    ["read_only"] = cfg.ReadOnly,
    ["report"] = reports.Report(days),
    ["live"] = Live()
};

try
{
    app.Run();
}
catch (IOException ex)
{
    // Almost always the port: say so in one line instead of a stack.
    Console.Error.WriteLine($"[confluente-dashboard] cannot bind {cfg.Bind}: {ex.Message}");
    Environment.ExitCode = 1;
}

// SSE frame: one named event, one JSON data line. The payload is serialized
// compactly and must not contain a newline, which JSON escaping guarantees.
static async Task SendEvent(HttpContext ctx, string name, object payload, CancellationToken ct)
{
    var json = JsonSerializer.Serialize(payload);
    var frame = $"event: {name}\ndata: {json}\n\n";
    await ctx.Response.WriteAsync(frame, Encoding.UTF8, ct);
    await ctx.Response.Body.FlushAsync(ct);
}

// Mirrors the gateway's WarnLooseKeyFile, which is a local function in its own
// Program.cs and so cannot be called from here.
static void WarnLooseSecret(string file, string configDir)
{
    if (string.IsNullOrEmpty(file) || !OperatingSystem.IsLinux()) return;
    var path = Keys.ResolvePath(file, configDir);
    if (!File.Exists(path)) return;
    const UnixFileMode groupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
    if ((File.GetUnixFileMode(path) & groupOrOther) != 0)
        Console.Error.WriteLine(
            $"[confluente-dashboard] warning: secret file '{file}' is group/other accessible — run: chmod 600 {path}");
}

static string Version() =>
    Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        is string v ? v.Split('+')[0] : "dev";

// `dotnet run` launches with CWD = project dir, which would break a relative
// config path. Resolve against the shell's PWD, as the gateway does.
static string ResolveDir(string dir)
{
    if (Path.IsPathRooted(dir)) return dir;
    var pwd = Environment.GetEnvironmentVariable("PWD");
    return Path.GetFullPath(dir, string.IsNullOrEmpty(pwd) ? Directory.GetCurrentDirectory() : pwd);
}

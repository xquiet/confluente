// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Confluente;
using Confluente.Logging;
using Confluente.Providers;
using Confluente.Wire;
using Microsoft.AspNetCore.Connections;

// ---- CLI subcommands (before the server starts) ----

if (args.Length > 0 && args[0] == "prices")
{
    // `prices update [dir]` — dir defaults to config/
    var dir = ResolveDir(args.Length > 1 && args[1] != "update" ? args[1]
            : args.Length > 2 ? args[2]
            : "config");
    await CliPrices(dir);
    return;
}

if (args.Length > 0 && args[0] == "force")
{
    var dir = ResolveDir(args.Length > 2 ? args[2] : "config");
    CliForce(dir, args.Length > 1 ? args[1] : "");
    return;
}

if (args.Length > 0 && (args[0] == "--version" || args[0] == "-V" || args[0] == "version"))
{
    Console.WriteLine($"confluente {AppVersion()}");
    return;
}

// ---- server ----

var configDir = ResolveDir(args.Length > 0 ? args[0] : "config");
AppConfig cfg;
try { cfg = ConfigLoader.Load(configDir); }
catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
{
    // A misconfigured path is the usual cause — say which file, not a stack.
    Console.Error.WriteLine($"[confluente] configuration error: {ex.Message}");
    Environment.ExitCode = 1;
    return;
}
// Logging comes up before anything else can fail: a refusal to start must
// reach the journal or syslog, not only a terminal nobody is watching. A
// broken logging: block itself can only be reported on stderr.
//
// ledger_dir is a setting inside gateway.yaml: relative values resolve
// against the config dir (not dotnet run's CWD), so `ledger` means
// config/ledger regardless of how the gateway was launched. It is resolved
// here because it is also where the fallback text log lives by default — the
// one directory the packaged unit is guaranteed to be able to write.
var ledgerDir = Path.IsPathRooted(cfg.Gateway.LedgerDir)
    ? cfg.Gateway.LedgerDir
    : Path.GetFullPath(Path.Combine(configDir, cfg.Gateway.LedgerDir));
LogSinkSet logSinks;
try { logSinks = LogSetup.Build(cfg.Gateway.Logging, configDir, ledgerDir); }
catch (InvalidDataException ex)
{
    Console.Error.WriteLine($"[confluente] configuration error: {ex.Message}");
    Environment.ExitCode = 1;
    return;
}
// Disposed last, on every exit path: drains the queued sinks so a fatal
// line still reaches a remote syslog before the process ends.
using var logSinksLifetime = logSinks;
var loggerFactory = logSinks.CreateFactory();
var log = loggerFactory.CreateLogger(LogCategories.Gateway);
var requestLog = loggerFactory.CreateLogger(LogCategories.Requests);
foreach (var warning in logSinks.Warnings)
    log.Warn(warning);
// The token is the whole authentication boundary: every local process can
// reach the loopback bind, so a shipped-default or empty token means no
// boundary at all. Refuse to start rather than run wide open.
if (cfg.Gateway.Token.Length == 0 || cfg.Gateway.Token == GatewaySettings.DefaultToken)
{
    // No generated token in the hint: this line can reach the journal or a
    // remote syslog, and a secret suggested there is a secret already leaked.
    log.Critical(
        $"refusing to start: 'token:' in {Path.Combine(configDir, "gateway.yaml")} is " +
        $"{(cfg.Gateway.Token.Length == 0 ? "empty" : "still the shipped default")}. " +
        "Mint one into token_file: openssl rand -hex 24 > ~/.secrets/confluente.key && chmod 600 ~/.secrets/confluente.key");
    Environment.ExitCode = 1;
    return;
}
// Warn about key files broader than 0600 — a key is a secret, and a file
// written by hand under the default umask is group/other readable.
foreach (var p in cfg.Providers.Values)
    WarnLooseKeyFile(log, p.KeyFile, configDir);
foreach (var m in cfg.Models)
    WarnLooseKeyFile(log, m.KeyFile, configDir);
WarnLooseKeyFile(log, cfg.Gateway.TokenFile, configDir);
foreach (var sink in cfg.Gateway.Logging.Sinks)
    WarnLooseKeyFile(log, sink.KeyFile, configDir);
// auth: none sends no credential at all — fine for a local Ollama server,
// unsafe for anything reachable over the network. Warn rather than refuse:
// a firewalled LAN box is a legitimate if unusual setup.
foreach (var (name, p) in cfg.Providers)
    if (p.Auth == "none" && !IsLoopbackApiBase(p.ApiBase))
        log.Warn($"provider '{name}' is auth: none but its api_base ('{p.ApiBase}') " +
            "is not loopback — that sends every request with no credential to a non-local host.",
            ("provider", name));

log.Info($"{AppVersion()} listening on {cfg.Gateway.Bind} (config {configDir})",
    ("version", AppVersion()), ("bind", cfg.Gateway.Bind), ("config_dir", configDir));
// Say where the log goes whenever it is anywhere but this terminal.
if (logSinks.Sinks.Count != 1 || logSinks.Sinks[0] is not ConsoleSink)
    log.Info("logging to " + logSinks.Describe());
var prices = PriceStore.Load(configDir, cfg.Models, cfg.Gateway.PriceTtlDays);
// A local model's zero-priced seed is never fetched from anywhere and never
// goes stale — "run prices update" would nag forever about a price that will
// never change. Models on an auth: none provider are the only ones this
// applies to; a paid provider's seed still deserves the warning.
var unpricedProviderModels = cfg.Models
    .Where(m => cfg.Providers.TryGetValue(m.Provider, out var p) && p.Auth == "none")
    .Select(m => m.Id).ToHashSet();
foreach (var stale in prices.StaleModels(DateTime.UtcNow))
    if (!unpricedProviderModels.Contains(stale))
        log.Warn($"price for '{stale}' is stale/unverified — run: dotnet run -- prices update", ("model", stale));

var pinFile = new PinFile(Path.Combine(configDir, ".force"));
PrintStartupSummary(log, cfg, pinFile.Value);

var builder = WebApplication.CreateSlimBuilder(args);
// The host logs through the same sinks. LogSetup.FrameworkRules keeps the
// bind-conflict "Hosting failed to start" stack (reported below in one line)
// and ASP.NET's six info lines per request out of them; any other startup
// failure still crashes with the full unhandled-exception dump.
LogSetup.Configure(builder.Logging, logSinks);
builder.WebHost.UseUrls(cfg.Gateway.Bind);
var app = builder.Build();

// Everything that writes or reads the ledger directory (resolved above, with
// the logging setup) lives here; the middlewares below capture the incident
// log, so this block sits before them.
var ledger = new Ledger(ledgerDir, cfg.Gateway.LedgerRetentionDays);
var incidentLog = new IncidentLog(ledgerDir, cfg.Gateway.LedgerRetentionDays, cfg.Gateway.Incidents,
    logger: loggerFactory.CreateLogger(LogCategories.Incidents));
if (cfg.Gateway.Incidents)
    log.Info($"issues logged to {Path.Combine(ledgerDir, "incidents.jsonl")}");
var metrics = new Metrics(ledgerDir, incidents: incidentLog);
// Count every row the ledger writes, from whichever of the three paths wrote
// it. See Ledger.OnAppend for why this is an observer and not a call per site.
ledger.OnAppend = metrics.RecordServed;
var quotaTracker = new QuotaTracker(ledgerDir, cfg.Gateway.SubscriptionQuotaLimit,
    utilizationLimit: cfg.Gateway.SubscriptionUtilizationLimit);
var sessions = new SessionTracker();
var failureTracker = new FailureTracker(cfg.Gateway.ProviderFailureLimit, cfg.Gateway.ProviderQuarantineSeconds);
var localProbe = new LocalUpstreamProbe();
// Only subscription-eligible models can burn subscription quota, so the soft
// filter only ever tests these. Fixed at startup with the rest of the registry.
var subscriptionModelIds = cfg.Models.Where(m => m.Subscription).Select(m => m.Id).ToList();
var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

// DNS-rebinding guard: a loopback bind is not an origin boundary. An
// attacker-controlled domain whose DNS flips to 127.0.0.1 after the page
// loads becomes same-origin with the gateway, and the browser then issues
// credentialed requests CORS no longer restricts. Kestrel accepts any Host
// header, so the check belongs here — only names that genuinely resolve to
// this machine are allowed through.
var allowedHosts = HostGuard.AllowedHosts(cfg.Gateway.Bind);
app.Use(async (ctx, next) =>
{
    if (!HostGuard.IsAllowed(ctx.Request.Host.Host, allowedHosts))
    {
        // 421 Misdirected Request: this server does not answer for that name.
        Note(incidentLog, "host_rejected", null, null, 421,
            "unrecognized Host header: " + ctx.Request.Host.Host, false, null, new List<string>(), null);
        ctx.Response.StatusCode = (int)HttpStatusCode.MisdirectedRequest;
        await ctx.Response.WriteAsJsonAsync(
            ErrorEnvelope("invalid_request_error", "unrecognized Host header"), ctx.RequestAborted);
        return;
    }
    await next();
});

// Concurrency cap: bound simultaneous /v1/messages requests so a runaway
// client cannot drive unbounded upstream spend. Reject (429) rather than
// queue, so the client sees backpressure immediately.
if (cfg.Gateway.MaxConcurrentRequests > 0)
{
    var gate = new SemaphoreSlim(cfg.Gateway.MaxConcurrentRequests);
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path == "/v1/messages" && HttpMethods.IsPost(ctx.Request.Method))
        {
            if (!await gate.WaitAsync(0, ctx.RequestAborted))
            {
                Note(incidentLog, "concurrency_rejected", null, null, 429,
                    "too many concurrent requests", false, null, new List<string>(), null);
                ctx.Response.StatusCode = (int)HttpStatusCode.TooManyRequests;
                await ctx.Response.WriteAsJsonAsync(
                    ErrorEnvelope("rate_limit_error", "too many concurrent requests"), ctx.RequestAborted);
                return;
            }
            try { await next(); }
            finally { gate.Release(); }
        }
        else
        {
            await next();
        }
    });
}

// Liveness probe: open (the wrappers hit it with no auth to detect a running
// gateway) but no version string — no reason to fingerprint the build to an
// unauthenticated caller.
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/v1/models", (HttpContext ctx) =>
{
    var authReason = RequireAuth(ctx, cfg);
    if (authReason != null)
    {
        Note(incidentLog, "auth_rejected", null, null, 401, authReason, false, null, new List<string>(), null);
        return Results.Json(ErrorEnvelope("authentication_error", authReason),
            statusCode: (int)HttpStatusCode.Unauthorized);
    }

    // context_window from the registry lets discovery-aware clients (Claude
    // Code with CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1) plan
    // auto-compact against the real window instead of assuming 200k.
    var ctxById = cfg.Models.Where(m => !m.Disabled).ToDictionary(m => m.Id, m => m.Context);
    var ids = new List<string> { "auto" };
    ids.AddRange(ctxById.Keys);
    var data = ids.Select(id => new Dictionary<string, object?>
    {
        ["type"] = "model",
        ["id"] = id,
        ["display_name"] = id,
        ["created_at"] = "2026-08-15",
        ["context_window"] = ctxById.TryGetValue(id, out var c) ? c : null
    }).ToList();
    return Results.Json(new { data, has_more = false, first_id = ids[0], last_id = ids[^1] });
});

// Operational snapshot: what this instance has served and what went wrong.
// Authenticated like /v1/messages, never open like /healthz — these numbers
// are the instance's spend and a fingerprint of its configuration.
app.MapGet("/stats", async (HttpContext ctx) =>
{
    var authReason = RequireAuth(ctx, cfg);
    if (authReason != null)
    {
        Note(incidentLog, "auth_rejected", null, null, 401, authReason, false, null, new List<string>(), null);
        return Results.Json(ErrorEnvelope("authentication_error", authReason),
            statusCode: (int)HttpStatusCode.Unauthorized);
    }

    // ?days= widens the replay window. Clamped to the retention, because
    // files past it have been pruned: a larger number would quietly report a
    // shorter window than it claims.
    var days = cfg.Gateway.StatsWindowDays;
    if (int.TryParse(ctx.Request.Query["days"], out var asked) && asked > 0)
        days = cfg.Gateway.LedgerRetentionDays > 0 ? Math.Min(asked, cfg.Gateway.LedgerRetentionDays) : asked;

    var now = DateTime.UtcNow;
    var snapshot = metrics.Snapshot(days, AppVersion(), now);
    // Live in-process state the files cannot carry: which providers and models
    // are benched right now, and how close the subscription is to its ceiling.
    // This is the half of the picture a ledger reader can never reconstruct.
    snapshot["quarantine"] = new Dictionary<string, object?>
    {
        ["providers"] = failureTracker.QuarantinedProviders(now).OrderBy(p => p).ToList(),
        ["models"] = quotaTracker.QuarantinedIds(now).OrderBy(m => m).ToList(),
        ["subscription_blocked"] = quotaTracker.UtilizationBlocked(now)
    };
    snapshot["subscription"] = new Dictionary<string, object?>
    {
        ["limit_per_5h"] = cfg.Gateway.SubscriptionQuotaLimit,
        ["utilization_limit"] = cfg.Gateway.SubscriptionUtilizationLimit,
        ["used_per_model"] = subscriptionModelIds
            .ToDictionary(id => id, id => quotaTracker.CountInWindow(id, now)),
        ["exhausted"] = quotaTracker.ExhaustedIds(subscriptionModelIds, now).OrderBy(m => m).ToList()
    };
    // The registry and the switches that shape routing, so the reader can tell
    // a model missing from the breakdown ("never picked") from one that is not
    // eligible at all.
    snapshot["gateway"] = new Dictionary<string, object?>
    {
        ["bind"] = cfg.Gateway.Bind,
        ["default_model"] = cfg.Gateway.DefaultModel,
        ["pin"] = pinFile.Value,
        ["dry_run"] = cfg.Gateway.DryRun,
        ["affinity"] = cfg.Gateway.Affinity,
        ["subscription_mode"] = cfg.Gateway.SubscriptionMode,
        ["max_failovers"] = cfg.Gateway.MaxFailovers,
        ["max_concurrent_requests"] = cfg.Gateway.MaxConcurrentRequests,
        ["incidents_enabled"] = cfg.Gateway.Incidents
    };
    snapshot["models"] = cfg.Models.Where(m => !m.Disabled).Select(m => new Dictionary<string, object?>
    {
        ["id"] = m.Id,
        ["provider"] = m.Provider,
        ["wire"] = cfg.Providers.TryGetValue(m.Provider, out var pd) ? pd.Wire : null,
        ["context"] = m.Context,
        ["caps"] = m.Caps,
        ["quality"] = m.Quality,
        ["subscription"] = m.Subscription,
        ["auto_eligible"] = m.AutoEligible,
        // Local models cost nothing to run; a price of zero here is real, not
        // a missing seed.
        ["local"] = cfg.Providers.TryGetValue(m.Provider, out var pl) && pl.Auth == "none",
        // Key STATUS only — state plus the file/env name, never material.
        // Read per poll like the per-request resolution, so adding a key
        // shows up on the next dashboard refresh with no restart.
        ["key_state"] = cfg.Providers.TryGetValue(m.Provider, out var pk) ? Keys.Status(pk, m, configDir).State : "missing",
        ["key_source"] = cfg.Providers.TryGetValue(m.Provider, out var ps) ? Keys.Status(ps, m, configDir).Source : "provider not configured"
    }).ToList();
    // Local upstreams: whether each auth:none server (Colibri, Ollama) is
    // answering right now. Cached 30s inside the probe, so dashboard polling
    // cannot hammer the local servers.
    snapshot["local_upstreams"] = await localProbe.SnapshotAsync(cfg, http, now, ctx.RequestAborted);
    return Results.Json(snapshot);
});

app.MapPost("/v1/messages/count_tokens", async (HttpContext ctx) =>
{
    var authReason = RequireAuth(ctx, cfg);
    if (authReason != null)
    {
        Note(incidentLog, "auth_rejected", null, null, 401, authReason, false, null, new List<string>(), null);
        ctx.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
        await ctx.Response.WriteAsJsonAsync(ErrorEnvelope("authentication_error", authReason), ctx.RequestAborted);
        return;
    }
    AnthropicRequest? req = null;
    try { req = await ctx.Request.ReadFromJsonAsync<AnthropicRequest>(Json.Snake, ctx.RequestAborted); }
    catch (JsonException) { }
    var tokens = req == null ? 1 : Translator.EstimateInputTokens(req);
    await ctx.Response.WriteAsJsonAsync(new { input_tokens = tokens }, ctx.RequestAborted);
});

app.MapPost("/v1/messages", async (HttpContext ctx) =>
{
    var ct = ctx.RequestAborted;
    var authReason = RequireAuth(ctx, cfg);
    if (authReason != null)
    {
        Note(incidentLog, "auth_rejected", null, null, 401, authReason, false, null, new List<string>(), null);
        ctx.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
        await ctx.Response.WriteAsJsonAsync(ErrorEnvelope("authentication_error", authReason), ct);
        return;
    }
    // Single-user rule: a subscription bearer is forwarded only for a client
    // on this machine (Auth.IsLocalPeer has the why). 403, not 401 — a 401
    // would send Claude Code off to refresh a credential that is fine.
    if (Auth.IsOAuthBearer(ReadAuth(ctx)) && !Auth.IsLocalPeer(ctx.Connection.RemoteIpAddress))
    {
        Note(incidentLog, "auth_rejected", null, null, 403, Auth.RemoteSubscriptionReason, false, null, new List<string>(), null);
        ctx.Response.StatusCode = (int)HttpStatusCode.Forbidden;
        await ctx.Response.WriteAsJsonAsync(ErrorEnvelope("permission_error", Auth.RemoteSubscriptionReason), ct);
        return;
    }
    var nativeHeaders = new NativeRequestHeaders(
        ctx.Request.Headers["x-app"].ToString(),
        ctx.Request.Headers["anthropic-beta"].ToString(),
        ctx.Request.Headers["anthropic-version"].ToString());

    AnthropicRequest req;
    try { req = await ctx.Request.ReadFromJsonAsync<AnthropicRequest>(Json.Snake, ct) ?? throw new JsonException("empty body"); }
    catch (JsonException ex)
    {
        // name the offending field (path only — no content) so new
        // Claude Code request shapes fail loudly instead of as a bare 400
        Note(incidentLog, "bad_request", null, null, 400, ex.Message, false, null, new List<string>(), null);
        ctx.Response.StatusCode = (int)HttpStatusCode.BadRequest;
        await ctx.Response.WriteAsJsonAsync(ErrorEnvelope("invalid_request_error",
            "malformed request: " + Truncate(ex.Message, 200)), ct);
        return;
    }

    var est = Translator.EstimateInputTokens(req);
    var pin = pinFile.Value;
    var effectivePin = pin ?? (cfg.Gateway.DefaultModel != "auto" ? cfg.Gateway.DefaultModel : null);
    var isClassifier = req.QuerySource == "auto_mode";
    // query_source is a Claude Code client-internal marker, not an Anthropic
    // field — consumed above, never forwarded upstream.
    req.QuerySource = null;
    // Correlation id joining this request's console line, ledger row and
    // incident rows: 8 hex chars from 4 random bytes, no content encoded.
    var requestId = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    // Conversation digest for the ledger: a truncated hash of the stable
    // prefix plus the caller's credential, never content. Classifier calls
    // are side channels with their own tiny context, so they get none.
    var sessionKey = isClassifier ? null : SessionTracker.Key(req, ReadAuth(ctx));
    // Subscription zero-cost: on/off force the behavior regardless of this
    // request. The auto default additionally requires THIS request to carry
    // an OAuth-shaped bearer: subscription billing only works when the
    // client actually forwards one (ResolveUpstreamKey's passthrough check,
    // below), so ranking claude-* as zero-cost for a static session that can
    // never reach it just wins the routing tie and then 529s — permanently
    // outranking every real-priced candidate, including a genuinely free
    // local model, at Score 0. `on` is an explicit admin override and keeps
    // the old unconditional behavior on purpose.
    var clientBearer = ReadAuth(ctx);
    var subZero = cfg.Gateway.SubscriptionMode switch
    {
        "on" => true,
        "off" => false,
        _ => cfg.Providers.TryGetValue("anthropic", out var ap) && ap.Auth == "passthrough"
             && Auth.IsOAuthBearer(clientBearer)
    };
    var started = DateTime.UtcNow;
    var failovers = new List<string>();
    var failedProviders = new HashSet<string>();

    // Up to max_failovers + 1 attempts: the first route, then — on an
    // upstream error that is not a client-shape problem — a failover route
    // excluding the failed provider (spec §4.5: re-run the two-driver filter,
    // caps never dropped; next-cheapest or next-most-capable survives the
    // re-filter). Credit/token-quota exhaustion (402, money-word 429) benches
    // the provider for credit_exhaustion_seconds immediately — a single 402
    // proves the account is empty, strikes would only delay the re-route.
    // From the second attempt on, a forced route (request-body model or pin)
    // also falls back to the ranking when its provider is benched, so an
    // exhausted pin still gets the job done (reason forced-failover).
    var maxFailovers = Math.Max(0, cfg.Gateway.MaxFailovers);
    for (var attempt = 0; attempt <= maxFailovers; attempt++)
    {
        var now = DateTime.UtcNow;
        var canFailOver = attempt < maxFailovers;
        var excludedProviders = new HashSet<string>(failureTracker.QuarantinedProviders(now));
        excludedProviders.UnionWith(failedProviders);
        // Excluded models: 429-quarantined (the hard backstop), plus any
        // subscription model that has reached subscription_quota_limit in the
        // trailing 5h (the soft depletion filter), plus every subscription
        // model while the reported utilization is over its limit. Each
        // counter exclusion is noted once, so a switch off the subscription
        // never happens silently.
        var excludedModels = quotaTracker.QuarantinedIds(now);
        var exhausted = quotaTracker.ExhaustedIds(subscriptionModelIds, now);
        foreach (var id in quotaTracker.NewlyExhausted(exhausted))
            Note(incidentLog, "quota_soft_filter", "anthropic", id, null,
                $"{quotaTracker.CountInWindow(id, now)} subscription requests in 5h >= subscription_quota_limit {cfg.Gateway.SubscriptionQuotaLimit}",
                isClassifier, attempt, failovers, requestId);
        excludedModels.UnionWith(exhausted);
        if (quotaTracker.UtilizationBlocked(now))
            excludedModels.UnionWith(subscriptionModelIds);
        // Session affinity: models whose cache for this conversation is
        // probably still warm. Looked up per attempt, so a failover re-route
        // can land on a model that served the session moments ago.
        var warm = cfg.Gateway.Affinity
            ? sessions.Warm(sessionKey, TimeSpan.FromSeconds(cfg.Gateway.AffinityTtlSeconds))
            : null;
        var routed = Router.Route(req, cfg, prices, effectivePin, est, out var diag, classifier: isClassifier,
            exclude: excludedModels, excludeProviders: excludedProviders,
            subscriptionZeroCost: subZero, classifierSkipSubscription: !cfg.Gateway.ClassifierSubscription,
            forcedFallsBack: attempt > 0, warm: warm, warmMinTokens: cfg.Gateway.SwitchMinPrefixTokens);
        if (routed == null)
        {
            Note(incidentLog, "no_candidate", null, null, 529, diag, isClassifier, attempt, failovers, requestId);
            ctx.Response.StatusCode = 529;
            await ctx.Response.WriteAsJsonAsync(ErrorEnvelope("overloaded_error", diag), ct);
            return;
        }
        var modelDef = routed.Model;
        var modelId = modelDef.Id;
        var provider = routed.Provider;

        // Dry-run: routing decision + ledger entry, no backend call, no key needed.
        if (cfg.Gateway.DryRun)
        {
            await WriteDryRun(ctx, ct, req, routed, modelId, modelDef, failovers, started, ledger, quotaTracker, requestId, requestLog);
            return;
        }

        var (apiKey, keySource, oauthPassthrough) = ResolveUpstreamKey(provider, modelDef, configDir, clientBearer);
        if (apiKey.Length == 0 && provider.Auth != "none")
        {
            Note(incidentLog, "no_key", modelDef.Provider, modelId, 529,
                $"no key for provider '{modelDef.Provider}' ({keySource})", isClassifier, attempt, failovers, requestId);
            ctx.Response.StatusCode = 529;
            await ctx.Response.WriteAsJsonAsync(ErrorEnvelope("overloaded_error",
                $"routed to '{modelId}' but no key for provider '{modelDef.Provider}' ({keySource})"), ct);
            return;
        }

        try
        {
            await RunAttempt(ctx, ct, req, routed, provider, modelDef, modelId, apiKey, keySource,
                oauthPassthrough, http, nativeHeaders, ledger, quotaTracker, failovers, started, requestId, isClassifier, sessions, sessionKey,
                requestLog);
            failureTracker.RecordSuccess(modelDef.Provider);
            foreach (var notice in quotaTracker.DrainNotices())
                Note(incidentLog, "quota_utilization", modelDef.Provider, modelId, null,
                    notice, isClassifier, attempt, failovers, requestId);
            return;
        }
        catch (UpstreamException ex) when (canFailOver && QuotaExhaustion.IsCreditExhausted(ex.Status, ex.Body) && !ctx.Response.HasStarted)
        {
            // Credit/token quota gone: bench the provider immediately for the
            // long cooldown — no strikes, the 402 is proof enough — and
            // re-route. Sits before the 429 clause: a money-word 429 is
            // exhaustion, not transient throttling.
            failureTracker.QuarantineProvider(modelDef.Provider, DateTime.UtcNow, cfg.Gateway.CreditExhaustionSeconds);
            failovers.Add(modelId);
            failedProviders.Add(modelDef.Provider);
            log.Warn($"{modelDef.Provider}: out of credits/quota — benched {cfg.Gateway.CreditExhaustionSeconds}s, failing over",
                ("provider", modelDef.Provider), ("model", modelId), ("status", (int)ex.Status), ("request_id", requestId));
            Note(incidentLog, "credit_exhausted", modelDef.Provider, modelId, (int)ex.Status,
                ex.Body, isClassifier, attempt, failovers, requestId, cooldownSeconds: cfg.Gateway.CreditExhaustionSeconds);
            Note(incidentLog, "failover", modelDef.Provider, modelId, (int)ex.Status,
                "credit exhausted, provider benched", isClassifier, attempt, failovers, requestId);
        }
        catch (UpstreamException ex) when (canFailOver && ex.Status == HttpStatusCode.TooManyRequests && provider.Wire == "anthropic")
        {
            // Per-model quarantine (not per-provider: Opus throttles while
            // Haiku keeps working), honoring Retry-After. The provider also
            // takes a strike — a 429 here is still provider-level strain.
            quotaTracker.Quarantine(modelId, DateTime.UtcNow, ex.RetryAfterSeconds ?? 60);
            var benched = failureTracker.RecordFailure(modelDef.Provider, DateTime.UtcNow, ex.RetryAfterSeconds);
            failovers.Add(modelId);
            failedProviders.Add(modelDef.Provider);
            log.Warn($"{modelDef.Provider}/{modelId}: 429 rate limited — quarantined {ex.RetryAfterSeconds ?? 60}s, failing over",
                ("provider", modelDef.Provider), ("model", modelId), ("status", 429), ("request_id", requestId));
            Note(incidentLog, "model_quarantined", modelDef.Provider, modelId, 429,
                ex.Body, isClassifier, attempt, failovers, requestId, cooldownSeconds: ex.RetryAfterSeconds ?? 60);
            Note(incidentLog, "failover", modelDef.Provider, modelId, 429,
                "rate limited", isClassifier, attempt, failovers, requestId, retryAfterSeconds: ex.RetryAfterSeconds);
            if (benched)
                Note(incidentLog, "provider_quarantined", modelDef.Provider, modelId, 429,
                    $"{cfg.Gateway.ProviderFailureLimit} consecutive upstream errors", isClassifier, attempt, failovers, requestId,
                    cooldownSeconds: ex.RetryAfterSeconds ?? cfg.Gateway.ProviderQuarantineSeconds);
        }
        catch (UpstreamException ex) when (canFailOver && ex.Status != HttpStatusCode.BadRequest && !ctx.Response.HasStarted)
        {
            // Provider-level failure: strike it and re-route around it.
            // A 400 stays terminal — that is a request-shape problem, and
            // replaying it against every provider would only re-bill it.
            var benched = failureTracker.RecordFailure(modelDef.Provider, DateTime.UtcNow, ex.RetryAfterSeconds);
            failovers.Add(modelId);
            failedProviders.Add(modelDef.Provider);
            log.Warn($"{modelDef.Provider}/{modelId}: upstream {(int)ex.Status} — failing over",
                ("provider", modelDef.Provider), ("model", modelId), ("status", (int)ex.Status), ("request_id", requestId));
            Note(incidentLog, "upstream_error", modelDef.Provider, modelId, (int)ex.Status,
                ex.Body, isClassifier, attempt, failovers, requestId, retryAfterSeconds: ex.RetryAfterSeconds);
            Note(incidentLog, "failover", modelDef.Provider, modelId, (int)ex.Status,
                null, isClassifier, attempt, failovers, requestId);
            if (benched)
                Note(incidentLog, "provider_quarantined", modelDef.Provider, modelId, (int)ex.Status,
                    $"{cfg.Gateway.ProviderFailureLimit} consecutive upstream errors", isClassifier, attempt, failovers, requestId,
                    cooldownSeconds: ex.RetryAfterSeconds ?? cfg.Gateway.ProviderQuarantineSeconds);
        }
        catch (UpstreamException ex) when (ctx.Response.HasStarted && ex.Status != HttpStatusCode.BadRequest)
        {
            // The response is already streaming — too late to re-route
            // without corrupting the event sequence. Still strike the
            // provider, then end the stream with an error event.
            var benched = failureTracker.RecordFailure(modelDef.Provider, DateTime.UtcNow, ex.RetryAfterSeconds);
            failovers.Add(modelId);
            Note(incidentLog, "upstream_error", modelDef.Provider, modelId, (int)ex.Status,
                ex.Body, isClassifier, attempt, failovers, requestId, retryAfterSeconds: ex.RetryAfterSeconds);
            if (benched)
                Note(incidentLog, "provider_quarantined", modelDef.Provider, modelId, (int)ex.Status,
                    $"{cfg.Gateway.ProviderFailureLimit} consecutive upstream errors", isClassifier, attempt, failovers, requestId,
                    cooldownSeconds: ex.RetryAfterSeconds ?? cfg.Gateway.ProviderQuarantineSeconds);
            var (sStatus, sType) = MapUpstream(ex.Status);
            await WriteError(ctx, ct, sStatus, sType, UpstreamClientMessage(log, ex.Status, modelDef.Provider, ex.Body));
            return;
        }
        catch (UpstreamException ex)
        {
            Note(incidentLog, "upstream_error", modelDef.Provider, modelId, (int)ex.Status,
                ex.Body, isClassifier, attempt, failovers, requestId, retryAfterSeconds: ex.RetryAfterSeconds);
            var (status, errorType) = MapUpstream(ex.Status);
            await WriteError(ctx, ct, status, errorType, UpstreamClientMessage(log, ex.Status, modelDef.Provider, ex.Body));
            return;
        }
        catch (HttpRequestException ex) when (canFailOver && !ctx.Response.HasStarted)
        {
            // Connection-level failure — upstream never answered: DNS,
            // connect refused, reset while sending. Same treatment as a
            // provider error: strike it and re-route around it once.
            var benched = failureTracker.RecordFailure(modelDef.Provider, DateTime.UtcNow);
            failovers.Add(modelId);
            failedProviders.Add(modelDef.Provider);
            log.Warn($"{modelDef.Provider}: connection failed ({ex.InnerException?.Message ?? ex.Message}) — failing over",
                ("provider", modelDef.Provider), ("model", modelId), ("request_id", requestId));
            Note(incidentLog, "transport_error", modelDef.Provider, modelId, null,
                ex.InnerException?.Message ?? ex.Message, isClassifier, attempt, failovers, requestId);
            Note(incidentLog, "failover", modelDef.Provider, modelId, null,
                "connection failed", isClassifier, attempt, failovers, requestId);
            if (benched)
                Note(incidentLog, "provider_quarantined", modelDef.Provider, modelId, null,
                    $"{cfg.Gateway.ProviderFailureLimit} consecutive upstream errors", isClassifier, attempt, failovers, requestId,
                    cooldownSeconds: cfg.Gateway.ProviderQuarantineSeconds);
        }
        catch (HttpRequestException ex)
        {
            // Already streaming, or the failover attempt also failed to
            // connect: surface a 529 (or an SSE error event) — the client
            // retries 529s.
            Note(incidentLog, "transport_error", modelDef.Provider, modelId, null,
                ex.InnerException?.Message ?? ex.Message, isClassifier, attempt, failovers, requestId);
            await WriteError(ctx, ct, 529, "overloaded_error",
                $"upstream {modelDef.Provider} unreachable: {Truncate(ex.InnerException?.Message ?? ex.Message, 200)}");
            return;
        }
        catch (IOException ex) when (canFailOver && !ctx.Response.HasStarted)
        {
            // Transport broke mid-send (connection reset by peer while
            // uploading the body) — no answer from upstream either.
            var benched = failureTracker.RecordFailure(modelDef.Provider, DateTime.UtcNow);
            failovers.Add(modelId);
            failedProviders.Add(modelDef.Provider);
            log.Warn($"{modelDef.Provider} transport error ({ex.Message}) — failing over",
                ("provider", modelDef.Provider), ("model", modelId), ("request_id", requestId));
            Note(incidentLog, "transport_error", modelDef.Provider, modelId, null,
                ex.Message, isClassifier, attempt, failovers, requestId);
            Note(incidentLog, "failover", modelDef.Provider, modelId, null,
                "transport error", isClassifier, attempt, failovers, requestId);
            if (benched)
                Note(incidentLog, "provider_quarantined", modelDef.Provider, modelId, null,
                    $"{cfg.Gateway.ProviderFailureLimit} consecutive upstream errors", isClassifier, attempt, failovers, requestId,
                    cooldownSeconds: cfg.Gateway.ProviderQuarantineSeconds);
        }
        catch (IOException ex)
        {
            // Transport failure after the response started, or on the
            // failover attempt: the stream is gone either way — nothing to
            // write to.
            Note(incidentLog, "transport_error", modelDef.Provider, modelId, null,
                ex.Message, isClassifier, attempt, failovers, requestId);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client went away — nothing to answer.
            return;
        }
    }
});

try
{
    app.Run();
}
catch (IOException ex) when (ex.InnerException is AddressInUseException)
{
    // A second instance on the same bind. The gateway already running keeps
    // serving — this one just says so in one line instead of dumping the
    // unhandled Kestrel stack.
    log.Critical(
        $"cannot bind {cfg.Gateway.Bind}: address already in use — another instance is running. " +
        $"Find it: ss -tlnp | grep {BindPort(cfg.Gateway.Bind)}   or kill it: pkill -f Confluente",
        ("bind", cfg.Gateway.Bind));
    Environment.ExitCode = 1;
}

// ---- helpers ----

// Startup view of what routing will do: the mode (pin / default / auto) and
// every enabled model grouped by provider, so the console says up front which
// backends this instance can reach.
static void PrintStartupSummary(ILogger log, AppConfig cfg, string? pin)
{
    var mode = pin != null ? $"pinned to '{pin}' (.force)"
        : cfg.Gateway.DefaultModel != "auto" ? $"default model '{cfg.Gateway.DefaultModel}'"
        : "auto (two-driver ranking)";
    log.Info($"routing: {mode}{(cfg.Gateway.DryRun ? " — DRY RUN, no upstream calls" : "")}");
    foreach (var group in cfg.Models.Where(m => !m.Disabled).GroupBy(m => m.Provider))
    {
        var wire = cfg.Providers.TryGetValue(group.Key, out var p) ? p.Wire : "?";
        log.Info($"  {group.Key} ({wire}): {string.Join(", ", group.Select(m => m.Id))}");
    }
}

// One line per served request: who asked for what, which provider/model
// actually answered, why, and what it cost. Mirrors the ledger row, so the
// console and the ledger never disagree; the fields carry the same values
// for journald, syslog structured data and JSON.
static void LogServed(ILogger log, LedgerEntry e, string? requested, ProviderDef provider, ModelDef modelDef)
{
    var target = string.IsNullOrEmpty(modelDef.Upstream) || modelDef.Upstream == e.Model
        ? e.Model : $"{e.Model} [{modelDef.Upstream}]";
    var asked = string.IsNullOrEmpty(requested) ? "auto" : requested;
    var tokens = $"in={e.InputTokens}{(e.TokensEstimated ? "~" : "")} out={e.OutputTokens?.ToString() ?? "?"}";
    var cost = e.Billing == "subscription" ? "subscription"
        : e.CostActual is double c ? $"${c:0.00####}" : $"~${e.CostEst:0.00####}";
    var tags = new List<string> { e.Reason };
    if (e.Classifier) tags.Add("classifier");
    if (e.Failovers.Count > 0) tags.Add("after " + string.Join(",", e.Failovers));
    log.Info(
        $"[{e.RequestId}] {asked} -> {e.Provider}/{target} ({provider.Wire}) " +
        $"| {string.Join(", ", tags)} | {tokens} {cost} | {e.LatencyMs / 1000.0:0.0}s",
        ("request_id", e.RequestId), ("requested", asked), ("provider", e.Provider), ("model", e.Model),
        ("upstream_model", target == e.Model ? null : modelDef.Upstream), ("wire", provider.Wire),
        ("reason", e.Reason), ("classifier", e.Classifier ? true : null),
        ("failovers", e.Failovers.Count > 0 ? string.Join(",", e.Failovers) : null),
        ("input_tokens", e.InputTokens), ("output_tokens", e.OutputTokens),
        ("tokens_estimated", e.TokensEstimated ? true : null), ("billing", e.Billing),
        ("cost_usd", e.Billing == "subscription" ? null : e.CostActual ?? e.CostEst),
        ("cost_estimated", e.Billing != "subscription" && e.CostActual is null ? true : null),
        ("latency_ms", e.LatencyMs));
}

// One incident row, with the fields every call site has. The detail is the
// single choke point for what reaches incidents.jsonl: scrubbed of
// token-shaped substrings and length-capped here, so no call site can leak
// request content or key material past its guard.
static void Note(IncidentLog log, string kind, string? provider, string? model, int? status,
    string? detail, bool classifier, int? attempt, List<string> failovers, string? requestId,
    int? cooldownSeconds = null, int? retryAfterSeconds = null) =>
    log.Append(new IncidentEntry
    {
        Ts = DateTime.UtcNow.ToString("o"),
        Kind = kind,
        Provider = provider,
        Model = model,
        Status = status,
        RetryAfterSeconds = retryAfterSeconds,
        CooldownSeconds = cooldownSeconds,
        Detail = string.IsNullOrEmpty(detail) ? null : Truncate(SecretScrub.Scrub(detail), 200),
        Classifier = classifier,
        Attempt = attempt,
        Failovers = failovers,
        RequestId = requestId
    });

// First port of the (possibly ';'-separated) bind string, for error hints.
static string BindPort(string bind) =>
    Uri.TryCreate(bind.Split(';')[0], UriKind.Absolute, out var u) ? u.Port.ToString() : bind;

// Version from <Version> in Confluente.csproj (single source of truth); the
// SDK copies it into the assembly informational version at build.
static string AppVersion() =>
    Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        is string v ? v.Split('+')[0] : "dev";

// `dotnet run` launches the app with CWD = project dir, which would break
// relative config paths. Resolve against the shell's PWD (set by bash) so
// paths mean what the user typed; fall back to the process CWD.
static string ResolveDir(string dir)
{
    if (Path.IsPathRooted(dir)) return dir;
    var pwd = Environment.GetEnvironmentVariable("PWD");
    return Path.GetFullPath(dir, string.IsNullOrEmpty(pwd) ? Directory.GetCurrentDirectory() : pwd);
}

static async Task CliPrices(string dir)
{
    var cfg = ConfigLoader.Load(dir);
    var store = PriceStore.Load(dir, cfg.Models, cfg.Gateway.PriceTtlDays);
    var updated = new HashSet<string>();
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var now = DateTime.UtcNow;

        // provider pricing pages are the authoritative source; openrouter is the fallback
        var fetchers = new (string Provider, string Page, Func<HttpClient, CancellationToken, Task<Dictionary<string, PriceDef>>> Fetch)[]
        {
            ("deepseek", "api-docs.deepseek.com/quick_start/pricing", PriceUpdater.FetchDeepSeekAsync),
            ("zai", "docs.z.ai/guides/overview/pricing", PriceUpdater.FetchZaiAsync),
            ("kimi", "platform.kimi.ai/docs/pricing", PriceUpdater.FetchKimiAsync),
            ("qwen", "www.qwencloud.com/models/<id>", PriceUpdater.FetchQwenAsync)
        };
        foreach (var (prov, page, fetch) in fetchers)
        {
            try
            {
                var fetched = await fetch(http, CancellationToken.None);
                foreach (var (id, p) in fetched)
                {
                    store.Set(id, p, $"{prov}-pricing-page", now);
                    updated.Add(id);
                    var line = p.OffPeakIn is double oi
                        ? $"{id}: {oi} / {p.OffPeakOut} off-peak, {p.CostIn} / {p.CostOut} peak $/MTok"
                        : $"{id}: {p.CostIn} / {p.CostOut} $/MTok";
                    if (p.PromoUntil != null) line += $" (promo until {p.PromoUntil})";
                    Console.WriteLine($"  {line} ({prov})");
                }
                var missed = cfg.Models.Where(m => m.Provider == prov && !fetched.ContainsKey(m.Id)).Select(m => m.Id);
                foreach (var id in missed)
                    Console.WriteLine($"  {id}: not found on {page} (kept previous)");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
            {
                Console.WriteLine($"  [{prov}] fetch/parse failed: {ex.Message} (kept previous)");
            }
        }

        var needOr = cfg.Models.Where(m => !string.IsNullOrEmpty(m.OrSlug) && !updated.Contains(m.Id)).ToList();
        if (needOr.Count > 0)
        {
            try
            {
                var or = await PriceUpdater.FetchOpenRouterAsync(http, CancellationToken.None);
                foreach (var m in needOr)
                {
                    if (or.TryGetValue(m.OrSlug!, out var p))
                    {
                        store.Set(m.Id, new PriceDef { CostIn = p.CostIn, CostOut = p.CostOut }, "openrouter", now);
                        updated.Add(m.Id);
                        Console.WriteLine($"  {m.Id}: {p.CostIn} / {p.CostOut} $/MTok (openrouter)");
                    }
                    else Console.WriteLine($"  {m.Id}: not on OpenRouter as '{m.OrSlug}' (kept previous)");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Console.WriteLine($"  openrouter cross-check failed: {ex.Message}");
            }
        }

        // drop entries for models no longer in the registry
        var known = cfg.Models.Select(m => m.Id).ToHashSet();
        foreach (var stale in store.Entries.Keys.Where(id => !known.Contains(id)).ToList())
            store.Entries.Remove(stale);

        store.Save();
        Console.WriteLine($"updated {updated.Count} price(s) → {Path.Combine(dir, "prices.json")}");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        Console.Error.WriteLine($"price update failed: {ex.Message}");
        Environment.ExitCode = 1;
    }
}

static void CliForce(string dir, string model)
{
    var pin = Path.Combine(dir, ".force");
    if (string.IsNullOrEmpty(model) || model == "auto")
    {
        if (File.Exists(pin)) File.Delete(pin);
        Console.WriteLine("pin cleared — routing restored to two-driver 'auto'");
        return;
    }
    File.WriteAllText(pin, model);
    Console.WriteLine($"pinned to '{model}' (clear with: force auto)");
}

// Extracts the credential the client sent (Bearer … or x-api-key), if any.
// The value is never logged — same invariant as provider keys.
static string ReadAuth(HttpContext ctx)
{
    var auth = ctx.Request.Headers.Authorization.ToString();
    var key = ctx.Request.Headers["x-api-key"].ToString();
    return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : key;
}

// The gateway token when the client's Authorization header is already carrying
// an OAuth bearer bound for the passthrough provider. Claude Code sends it via
// ANTHROPIC_CUSTOM_HEADERS. Never logged — same invariant as the bearer.
static string ReadTokenHeader(HttpContext ctx) =>
    ctx.Request.Headers[Auth.TokenHeader].ToString();

// Null when the request is authorized; otherwise the auth-failure reason the
// caller writes into a 401 envelope. Every authenticated route shares this, so
// the endpoints cannot drift in what they accept.
static string? RequireAuth(HttpContext ctx, AppConfig cfg)
{
    if (Auth.Check(cfg.Gateway.AuthMode, cfg.Gateway.Token, ReadAuth(ctx), ReadTokenHeader(ctx)))
        return null;
    return cfg.Gateway.AuthMode switch
    {
        "static" => "invalid gateway token",
        "subscription" => $"subscription mode needs an OAuth bearer plus the gateway token in {Auth.TokenHeader}",
        _ => $"invalid gateway token (bearer, or {Auth.TokenHeader} alongside an OAuth bearer)"
    };
}

// Whether a provider's api_base resolves to loopback (127.0.0.0/8, ::1, or
// literal "localhost") — used only for the auth: none startup warning above.
// A DNS name other than "localhost" is treated as non-loopback without
// resolving it: resolution at startup can't promise the same answer the HTTP
// client gets per-request, so a hostname is exactly the case worth warning on.
static bool IsLoopbackApiBase(string apiBase)
{
    if (!Uri.TryCreate(apiBase, UriKind.Absolute, out var u)) return false;
    if (string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
    return IPAddress.TryParse(u.Host, out var ip) && IPAddress.IsLoopback(ip);
}

// Emits one startup warning when a configured secret file is readable or
// writable by group or other. A missing file is the loader's concern, not
// here; an absent path simply skips the check.
static void WarnLooseKeyFile(ILogger log, string keyFile, string configDir)
{
    if (string.IsNullOrEmpty(keyFile) || !OperatingSystem.IsLinux()) return;
    var path = Keys.ResolvePath(keyFile, configDir);
    if (!File.Exists(path)) return;
    const UnixFileMode groupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
    if ((File.GetUnixFileMode(path) & groupOrOther) != 0)
        log.Warn($"secret file '{keyFile}' is group/other accessible — run: chmod 600 {path}");
}

// Writes an error to the client: a JSON envelope before the response has
// started, an SSE error event once it is streaming. The SSE write uses
// CancellationToken.None — the stream is already open, and the client may be
// the thing that cancelled.
static async Task WriteError(HttpContext ctx, CancellationToken ct, int statusCode, string errorType, string message)
{
    if (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = statusCode;
        await ctx.Response.WriteAsJsonAsync(ErrorEnvelope(errorType, message), ct);
    }
    else
    {
        var sse = new SseWriter(ctx.Response.Body);
        await sse.EventAsync("error", JsonSerializer.Serialize(ErrorEnvelope(errorType, message), Json.Snake), CancellationToken.None);
        await sse.DisposeAsync();
    }
}

// Dry-run: no upstream call — answer with the routing decision and write a
// ledger entry, so the operator can see where a request would go and what it
// would cost without spending anything. A classifier dry-run still emits one
// parseable verdict tag, matching the stop_sequences selector.
static async Task WriteDryRun(HttpContext ctx, CancellationToken ct, AnthropicRequest req, RouteResult routed,
    string modelId, ModelDef modelDef, List<string> failovers, DateTime started, Ledger ledger,
    QuotaTracker quotaTracker, string requestId, ILogger requestLog)
{
    var text = routed.Classifier
        ? (req.StopSequences?.Contains("</severity>") == true
            ? $"dry-run classifier: allow ({modelId}) — <severity>10</severity>"
            : $"dry-run classifier: allow ({modelId}) — <block>no</block>")
        : $"dry-run: routed to {modelId} ({modelDef.Provider}) — reason {routed.Reason}, " +
          $"est ${routed.Cost:F6} ({routed.EstPromptTokens} prompt tokens)";
    var dryOutputTokens = 1;
    if (req.Stream == true)
    {
        ctx.Response.StatusCode = (int)HttpStatusCode.OK;
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        var sse = new SseWriter(ctx.Response.Body);
        var relay = new StreamRelay(modelId, (name, json, c) => sse.EventAsync(name, json, c));
        await relay.StartAsync(routed.EstPromptTokens, ct);
        await relay.ChunkAsync(new StreamChunk(text, new(), "stop", null, null), ct);
        await relay.FinishAsync("stop", dryOutputTokens, ct);
        await sse.DisposeAsync();
    }
    else
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(
            Translator.ComposeCompletionJson(new ChatMessageOut(text, null, "stop", routed.EstPromptTokens, dryOutputTokens), modelId, routed.EstPromptTokens), ct);
    }
    var dryRow = new LedgerEntry
    {
        Ts = DateTime.UtcNow.ToString("o"),
        Model = modelId,
        Provider = modelDef.Provider,
        Reason = "dry-run:" + routed.Reason,
        Classifier = routed.Classifier,
        Billing = routed.Billing,
        // No upstream was called: no key was resolved, and the token counts
        // are the local estimate plus a synthetic output count, so there is no
        // actual cost to report.
        Auth = null,
        AuthFp = null,
        InputTokens = routed.EstPromptTokens,
        OutputTokens = dryOutputTokens,
        TokensEstimated = true,
        CostEst = routed.Cost,
        CostActual = null,
        PriceTier = routed.PriceTier,
        Failovers = failovers,
        RequestId = requestId,
        LatencyMs = (int)(DateTime.UtcNow - started).TotalMilliseconds
    };
    ledger.Append(dryRow);
    LogServed(requestLog, dryRow, req.Model, routed.Provider, modelDef);
    // Count it like the real path does: the ledger line says
    // billing: subscription, and the startup replay believes it, so skipping
    // this would leave the live counter disagreeing with the file it is
    // rebuilt from.
    if (routed.Billing == "subscription") quotaTracker.Record(modelId, DateTime.UtcNow);
}

// Upstream key selection: passthrough providers forward the client's OAuth
// bearer (subscription billing); when the client sent none (static-token
// session, auth: key mode), the provider's own key is the fallback. The
// third element flags whether the key really IS the client's OAuth bearer
// (only then does the ledger record a fingerprint of it).
static (string Key, string Source, bool OauthPassthrough) ResolveUpstreamKey(
    ProviderDef provider, ModelDef modelDef, string configDir, string clientBearer)
{
    // Unauthenticated local endpoint: no key to resolve. The caller's
    // empty-key 529 guard special-cases auth: none so an empty key here
    // means "nothing to send", not "resolution failed".
    if (provider.Auth == "none") return ("", "auth: none", false);
    if (provider.Auth == "passthrough")
    {
        if (Auth.IsOAuthBearer(clientBearer)) return (clientBearer, "passthrough bearer", true);
        var (key, source) = Keys.Get(provider, modelDef, configDir);
        return key.Length > 0
            ? (key, "passthrough fallback: " + source, false)
            : ("", "no passthrough bearer and " + source, false);
    }
    var (k, s) = Keys.Get(provider, modelDef, configDir);
    return (k, s, false);
}

// Executes one routed attempt: classifier path (buffered verdict) or plain
// relay, anthropic-native or OpenAI-compat wire. Throws UpstreamException —
// the caller's catch clauses quarantine on 429 and map errors to the client.
static async Task RunAttempt(HttpContext ctx, CancellationToken ct, AnthropicRequest req, RouteResult routed,
    ProviderDef provider, ModelDef modelDef, string modelId, string apiKey, string keySource,
    bool oauthPassthrough, HttpClient http, NativeRequestHeaders nativeHeaders, Ledger ledger,
    QuotaTracker quotaTracker, List<string> failovers, DateTime started, string requestId, bool isClassifier,
    SessionTracker sessions, string? sessionKey, ILogger requestLog)
{
    var auth = provider.Auth == "none" ? "none"
        : oauthPassthrough ? "passthrough"
        : keySource.Contains("key_file") ? "key_file" : "key_env";
    var authFp = oauthPassthrough ? Ledger.Fingerprint(apiKey) : null;
    NativeQuota? upQuota = null;
    // Upstream model name, when it differs from the registry id (a local
    // Ollama pull keeps its own tag; the registry id is what the gateway
    // advertises and reports back).
    var wireModelId = string.IsNullOrEmpty(modelDef.Upstream) ? null : modelDef.Upstream;

    var inputTokens = routed.EstPromptTokens;
    // Null until an upstream reports one: a provider that sends no usage must
    // not be recorded as having generated zero tokens, which the ledger cannot
    // distinguish from a real zero.
    int? upstreamOutputTokens = null;
    // Set when the upstream reports its own prompt count, so the ledger can
    // say whether input_tokens is measured or the chars/4 heuristic.
    var inputMeasured = false;
    var finishReason = "";
    // Prefix-cache counters, null until the upstream reports them. Note the
    // providers disagree on whether input_tokens includes the cached part:
    // Anthropic's excludes it, the OpenAI-compatible wires' prompt_tokens
    // includes it. The ledger records each as reported.
    int? cacheRead = null, cacheWrite = null;

    // Both exit paths (classifier and relay) write the same row, so it is
    // built in one place: cost_actual prices the tokens that actually moved,
    // at the tier the routing decision used, and stays null when the upstream
    // reported no usage at all — rather than claiming a free request.
    //
    // Cached tokens bill at the cache-hit rate. The two wires report the
    // prompt differently: the anthropic wire's input_tokens EXCLUDES the cache
    // (full prompt = input + read + write; confirmed live on GLM, Qwen and
    // Kimi), the OpenAI-compatible wires' prompt_tokens INCLUDES it. Cache
    // writes bill at the plain input rate.
    double ActualCost(int got)
    {
        var read = cacheRead ?? 0;
        var uncached = provider.Wire == "anthropic"
            ? inputTokens + (cacheWrite ?? 0)
            : Math.Max(0, inputTokens - read);
        return Pricing.Cost(routed.RateCostIn, routed.RateCostOut, routed.RateCacheHitIn, uncached, read, got);
    }

    // The whole prompt this model just processed, cached part included — what
    // its provider cache holds for the session now. Same wire split as above.
    int PromptTokens() => provider.Wire == "anthropic"
        ? inputTokens + (cacheRead ?? 0) + (cacheWrite ?? 0)
        : inputTokens;

    LedgerEntry Row(bool classifier) => new()
    {
        Ts = DateTime.UtcNow.ToString("o"),
        Model = modelId,
        Provider = modelDef.Provider,
        Reason = routed.Reason,
        Classifier = classifier,
        Billing = routed.Billing,
        Auth = auth,
        AuthFp = authFp,
        InputTokens = inputTokens,
        OutputTokens = upstreamOutputTokens,
        TokensEstimated = !inputMeasured,
        CostEst = routed.Cost,
        CostActual = routed.Billing == "subscription" ? 0.0
            : upstreamOutputTokens is int got
                ? ActualCost(got)
                : null,
        PriceTier = routed.PriceTier,
        Failovers = failovers,
        Unified5hUtilization = upQuota?.Unified5h,
        Unified7dUtilization = upQuota?.Unified7d,
        UnifiedOverageStatus = upQuota?.OverageStatus,
        RequestId = requestId,
        CacheReadTokens = cacheRead,
        CacheWriteTokens = cacheWrite,
        Session = sessionKey,
        WarmTokens = routed.WarmTokens,
        SwitchedFrom = sessions.Record(sessionKey, modelId, PromptTokens()),
        LatencyMs = (int)(DateTime.UtcNow - started).TotalMilliseconds
    };
    if (isClassifier)
    {
        // Classifier request (query_source: auto_mode) — unified path for
        // both wires and both response modes. The response must honor the
        // request's stream flag (the client's classifier calls are
        // NON-streaming — see Wire/Anthropic.cs), and the verdict must be
        // exactly one clean tag: backend text is buffered and re-emitted
        // via CleanVerdict, which fails closed with a deny.
        // PrepareClassifierRequest returns a copy when it must rewrite
        // thinking/max_tokens, so the caller's request stays intact for a
        // failover re-route.
        req = ClassifierGuard.PrepareClassifierRequest(req, modelDef, provider.Wire);
        var acc = new StringBuilder();
        if (provider.Wire == "anthropic")
        {
            var native = new AnthropicNativeClient(http, provider.ApiBase, apiKey, nativeHeaders,
                provider.StripThinking, provider.RepairToolInput, provider.SanitizeSchema, provider.BackfillThinking,
                provider.StripToolChoice, provider.StripMetadata, provider.StripCacheControl,
                provider.SynthesizeSignatures, provider.InlineToolCalls,
                sendAuthHeader: provider.Auth != "none", replayHeaders: provider.AnthropicHeaders);
            if (req.Stream == true)
            {
                var (upIn, upOut, upStop, quota) = await native.StreamAsync(req, modelId, (n, d) =>
                {
                    if (n == "content_block_delta")
                    {
                        using var doc = JsonDocument.Parse(d);
                        var delta = doc.RootElement.GetProperty("delta");
                        if (delta.TryGetProperty("text", out var t))
                            acc.Append(t.GetString());
                    }
                    return Task.CompletedTask;
                }, ct, wireModelId);
                if (upIn is int i) { inputTokens = i; inputMeasured = true; }
                upstreamOutputTokens = upOut;
                finishReason = upStop ?? "";
                upQuota = quota;
            (cacheRead, cacheWrite) = (native.Cache.Read, native.Cache.Write);
                (cacheRead, cacheWrite) = (native.Cache.Read, native.Cache.Write);
            }
            else
            {
                var (json, stop, upIn, upOut, quota) = await native.CompleteAsync(req, modelId, ct, wireModelId);
                if (upIn is int i) { inputTokens = i; inputMeasured = true; }
                upstreamOutputTokens = upOut;
                finishReason = stop ?? "";
                upQuota = quota;
            (cacheRead, cacheWrite) = (native.Cache.Read, native.Cache.Write);
                (cacheRead, cacheWrite) = (native.Cache.Read, native.Cache.Write);
                acc.Append(Translator.ExtractCompletionText(json));
            }
        }
        else
        {
            var chat = Translator.ToChat(req, modelId);
            var client = new OpenAiCompatClient(http, provider.ApiBase, apiKey);
            if (req.Stream == true)
            {
                await client.StreamChatAsync(chat, chunk =>
                {
                    if (chunk.PromptTokens is int p2) { inputTokens = p2; inputMeasured = true; }
                if (chunk.CachedTokens is int ch) cacheRead = ch;
                    if (chunk.CompletionTokens is int c2) upstreamOutputTokens = c2;
                    if (chunk.FinishReason is string fr) finishReason = fr;
                    if (chunk.TextDelta is { Length: > 0 } t) acc.Append(t);
                    return Task.CompletedTask;
                }, ct);
            }
            else
            {
                var completion = await client.CompleteAsync(chat, ct);
                if (completion.PromptTokens is int p2) { inputTokens = p2; inputMeasured = true; }
                if (completion.CachedTokens is int ch) cacheRead = ch;
                upstreamOutputTokens = completion.CompletionTokens;
                finishReason = completion.FinishReason ?? "";
                if (completion.Content is { Length: > 0 } c) acc.Append(c);
            }
        }

        var verdict = ClassifierGuard.CleanVerdict(acc.ToString(), req);
        // The gateway re-emits its own single-tag verdict, so the client is
        // told at least one token regardless of what the backend counted.
        var replyOutputTokens = Math.Max(1, upstreamOutputTokens ?? 0);
        if (req.Stream == true)
        {
            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            var sse = new SseWriter(ctx.Response.Body);
            var relay = new StreamRelay(modelId, (name, json, c) => sse.EventAsync(name, json, c));
            await relay.StartAsync(inputTokens, ct);
            await relay.ChunkAsync(new StreamChunk(verdict, new(), "stop", null, null), ct);
            // end_turn, never the backend's stop reason — max_tokens etc.
            // would make the client reject the verdict.
            await relay.FinishAsync("", replyOutputTokens, ct);
            await sse.DisposeAsync();
        }
        else
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(Translator.ComposeCompletionJson(
                new ChatMessageOut(verdict, null, "end_turn", inputTokens, replyOutputTokens),
                modelId, inputTokens), ct);
        }

        var classifierRow = Row(classifier: true);
        ledger.Append(classifierRow);
        LogServed(requestLog, classifierRow, req.Model, provider, modelDef);
        if (routed.Billing == "subscription") quotaTracker.Record(modelId, DateTime.UtcNow);
        if (routed.Billing == "subscription" && upQuota != null) quotaTracker.Observe(upQuota, DateTime.UtcNow);
        return;
    }

    if (provider.Wire == "anthropic")
    {
        // Anthropic-native passthrough: the request is already Anthropic
        // Messages format — re-serialize, relay upstream SSE verbatim
        // (model id rewritten), harvest real usage for the ledger.
        var native = new AnthropicNativeClient(http, provider.ApiBase, apiKey, nativeHeaders,
            provider.StripThinking, provider.RepairToolInput, provider.SanitizeSchema, provider.BackfillThinking,
            provider.StripToolChoice, provider.StripMetadata, provider.StripCacheControl,
            provider.SynthesizeSignatures, provider.InlineToolCalls,
            sendAuthHeader: provider.Auth != "none", replayHeaders: provider.AnthropicHeaders);
        if (req.Stream == true)
        {
            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            var sse = new SseWriter(ctx.Response.Body);
            var (upIn, upOut, upStop, quota) = await native.StreamAsync(req, modelId, (n, d) => sse.EventAsync(n, d, ct), ct, wireModelId);
            if (upIn is int i) { inputTokens = i; inputMeasured = true; }
            upstreamOutputTokens = upOut;
            finishReason = upStop ?? "";
            upQuota = quota;
            (cacheRead, cacheWrite) = (native.Cache.Read, native.Cache.Write);
            await sse.DisposeAsync();
        }
        else
        {
            var (json, stop, upIn, upOut, quota) = await native.CompleteAsync(req, modelId, ct, wireModelId);
            if (upIn is int i) { inputTokens = i; inputMeasured = true; }
            upstreamOutputTokens = upOut;
            finishReason = stop ?? "";
            upQuota = quota;
            (cacheRead, cacheWrite) = (native.Cache.Read, native.Cache.Write);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(json, ct);
        }
    }
    else
    {
        var chat = Translator.ToChat(req, modelId);
        var client = new OpenAiCompatClient(http, provider.ApiBase, apiKey);
        if (req.Stream == true)
        {
            // Lazy start: nothing is written to the client until the upstream
            // accepted the request. StreamChatAsync throws on a non-success
            // status before the first chunk, so a failing provider never sees
            // a half-open stream — the handler can still fail over cleanly.
            var sse = new SseWriter(ctx.Response.Body);
            var relay = new StreamRelay(modelId, (name, json, c) => sse.EventAsync(name, json, c));
            var streamStarted = false;
            var wireInputTokens = inputTokens;   // what message_start already committed to the client
            await client.StreamChatAsync(chat, async chunk =>
            {
                if (!streamStarted)
                {
                    ctx.Response.StatusCode = (int)HttpStatusCode.OK;
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.Headers.CacheControl = "no-cache";
                    await relay.StartAsync(wireInputTokens, ct);
                    streamStarted = true;
                }
                // The provider's usage chunk (stream_options.include_usage)
                // typically arrives last, well after message_start already
                // told the client the estimate — too late to change what is
                // on the wire, but not too late for the ledger, which is
                // written once after the stream ends.
                if (chunk.PromptTokens is int p2) { inputTokens = p2; inputMeasured = true; }
                if (chunk.CachedTokens is int ch) cacheRead = ch;
                if (chunk.CompletionTokens is int c2) upstreamOutputTokens = c2;
                if (chunk.FinishReason is string fr) finishReason = fr;
                await relay.ChunkAsync(chunk, ct);
            }, ct);
            // an empty stream still needs the opening event for the sequence
            // to be valid — start it here before finishing
            if (!streamStarted)
            {
                ctx.Response.StatusCode = (int)HttpStatusCode.OK;
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.Headers.CacheControl = "no-cache";
                await relay.StartAsync(wireInputTokens, ct);
            }
            await relay.FinishAsync(finishReason, upstreamOutputTokens ?? 0, ct);
            await sse.DisposeAsync();
        }
        else
        {
            var completion = await client.CompleteAsync(chat, ct);
            // Non-streaming: nothing has gone to the client yet, so the real
            // prompt count (when the provider reports one) replaces the
            // estimate in both the response usage block and the ledger.
            if (completion.PromptTokens is int p2) { inputTokens = p2; inputMeasured = true; }
                if (completion.CachedTokens is int ch) cacheRead = ch;
            upstreamOutputTokens = completion.CompletionTokens;
            finishReason = completion.FinishReason ?? "";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(Translator.ComposeCompletionJson(completion, modelId, inputTokens), ct);
        }
    }
    var row = Row(routed.Classifier);
    ledger.Append(row);
    LogServed(requestLog, row, req.Model, provider, modelDef);
    if (routed.Billing == "subscription") quotaTracker.Record(modelId, DateTime.UtcNow);
    if (routed.Billing == "subscription" && upQuota != null) quotaTracker.Observe(upQuota, DateTime.UtcNow);
}

static object ErrorEnvelope(string type, string message) => new { type = "error", error = new { type, message } };

static (int Status, string Type) MapUpstream(HttpStatusCode status) => status switch
{
    // 402 out of credits: the client treats 429 as retryable, and by the
    // retry the gateway will have routed to a funded provider.
    HttpStatusCode.PaymentRequired or HttpStatusCode.TooManyRequests => (429, "rate_limit_error"),
    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => (529, "overloaded_error"),
    // 400 is a request-shape rejection: replaying it cannot succeed, and as a
    // 529 the client retried it ten times. As a 400 the client's own recovery
    // runs instead (dropping thinking, disabling a rejected capability), and
    // that recovery matches on the upstream's wording — see
    // UpstreamClientMessage.
    HttpStatusCode.BadRequest => (400, "invalid_request_error"),
    _ => (529, "overloaded_error")
};

static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

// The upstream error body is never relayed to the client verbatim: it is not
// under the gateway's control and can echo request fragments or key material.
// The client gets a provider-tagged message; the body is logged locally,
// scrubbed of token-shaped substrings and length-capped, so an operator can
// still diagnose the failure without a key reaching a log.
//
// A 400 is the exception, in part: Claude Code recovers from rejections of
// the thinking field, thinking signatures and mid-conversation system
// messages by matching the upstream's wording, so a fixed message breaks that
// recovery. The upstream's error.message (never the raw body) is appended,
// passed through the same scrubbing.
static string UpstreamClientMessage(ILogger log, HttpStatusCode status, string provider, string body)
{
    log.Error($"upstream {provider} {(int)status}: {Scrub(body)}", ("provider", provider), ("status", (int)status));
    var msg = $"upstream {provider} returned {(int)status}";
    if (status == HttpStatusCode.BadRequest && UpstreamErrorMessage(body) is { Length: > 0 } detail)
        msg += ": " + Truncate(SecretScrub.Scrub(detail), 300);
    return msg;
}

// error.message from an Anthropic- or OpenAI-shaped error body, or null.
static string? UpstreamErrorMessage(string body)
{
    try
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
               doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object &&
               e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString()
            : null;
    }
    catch (JsonException) { return null; }
}

// Replaces token-shaped substrings (sk-…, which covers Anthropic's OAuth
// bearer and API-key prefixes and the OpenAI-style keys the other providers
// use) so a provider error that echoes a credential never reaches a log.
static string Scrub(string s) => Truncate(SecretScrub.Scrub(s), 500);

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Confluente;

/// <summary>
/// Gateway-wide settings, deserialized from <c>config/gateway.yaml</c>.
/// </summary>
public sealed class GatewaySettings
{
    /// <summary>
    /// Listen address. Defaults to loopback — a non-loopback bind exposes the
    /// gateway (and every configured provider key) to the network.
    /// </summary>
    public string Bind { get; set; } = "http://127.0.0.1:8787";

    /// <summary>
    /// The placeholder shipped in <c>config/gateway.yaml</c>. Publicly known,
    /// so the gateway refuses to start while it is still in force.
    /// </summary>
    public const string DefaultToken = "local-only-token";

    /// <summary>
    /// Shared secret the client must present in every auth mode: as the
    /// <c>Authorization</c> bearer (<c>ANTHROPIC_AUTH_TOKEN</c>), or in
    /// <see cref="Auth.TokenHeader"/> when that header is carrying a
    /// passthrough OAuth bearer instead.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="TokenFile"/>: <c>gateway.yaml</c> is a tracked,
    /// packaged file (it installs as <c>/etc/confluente/gateway.yaml</c>), so a
    /// secret written here lands in version control and in the RPM. Same
    /// reasoning as provider keys, which never live in config either.
    /// </remarks>
    public string Token { get; set; } = DefaultToken;

    /// <summary>
    /// Path to a file holding the bare gateway token, conventionally
    /// <c>~/.secrets/confluente.key</c>. Takes precedence over
    /// <see cref="Token"/>. <c>~</c> expands to <c>$HOME</c>; a relative path
    /// resolves against the config directory.
    /// </summary>
    public string TokenFile { get; set; } = "";

    /// <summary>
    /// Global routing pin. <c>auto</c> (default) runs the two-driver router;
    /// any registry model id forces that model for every request.
    /// </summary>
    public string DefaultModel { get; set; } = "auto";

    /// <summary>
    /// Ledger directory. Relative values resolve against the config directory,
    /// not the process working directory.
    /// </summary>
    public string LedgerDir { get; set; } = "ledger";

    /// <summary>
    /// How many days of rotated ledger files to keep. The current
    /// <c>requests.jsonl</c> rolls over to <c>requests-YYYY-MM-DD.jsonl</c> at
    /// midnight UTC; files older than this many days are deleted. <c>0</c>
    /// disables pruning.
    /// </summary>
    public int LedgerRetentionDays { get; set; } = 30;

    /// <summary>
    /// Write one row per operational issue (upstream errors, failovers,
    /// quarantines, rejected requests) to <c>incidents.jsonl</c> in
    /// <see cref="LedgerDir"/>, rotated and pruned like the request ledger.
    /// Set false to keep only the request ledger on disk.
    /// </summary>
    public bool Incidents { get; set; } = true;

    /// <summary>
    /// Default window, in days, that <c>GET /stats</c> replays from the ledger
    /// and incident files when the request carries no <c>?days=</c>. Clamped
    /// at read time to <see cref="LedgerRetentionDays"/>, past which the files
    /// have been pruned.
    /// </summary>
    public int StatsWindowDays { get; set; } = 1;

    /// <summary>
    /// Where the gateway's operational log goes: console, the systemd
    /// journal, syslog (local or remote, optionally over TLS), JSON lines —
    /// any combination. Absent: journald under systemd, console otherwise.
    /// </summary>
    public Confluente.Logging.LoggingSettings Logging { get; set; } = new();

    /// <summary>
    /// When true, the gateway answers with the routing decision and writes a
    /// ledger entry without calling any backend. No provider key is needed.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Age in days after which a fetched price is considered stale and warned
    /// about at startup.
    /// </summary>
    public int PriceTtlDays { get; set; } = 7;

    /// <summary>
    /// Which client credentials are accepted. Every mode requires
    /// <see cref="Token"/>; they differ in which header carries it:
    /// <list type="bullet">
    /// <item><description><c>static</c> — the <c>Authorization</c> bearer must
    /// equal <see cref="Token"/>.</description></item>
    /// <item><description><c>subscription</c> — the bearer is an OAuth token
    /// (<c>sk-ant-oat01-…</c>) destined for a passthrough provider, and
    /// <see cref="Auth.TokenHeader"/> carries <see cref="Token"/>.</description></item>
    /// <item><description><c>both</c> — accept either arrangement (default).</description></item>
    /// </list>
    /// </summary>
    public string AuthMode { get; set; } = "both";

    /// <summary>
    /// Zero-cost ranking for subscription-billed models (S2). <c>auto</c>
    /// enables it when the <c>anthropic</c> provider uses
    /// <c>auth: passthrough</c>; <c>on</c>/<c>off</c> force the behavior.
    /// </summary>
    public string SubscriptionMode { get; set; } = "auto";

    /// <summary>
    /// Whether classifier requests (<c>query_source: auto_mode</c>) may be
    /// routed to subscription-billed models. Off by default — tiny frequent
    /// calls should not burn subscription quota.
    /// </summary>
    public bool ClassifierSubscription { get; set; }

    /// <summary>
    /// Soft quota filter: maximum subscription-billed requests per model per
    /// rolling 5-hour window. A depletion estimate only — the real quota is
    /// shared with claude.ai and invisible here. <c>0</c> disables filtering;
    /// the per-model 429 quarantine remains the real backstop.
    /// </summary>
    public int SubscriptionQuotaLimit { get; set; }

    /// <summary>
    /// Real-quota filter: the fraction (0-1) of the 5-hour or 7-day
    /// subscription window, as Anthropic reports it in the
    /// <c>anthropic-ratelimit-unified-*</c> headers, at which every
    /// subscription model leaves routing until that window resets. A
    /// <c>rejected</c> unified status trips it too. <c>0</c> disables it.
    /// </summary>
    public double SubscriptionUtilizationLimit { get; set; }

    /// <summary>
    /// Provider quarantine threshold: consecutive upstream errors tolerated
    /// per provider before the router skips every model it serves for a
    /// cooldown. <c>0</c> disables the quarantine (each failing request still
    /// fails over to another provider once).
    /// </summary>
    public int ProviderFailureLimit { get; set; } = 3;

    /// <summary>
    /// Provider quarantine cooldown in seconds, used when the upstream sent no
    /// <c>Retry-After</c>.
    /// </summary>
    public int ProviderQuarantineSeconds { get; set; } = 60;

    /// <summary>
    /// Maximum re-routes per request when a provider fails (credit exhaustion
    /// included): the request keeps falling over to the next-cheapest capable
    /// provider until none qualify. Total attempts = this + 1. <c>0</c>
    /// disables failover — the first upstream error surfaces to the client.
    /// </summary>
    public int MaxFailovers { get; set; } = 4;

    /// <summary>
    /// How long a provider is benched after its account proves out of credits
    /// or token quota (402, or a 429 whose body carries money wording).
    /// Credits do not refill in seconds, so this is deliberately much longer
    /// than <see cref="ProviderQuarantineSeconds"/>.
    /// </summary>
    public int CreditExhaustionSeconds { get; set; } = 1800;

    /// <summary>
    /// Maximum simultaneous <c>/v1/messages</c> requests. Requests beyond this
    /// are rejected with 429 rather than queued, so a runaway client (or an
    /// authenticated local process) cannot drive unbounded upstream spend.
    /// <c>0</c> disables the cap.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 8;

    /// <summary>
    /// Session affinity: when on, a model whose provider cache for this
    /// conversation is probably still warm is ranked at its cache-hit rate for
    /// the warm part of the prompt, so the router stops abandoning it for a
    /// marginally cheaper rival and paying a cold re-prefill. Off by default.
    /// See <c>plans/context-handoff.md</c>.
    /// </summary>
    public bool Affinity { get; set; }

    /// <summary>
    /// How long after serving a conversation a model is presumed to hold its
    /// prefix in cache. Provider cache lifetimes are undocumented or short
    /// (Anthropic: five minutes), so the default is five.
    /// </summary>
    public int AffinityTtlSeconds { get; set; } = 300;

    /// <summary>
    /// Smallest prompt (estimated tokens) for which affinity applies. Below
    /// it a cold re-prefill costs little in money or time, so the plain
    /// cheapest-wins ranking is kept.
    /// </summary>
    public int SwitchMinPrefixTokens { get; set; } = 20_000;
}

/// <summary>
/// One upstream provider, deserialized from <c>config/providers.yaml</c>.
/// </summary>
public sealed class ProviderDef
{
    /// <summary>Base URL; endpoint paths are appended by the clients.</summary>
    public string ApiBase { get; set; } = "";

    /// <summary>
    /// Wire protocol: <c>openai</c> (Chat Completions, translated) or
    /// <c>anthropic</c> (Messages, relayed near-verbatim).
    /// </summary>
    public string Wire { get; set; } = "openai";

    /// <summary>
    /// <c>key</c>, <c>passthrough</c> or <c>none</c>. <c>passthrough</c>
    /// forwards the client's OAuth bearer upstream (subscription billing);
    /// the provider's own key (<see cref="KeyEnv"/>/<see cref="KeyFile"/>)
    /// remains the fallback when the client sent no OAuth token. <c>none</c>
    /// is for an unauthenticated local endpoint (a local Ollama server
    /// validates no API key): no key is resolved and no
    /// <c>Authorization</c> header goes upstream. Auto-routing eligibility is
    /// a separate, explicit decision — see <see cref="ModelDef.AutoEligible"/>.
    /// </summary>
    public string Auth { get; set; } = "key";

    /// <summary>Environment variable holding the provider API key.</summary>
    public string KeyEnv { get; set; } = "";

    /// <summary>
    /// Optional path to a file holding the bare key, conventionally
    /// <c>~/.secrets/&lt;name&gt;.key</c>. Takes precedence over
    /// <see cref="KeyEnv"/>.
    /// </summary>
    public string KeyFile { get; set; } = "";

    /// <summary>
    /// Whether the anthropic-native leg strips <c>thinking</c> blocks from
    /// assistant history before relaying upstream (default <c>true</c>).
    /// </summary>
    /// <remarks>
    /// Providers that validate thinking-block signatures (Z.ai) reject
    /// client-synthesized ones, so the blocks must go. DeepSeek's thinking
    /// mode takes the opposite stance — assistant history must carry its
    /// thinking blocks back ("The `content[].thinking` in the thinking mode
    /// must be passed back to the API") — so such providers set
    /// <c>strip_thinking: false</c>.
    /// </remarks>
    public bool StripThinking { get; set; } = true;

    /// <summary>
    /// Whether the anthropic-native leg buffers and repairs tool arguments
    /// (default <c>false</c>). Providers like Z.ai serialize an
    /// <c>anyOf</c> container as a JSON string (<c>"[\"a\",\"b\"]"</c> for a
    /// string-or-array field); the repair decodes it back to the container.
    /// Off by default because it delays tool-argument deltas until the block
    /// completes — a regression for providers that never mis-encode.
    /// </summary>
    public bool RepairToolInput { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg rewrites tool <c>input_schema</c>
    /// patterns into the portable regex subset (default <c>false</c>).
    /// </summary>
    /// <remarks>
    /// For providers whose validator compiles every pattern and refuses the
    /// ECMA-flavored ones Claude Code ships — DeepSeek answers
    /// <c>Invalid schema for function 'Artifact': "^[^\0]*$" is not a
    /// "regex"</c> and 400s the request. Providers that accept the client's
    /// schemas (Anthropic, Z.ai, Kimi, Qwen — live-probed 2026-09-21) leave
    /// the flag off and relay them verbatim.
    /// </remarks>
    public bool SanitizeSchema { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg gives every assistant
    /// <c>tool_use</c> turn that lacks a thinking block an empty one
    /// (default <c>false</c>).
    /// </summary>
    /// <remarks>
    /// DeepSeek runs thinking mode by default, even with no <c>thinking</c>
    /// field, and then 400s any tool-use turn whose thinking was not passed
    /// back. Claude Code drops thinking from history in several cases: older
    /// turns, a signature rejection it recovers from, or turns answered by
    /// another provider after an <c>auto</c> re-route. Keeping the blocks
    /// (<see cref="StripThinking"/> off) can't bring back one the client
    /// never sent. An empty block satisfies the check and thinking stays on.
    /// Text-only turns are accepted without one, so they are left alone
    /// (live-probed 2026-09-22).
    /// </remarks>
    public bool BackfillThinking { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg replays the client's <c>x-app</c>,
    /// <c>anthropic-beta</c> and <c>anthropic-version</c> headers upstream
    /// (default <c>true</c>, the historical behavior).
    /// </summary>
    /// <remarks>
    /// These headers exist to make the request look like Claude Code talking
    /// to Anthropic (<see cref="Providers.BetaHeaders"/>); a provider with its
    /// own validator can reject values it does not recognize. Set
    /// <c>false</c> for a provider that 400s on an unexpected header rather
    /// than ignoring it.
    /// </remarks>
    public bool AnthropicHeaders { get; set; } = true;

    /// <summary>
    /// Whether the anthropic-native leg drops <c>tool_choice</c> from the
    /// outbound body (default <c>false</c>). The client's own request object
    /// is restored after serialization, same guarantee as every other
    /// per-provider mutation here.
    /// </summary>
    /// <remarks>
    /// Ollama's Anthropic-compatible endpoint does not support forcing or
    /// disabling individual tools via <c>tool_choice</c>; whether it merely
    /// ignores the field or 400s on it is unconfirmed without a live probe,
    /// so the flag exists to drop it cleanly rather than find out in
    /// production.
    /// </remarks>
    public bool StripToolChoice { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg drops <c>metadata</c> (e.g.
    /// <c>user_id</c>) from the outbound body (default <c>false</c>).
    /// </summary>
    public bool StripMetadata { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg strips <c>cache_control</c> members
    /// from the system prompt and every message's content blocks before
    /// relay (default <c>false</c>).
    /// </summary>
    /// <remarks>
    /// Claude Code marks cache breakpoints on essentially every session.
    /// Prompt caching is an Anthropic-account feature a third-party endpoint
    /// has no reason to implement; whether it ignores the field or rejects it
    /// is provider-specific.
    /// </remarks>
    public bool StripCacheControl { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg synthesizes an empty
    /// <c>signature</c>/<c>signature_delta</c> for any <c>thinking</c> block
    /// the upstream closes without one (default <c>false</c>).
    /// </summary>
    /// <remarks>
    /// Claude Code's client-side handling of a thinking block expects a
    /// signature close-out; a provider whose thinking support is partial may
    /// emit thinking text and never send one. An empty placeholder — the
    /// same value this gateway already sends for provider reasoning bridged
    /// from the OpenAI wire (<c>Translator.SealThinkingAsync</c>) — satisfies
    /// the shape without claiming a signature no upstream produced.
    /// </remarks>
    public bool SynthesizeSignatures { get; set; }

    /// <summary>
    /// Whether the anthropic-native leg converts an inline tool call — the
    /// call serialized as a <c>text</c> block instead of a <c>tool_use</c>
    /// block — into a real tool-use response (default <c>false</c>).
    /// </summary>
    /// <remarks>
    /// Small local models advertising <c>tools</c> (qwen2.5-coder on Ollama,
    /// caught live 2026-09-23) answer a tool-capable prompt with
    /// <c>{"name": "Bash run a shell command", "arguments": {…}}</c> as plain
    /// text. Claude Code parses that as a malformed tool call and surfaces
    /// <c>{"name": "None", "arguments": null}</c>. Conversion is conservative:
    /// it only fires when the request carried tools, the message is exactly
    /// one text block, and the emitted name resolves to one of those tools —
    /// so an ordinary JSON answer is never rewritten. Qwen3-Coder's tagged
    /// form with a missing wrapper tag is converted under the same rules, see
    /// <see cref="Confluente.Providers.NativeRelay.MatchFunctionTagCalls"/>.
    /// </remarks>
    public bool InlineToolCalls { get; set; }
}

/// <summary>
/// A peak billing window in UTC decimal hours. Wrap-aware: start 1 / end 4 is
/// 01:00–04:00, start 22 / end 2 is 22:00–02:00.
/// </summary>
public sealed class PeakWindowDef
{
    /// <summary>Window start, UTC decimal hours (e.g. 8.5 = 08:30).</summary>
    public double Start { get; set; }

    /// <summary>Window end, UTC decimal hours, exclusive.</summary>
    public double End { get; set; }

    /// <summary><c>weekdays</c> (Mon–Fri, default) or <c>all</c>.</summary>
    public string Days { get; set; } = "weekdays";
}

/// <summary>
/// Full price matrix for one model, in USD per million tokens.
/// </summary>
/// <remarks>
/// <see cref="CostIn"/>/<see cref="CostOut"/> are the driver rates
/// (cache-miss input, output). When <see cref="PeakWindowsUtc"/> is non-empty
/// they are the <em>peak</em> rates and the <c>OffPeak*</c> fields bill outside
/// those windows.
/// </remarks>
public sealed class PriceDef
{
    /// <summary>Cache-miss input rate ($/MTok); peak rate when windows exist.</summary>
    public double CostIn { get; set; }

    /// <summary>Output rate ($/MTok); peak rate when windows exist.</summary>
    public double CostOut { get; set; }

    /// <summary>Cache-hit input rate ($/MTok), when the provider publishes one.</summary>
    public double? CacheHitIn { get; set; }

    /// <summary>Off-peak cache-miss input rate ($/MTok).</summary>
    public double? OffPeakIn { get; set; }

    /// <summary>Off-peak output rate ($/MTok).</summary>
    public double? OffPeakOut { get; set; }

    /// <summary>Off-peak cache-hit input rate ($/MTok).</summary>
    public double? OffPeakCacheHitIn { get; set; }

    /// <summary>
    /// Peak windows in UTC. Empty means flat pricing at
    /// <see cref="CostIn"/>/<see cref="CostOut"/>.
    /// </summary>
    public List<PeakWindowDef> PeakWindowsUtc { get; set; } = new();

    /// <summary>
    /// ISO date on which a promotional rate expires. A passed date makes the
    /// entry stale regardless of when it was fetched.
    /// </summary>
    public string? PromoUntil { get; set; }
}

/// <summary>
/// One registered model, deserialized from <c>config/models.yaml</c>.
/// </summary>
public sealed class ModelDef
{
    /// <summary>
    /// Registry id — the id reported to clients, and the id sent upstream
    /// when <see cref="Upstream"/> is empty.
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>Key into <see cref="AppConfig.Providers"/>.</summary>
    public string Provider { get; set; } = "";

    /// <summary>
    /// The model name the upstream itself knows, when it differs from
    /// <see cref="Id"/> (empty means they're the same). A local Ollama pull
    /// is named e.g. <c>qwen3:8b</c>; the registry id the gateway advertises
    /// can stay a stable, gateway-chosen name like <c>ollama-qwen3</c>
    /// regardless of which local tag is behind it.
    /// </summary>
    public string Upstream { get; set; } = "";

    /// <summary>
    /// Context window in tokens. The router requires
    /// <c>Context &gt;= estimated prompt + max_tokens</c>.
    /// </summary>
    public int Context { get; set; } = 128000;

    /// <summary>
    /// OpenRouter slug, used only as a price cross-check when the provider's
    /// own pricing page cannot be parsed.
    /// </summary>
    public string OrSlug { get; set; } = "";

    /// <summary>Legacy flat input-price seed ($/MTok); prefer <see cref="Prices"/>.</summary>
    public double CostIn { get; set; }

    /// <summary>Legacy flat output-price seed ($/MTok); prefer <see cref="Prices"/>.</summary>
    public double CostOut { get; set; }

    /// <summary>
    /// Full price matrix seed. Seeds are placeholders until a real fetch
    /// overwrites them in <c>prices.json</c>.
    /// </summary>
    public PriceDef? Prices { get; set; }

    /// <summary>
    /// Capability tags this model satisfies (<c>tool-use:basic</c>,
    /// <c>tool-use:reliable</c>, <c>thinking</c>, <c>vision</c>). The router's
    /// first driver is a strict subset check against
    /// <see cref="Capabilities.Derive"/>.
    /// </summary>
    public List<string> Caps { get; set; } = new();

    /// <summary>Optional per-model key file; overrides the provider's.</summary>
    public string KeyFile { get; set; } = "";

    /// <summary>
    /// How the model handles the Anthropic <c>thinking</c> parameter, verified
    /// against the live endpoints:
    /// <list type="bullet">
    /// <item><description><c>flexible</c> (default) — accepts enabled or
    /// disabled and respects disabled.</description></item>
    /// <item><description><c>always_on</c> — the model engages thinking even
    /// when told disabled. Z.ai removed its 400 in Sep 2026: it now answers
    /// <c>thinking:disabled</c> with a 200 but still emits a thinking block.
    /// Classifier requests get an enabled fixed budget and a
    /// <c>max_tokens</c> raise so the verdict has room after
    /// thinking.</description></item>
    /// <item><description><c>requires_on</c> — still rejects
    /// <c>thinking:disabled</c> with a 400 (Kimi); same classifier
    /// treatment.</description></item>
    /// </list>
    /// </summary>
    public string Thinking { get; set; } = "flexible";

    /// <summary>
    /// Quality weight in the cost driver (spec §4.3): the ranking score is
    /// <c>cost / quality</c>. <c>1.0</c> (default) means no adjustment; higher
    /// values prefer the model by shrinking its effective cost. A preference
    /// knob, not price data — it lives in the registry, never the price store.
    /// </summary>
    public double Quality { get; set; } = 1.0;

    /// <summary>
    /// Eligible for zero-cost ranking in subscription mode (S2). Prices stay
    /// the pay-as-you-go rates for <c>auth: key</c> and for the ledger.
    /// </summary>
    public bool Subscription { get; set; }

    /// <summary>
    /// Registered but off: never advertised by <c>/v1/models</c> and never
    /// picked by the auto router. An explicit model pin (or the <c>force</c>
    /// CLI) still reaches it.
    /// </summary>
    public bool Disabled { get; set; }

    /// <summary>
    /// Whether the two-driver <c>auto</c> router may pick this model
    /// (default <c>true</c>, the historical behavior — every existing config
    /// is unaffected). Unlike <see cref="Disabled"/>, an ineligible model
    /// still appears in <c>/v1/models</c> and is still reachable by an
    /// explicit pin (request-body model, <c>force</c> CLI, global
    /// <c>default_model</c>) — this only removes it from the ranked
    /// candidate list.
    /// </summary>
    /// <remarks>
    /// A zero-priced model (a local one, seeded with <c>prices: {cost_in:
    /// 0, cost_out: 0}</c>) always wins the cost-ranked driver, so
    /// <c>auto</c> would route every request to it the moment it is
    /// registered — an operator adding a local model for pin-only use does
    /// not also mean "route my whole session there by default". Setting this
    /// <c>false</c> is how a model is registered, advertised and reachable
    /// by name without becoming <c>auto</c>'s default pick; the operator
    /// opts back in by setting it <c>true</c>.
    /// </remarks>
    public bool AutoEligible { get; set; } = true;
}

/// <summary>
/// Key resolution. Key material never lives in config files.
/// </summary>
/// <remarks>
/// <c>key_file</c> points at a text file holding the bare key. Resolution
/// order: model <c>key_file</c> → provider <c>key_file</c> → provider
/// <c>key_env</c>. <c>~</c> expands to <c>$HOME</c>; relative paths resolve
/// against the config directory. Files are read per request, so rotating a key
/// is just rewriting the file. A configured <c>key_file</c> that is missing or
/// empty fails loudly (529 naming the file) — never a silent fallback.
/// </remarks>
public static class Keys
{
    /// <summary>
    /// Resolves the upstream key for a routed request.
    /// </summary>
    /// <param name="p">The provider definition.</param>
    /// <param name="m">The routed model, or null to consult only the provider.</param>
    /// <param name="configDir">Config directory, for relative path resolution.</param>
    /// <returns>
    /// The key and a human-readable description of where it came from. An
    /// empty key means resolution failed; the source string then explains why
    /// and is safe to surface in an error — it names the file or variable,
    /// never the value.
    /// </returns>
    public static (string Key, string Source) Get(ProviderDef p, ModelDef? m, string configDir)
    {
        var file = !string.IsNullOrEmpty(m?.KeyFile) ? m.KeyFile : p.KeyFile;
        if (!string.IsNullOrEmpty(file))
        {
            var path = ResolvePath(file, configDir);
            string content;
            try { content = File.ReadAllText(path).Trim(); }
            catch (Exception) { return ("", $"key_file '{file}' unreadable"); }
            if (content.Length == 0) return ("", $"key_file '{file}' empty");
            return (content, $"key_file '{file}'");
        }
        var env = p.KeyEnv;
        if (string.IsNullOrEmpty(env)) return ("", "no key source configured");
        var v = Environment.GetEnvironmentVariable(env) ?? "";
        if (v.Length == 0) return ("", $"key_env '{env}' unset");
        return (v, $"key_env '{env}'");
    }

    /// <summary>
    /// Key status for observability surfaces (<c>/stats</c>, the dashboard).
    /// Never returns key material: only a state and the same source
    /// description <see cref="Get"/> produces, which names the file or
    /// variable, never the value.
    /// </summary>
    /// <param name="p">The provider definition.</param>
    /// <param name="m">The model whose key would resolve, or null for the provider alone.</param>
    /// <param name="configDir">Config directory, for relative path resolution.</param>
    /// <returns>
    /// State is one of <c>ok</c> (a key resolves), <c>missing</c> (a key is
    /// required and does not resolve), <c>not_needed</c> (<c>auth: none</c>),
    /// <c>passthrough</c> (client OAuth, no fallback key present) or
    /// <c>passthrough_fallback</c> (client OAuth with a resolvable fallback).
    /// </returns>
    public static (string State, string Source) Status(ProviderDef p, ModelDef? m, string configDir)
    {
        if (p.Auth == "none") return ("not_needed", "auth: none");
        var (key, source) = Get(p, m, configDir);
        if (p.Auth == "passthrough")
            return (key.Length > 0 ? "passthrough_fallback" : "passthrough", source);
        return (key.Length > 0 ? "ok" : "missing", source);
    }

    /// <summary>
    /// Expands a leading <c>~</c> to the user's home directory and resolves a
    /// relative path against <paramref name="configDir"/>.
    /// </summary>
    public static string ResolvePath(string path, string configDir)
    {
        var sep = Path.DirectorySeparatorChar;
        if (path == "~" || path.StartsWith("~" + sep, StringComparison.Ordinal))
            path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path[1..].TrimStart(sep));
        if (!Path.IsPathRooted(path)) path = Path.Combine(configDir, path);
        return Path.GetFullPath(path);
    }
}

/// <summary>
/// The complete gateway configuration: the merge of <c>gateway.yaml</c>,
/// <c>providers.yaml</c> and <c>models.yaml</c>.
/// </summary>
public sealed class AppConfig
{
    /// <summary>Gateway-wide settings.</summary>
    public GatewaySettings Gateway { get; set; } = new();

    /// <summary>Providers by name; <see cref="ModelDef.Provider"/> is the key.</summary>
    public Dictionary<string, ProviderDef> Providers { get; set; } = new();

    /// <summary>The model registry, in file order.</summary>
    public List<ModelDef> Models { get; set; } = new();
}

/// <summary>
/// Loads the three YAML config files into an <see cref="AppConfig"/>.
/// </summary>
public static class ConfigLoader
{
    /// <summary>
    /// Reads <c>gateway.yaml</c>, <c>providers.yaml</c> and <c>models.yaml</c>
    /// from <paramref name="dir"/>.
    /// </summary>
    /// <param name="dir">Config directory (absolute).</param>
    /// <exception cref="FileNotFoundException">
    /// Any of the three files is missing. All three are required — failing
    /// fast beats silently running with an empty config, and a wrong directory
    /// is the usual cause.
    /// </exception>
    public static AppConfig Load(string dir)
    {
        var d = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();
        var cfg = new AppConfig();
        cfg.Gateway = Read<GatewaySettings>(d, Path.Combine(dir, "gateway.yaml"));
        cfg.Gateway.Logging = (cfg.Gateway.Logging ?? new()).Normalize();
        cfg.Providers = Read<Dictionary<string, ProviderDef>>(d, Path.Combine(dir, "providers.yaml"));
        cfg.Models = Read<List<ModelDef>>(d, Path.Combine(dir, "models.yaml"));
        // token_file wins over an inline token: the secret belongs outside a
        // tracked, packaged config file. An unreadable or empty file leaves
        // the token as-is, so the startup guard reports it rather than the
        // gateway running on a silently empty secret.
        if (!string.IsNullOrEmpty(cfg.Gateway.TokenFile))
        {
            var path = Keys.ResolvePath(cfg.Gateway.TokenFile, dir);
            string content;
            try { content = File.ReadAllText(path).Trim(); }
            catch (Exception) { throw new FileNotFoundException($"token_file not readable: {path}"); }
            if (content.Length == 0) throw new InvalidDataException($"token_file is empty: {path}");
            cfg.Gateway.Token = content;
        }
        return cfg;
    }

    private static T Read<T>(IDeserializer d, string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"config file not found: {path}");
        return d.Deserialize<T>(File.ReadAllText(path));
    }
}

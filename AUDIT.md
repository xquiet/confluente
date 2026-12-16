# Confluente — security & code audit

Audit date: 2026-09-15 · Commit: `fe1bb8c` · Version: 0.4.0 · Scope: `src/Confluente/**` (4392 LOC), `config/**`

Test baseline at time of audit: `dotnet test tests/Confluente.Tests` — **135 passed, 0 failed**. Every issue below is
therefore invisible to the current suite.

Risk levels are first-glance triage against the project's own threat model: a loopback-bound local gateway holding
API keys for several paid providers plus, optionally, a Claude subscription OAuth bearer. "The bind is loopback"
mitigates but does not eliminate — a local gateway is reachable by every process and every browser page on the machine.

---

## 1. Security issues

| # | Issue | File | Risk | Status |
|---|---|---|---|---|
| S1 | Subscription auth accepts any string with the right prefix | `Auth.cs:30,47` | **High** | **Fixed** |
| S2 | Gateway token compared non-constant-time | `Auth.cs:46` | Medium | **Fixed** (with S1) |
| S3 | No `Host`-header validation → DNS rebinding | `Program.cs:49-51` | Medium | **Fixed** |
| S6 | Default shipped token is a publicly known string | `config/gateway.yaml:2` | Low-Medium | **Fixed** (with S1) |
| S4 | Unauthenticated endpoints (`count_tokens`, `models`, `healthz`) | `Program.cs:64,66,85` | Medium | **Fixed** |
| S5 | Upstream error bodies relayed verbatim to the client | `Program.cs:283,293,299` | Medium | **Fixed** |
| S7 | Ledger and key files written/read with no permission check | `Ledger.cs:43`, `Config.cs:338` | Low-Medium | **Fixed** |
| S8 | Unsalted SHA-256 of the OAuth bearer persisted to disk | `Ledger.cs:53`, `Program.cs:511` | Low | **Fixed** |
| S9 | No request rate limiting or concurrency cap | `Program.cs:94` | Low | **Fixed** |

> **S1, S2, S3 and S6 were fixed on 2026-09-15.** The sections below are kept as
> the record of what was wrong and why; each carries a note describing what
> shipped. Line references point at the pre-fix code.

### S1 — Subscription auth is a shape check, not a verification · **High** · FIXED

```csharp
// Auth.cs
public static bool IsOAuthBearer(string sent) => sent.StartsWith("sk-ant-oat01-", StringComparison.Ordinal);

public static bool Check(string mode, string gatewayToken, string sent) => mode switch {
    "static"       => sent == gatewayToken,
    "subscription" => IsOAuthBearer(sent),
    _              => sent == gatewayToken || IsOAuthBearer(sent),   // default: "both"
};
```

`auth_mode: both` is the shipped default. Any caller that sends `Authorization: Bearer sk-ant-oat01-x` is
authenticated — the static token is completely bypassed. The authenticated caller then gets a free relay to every
configured provider key (DeepSeek, Z.ai, Kimi, Qwen), billed to the operator.

The class doc argues this is fine because "on the 127.0.0.1 bind the trust model is identical to the static token
today". That is not true: the static token is a secret an attacker must learn; `sk-ant-oat01-` is published in this
repository. Any local process, any container sharing the network namespace, and (combined with **S3**) any web page
the user visits can spend the operator's money.

**Fix.** Keep the prefix check as a *routing* signal only, never as an authentication decision. Require the static
token in every mode:

```csharp
public static bool Check(string mode, string gatewayToken, string sent) => mode switch {
    "static"       => FixedTimeEquals(sent, gatewayToken),
    "subscription" => IsOAuthBearer(sent) && gatewayToken.Length == 0,  // explicit opt-out only
    _              => FixedTimeEquals(sent, gatewayToken) || (IsOAuthBearer(sent) && AllowUnverifiedOAuth),
};
```

**Shipped.** The prefix check is now a routing signal only; every auth mode requires the gateway token. Because a
subscription client's `Authorization` header is occupied by the OAuth bearer bound for upstream, the token travels in
a second header, `X-Confluente-Token`, which Claude Code sends via `ANTHROPIC_CUSTOM_HEADERS`:

```csharp
// Auth.cs — every mode requires the token; they differ only in which header carries it
if (gatewayToken.Length == 0) return false;                  // empty token authenticates nobody
var staticOk       = FixedTimeEquals(sent, gatewayToken);
var subscriptionOk = FixedTimeEquals(headerToken, gatewayToken) && IsOAuthBearer(sent);
return mode switch { "static" => staticOk, "subscription" => subscriptionOk, _ => staticOk || subscriptionOk };
```

Both wrappers (`tools/ccgw.sh`, `packaging/confluente-claude.sh`) set the header in their subscription path and
clear it in their static path, so a shell that used both in turn cannot leak one into the other. Verified live: an
`sk-ant-oat01-` bearer alone, with a wrong side token, and with no credentials all return 401; token-as-bearer,
OAuth-plus-side-token and `x-api-key` all return 200 and route normally.

### S2 — Timing-unsafe token comparison · Medium · FIXED

`sent == gatewayToken` short-circuits on the first differing byte. Over loopback the timing signal is small but not
absent, and the gateway answers unlimited attempts (**S9**).

**Shipped.** `Auth.FixedTimeEquals` wraps `CryptographicOperations.FixedTimeEquals` over the UTF-8 bytes; both
comparisons in `Check` go through it.

### S3 — DNS rebinding · Medium · FIXED

Kestrel binds `http://127.0.0.1:8787` and accepts any `Host`. An attacker-controlled domain whose DNS flips to
127.0.0.1 after the page loads becomes same-origin with the gateway, and the browser will then issue credentialed
cross-origin requests that CORS no longer restricts. Combined with **S1**, the page needs no secret at all.

**Shipped.** `HostGuard` (new file) builds an allow-list from the configured bind — the loopback names, plus the
bind's own host when it names something specific — and a middleware ahead of every route answers 421 to anything
else. A wildcard bind contributes nothing beyond loopback, so the guard cannot be widened by accident. Verified
live: `Host: evil.example` and `Host: 127.0.0.1.nip.io` get 421 on `/v1/messages`, `/healthz` and `/v1/models`
*even with a valid token*, while `127.0.0.1` and `localhost` pass.

### S4 — Unauthenticated endpoints · Medium · FIXED

`/healthz`, `/v1/models` and `/v1/messages/count_tokens` run no `Auth.Check`. `/v1/models` discloses the complete
model registry and therefore which providers the operator has configured; `count_tokens` parses arbitrary
attacker-supplied JSON and runs `EstimateInputTokens` over it, giving an unauthenticated caller a CPU/allocation
amplifier (see **P4**). Apply the same auth gate to `count_tokens` and `models`; leave `healthz` open but strip the
version string, or gate it too.

**Shipped.** `RequireAuth` now backs all three authenticated routes (`messages`, `models`, `count_tokens`), so they
cannot drift in what they accept. `/v1/models` and `/v1/messages/count_tokens` return 401 without a valid credential;
`healthz` stays open for the wrappers' liveness probe but reports only `{"status":"ok"}` — no version. Verified live:
models and count_tokens are 401/200 gated, healthz is open and version-free, messages still 200 with a token.

### S5 — Upstream error bodies relayed to the client · Medium · FIXED

Four sites do `Truncate(ex.Body, 300)` into the client-facing error envelope. Provider error bodies are not under the
gateway's control and routinely echo request fragments; some echo header prefixes. The gateway's stated invariant is
that key material never reaches a log or a client — this path does not enforce it. Emit a fixed, provider-tagged
message to the client (`upstream deepseek returned 400`), log the body locally, and scrub any `sk-` token-shaped
substring before either.

**Shipped.** All three `ex.Body` relay sites now emit a fixed `upstream {provider} returned {status}` to the client,
and log the body to stderr through `SecretScrub.Scrub` (replaces every `sk-…` token with `sk-«redacted»`, covers the
Anthropic OAuth/API-key/refresh-token prefixes and the OpenAI-style keys) then length-capped to 500. `SecretScrub` is
unit-tested. Later change: for a 400 only, the upstream's `error.message` (never the raw body) is appended after the
same scrubbing, because Claude Code matches on its wording to recover.

### S6 — Shipped default token · Low-Medium · FIXED

`token: local-only-token` ships in `config/gateway.yaml` and is reproduced in `README.md`. With **S1** it is largely
moot, but once S1 is fixed this becomes the whole authentication boundary.

**Shipped.** Two parts.

The gateway refuses to start while the token is empty or still `GatewaySettings.DefaultToken`, printing a freshly
generated value to paste in. Writing the file back automatically was rejected: a gateway that rewrites its own
config on startup surprises the operator and fights with packaging, and the refusal already makes the problem
impossible to miss.

More importantly, the token no longer belongs in `gateway.yaml` at all. That file is tracked in git *and* installs
as `/etc/confluente/gateway.yaml`, so a real secret written there would be committed and shipped to every RPM user —
the same failure as the placeholder, with a longer fuse. `token_file:` (default `~/.secrets/confluente.key`) now
takes precedence over an inline `token:`, matching how provider keys have always worked. Both wrappers resolve the
token the same way, so there is one rule, not two.

An unreadable or empty `token_file` refuses startup naming the path, rather than silently falling back to the
inline value — a fallback would turn a typo'd path into a gateway running on the placeholder.

### S7 — File permissions unchecked · Low-Medium · FIXED

`Directory.CreateDirectory(dir)` and `File.AppendAllText` use the process umask; on a permissive umask the ledger
(which records model, provider, token counts, costs and the bearer fingerprint) is world-readable. `Keys.Get` reads
a key file without checking that it is not group/world-readable. Create the ledger directory `0700`, and warn at
startup when a configured `key_file` has mode bits beyond `0600`.

**Shipped.** The ledger directory is set `0700` on Linux every startup (owner-only, regardless of umask), which
shields every file inside it including the rotated ones. At startup the gateway also scans every configured secret
file — provider `key_file`, model `key_file`, and `token_file` — and warns, naming the path and the `chmod 600`
command, when one is group/other accessible. Verified live against the real config: five provider keys at `0644`
produced warnings; the `0600` token file did not.

### S8 — Bearer fingerprint on disk · Low · FIXED

`auth_fp = Ledger.Sha256(apiKey)` writes an unsalted SHA-256 of the live OAuth bearer into `requests.jsonl`.
Preimage is infeasible against a high-entropy token, so this is not a key-recovery risk; it is a stable
cross-session identifier in a file with weak permissions (**S7**). Truncate to the first 8 hex characters, or HMAC
it with a per-install random salt.

**Shipped.** `Ledger.Fingerprint` records only the first 8 hex chars (32 bits) of the SHA-256 — enough to tell two
sessions apart in the ledger, not a full 256-bit hash of the token. The full `Sha256` remains for its own test
vector. Combined with **S7**'s `0700` directory, the fingerprint is now both weaker as an identifier and confined to
the owner.

### S9 — No rate limiting · Low · FIXED

No per-client limit and no concurrency cap on `/v1/messages`. A misbehaving local client (or an authenticated
attacker) can drive unbounded upstream spend. Add `AddRateLimiter` with a concurrency limiter, and consider a
configurable daily cost ceiling checked against the ledger.

**Shipped.** A `SemaphoreSlim`-backed middleware caps simultaneous `POST /v1/messages` requests at
`max_concurrent_requests` (default 8, `0` disables), answering 429 instead of queuing. Verified live: with the cap
at 2 and four concurrent streaming requests, two returned 200 and two 429, and a sequential request still succeeds.
The daily cost ceiling remains future work — it needs per-day ledger summation, which is a `/stats`-adjacent feature
rather than a rate limit.

---

## 2. Correctness issues

| # | Issue | File | Risk | Status |
|---|---|---|---|---|
| C1 | `QuotaTracker` dictionaries mutated without synchronization | `QuotaTracker.cs:128,141` | **High** | **Fixed** |
| C2 | `FailureTracker` reads its quarantine map outside the lock | `FailureTracker.cs:97,104` | **High** | **Fixed** |
| C3 | `subscription_quota_limit` is configured but never consulted | `QuotaTracker.cs:116` | **High** | **Fixed** |
| C4 | Classifier request mutated in place, drifting across failovers | `Program.cs:525` | Medium | **Fixed** |
| C5 | `.force` pin read has a TOCTOU that surfaces as a 500 | `Program.cs:128` | Medium | **Fixed** |
| C6 | Forced route with no price data is logged as costing $0 | `Router.cs:287` | Medium | open |
| C7 | Multi-line SSE `data:` payloads are truncated to the last line | `AnthropicNativeClient.cs:399` | Medium | open |
| C8 | `prices update` crashes on a partially-parsed DeepSeek table | `PriceUpdater.cs:85` | Low | open |
| C9 | `PriceStore.Save` is not atomic | `PriceStore.cs:227` | Low | open |
| C10 | Peak-window `days` matched case-sensitively | `PriceStore.cs:70` | Low | open |
| C11 | `RateAt` trusts its argument is UTC without checking `Kind` | `PriceStore.cs:63` | Low | open |

> **C1, C2 and C3 were fixed on 2026-09-15**, together with **P1**. Line
> references point at the pre-fix code.

### C1 / C2 — Unsynchronized dictionary access on the request path · **High** · FIXED

`QuotaTracker.Quarantine` writes to a plain `Dictionary<string, DateTime>` with **no lock at all**, while
`QuarantinedIds` enumerates the same dictionary — also unlocked — once per routing attempt:

```csharp
// QuotaTracker.cs:127-144
public void Quarantine(string model, DateTime now, int retryAfterSeconds) =>
    _quarantineUntil[model] = now.AddSeconds(Math.Max(0, retryAfterSeconds));   // no lock

public HashSet<string> QuarantinedIds(DateTime now) {
    foreach (var (model, until) in _quarantineUntil)                             // no lock
        if (now < until) ids.Add(model);
}
```

`FailureTracker` has the mirror-image bug: `RecordFailure`/`QuarantineProvider` write `_quarantineUntil` under
`lock (_consecutive)`, but `IsQuarantined` and `QuarantinedProviders` read it with no lock.

Claude Code issues concurrent requests routinely — parallel tool calls, subagents, and background classifier calls
all land on `/v1/messages` at once. A write landing during an enumeration throws
`InvalidOperationException: Collection was modified`, which no catch clause in the handler covers, so the request
dies as an unhandled 500. A concurrent write that triggers a `Dictionary` resize can, in the worst case, corrupt the
bucket chain and spin a reader forever.

**Shipped**, as the **R3** consolidation. Both quarantine maps are now one `Quarantine` type over a
`ConcurrentDictionary`, so neither tracker owns raw dictionary state and the bug cannot be reintroduced in one of
them alone. `_requests` became a `ConcurrentDictionary<string, List<DateTime>>` whose lists are individually locked
(they are still mutated by `RemoveAll`), which also drops the old global lock to per-model contention.

Two things the consolidation surfaced that the audit had missed:

- The trackers deliberately **disagree** about a zero cooldown. `QuotaTracker` treats `Retry-After: 0` as "no
  quarantine"; `FailureTracker` always wants a real cooldown. Unifying on a floor of 1 broke an existing test, so
  `Quarantine.Bench` imposes no floor and each caller clamps its own input.
- `Bench` extends a deadline but never shortens one. A transient 60s failure landing after a 1800s credit-exhaustion
  bench must not release the account-empty provider early — with two maps and two code paths that ordering was
  previously luck.

Regression cover: `QuarantineTests.ConcurrentBenchAndProbe_KeepsEveryKey` and
`ConcurrentBenchAndEnumerate_DoesNotThrow`. Verified they are not vacuous by temporarily reverting `Quarantine` to a
plain `Dictionary` — the lost-write test fails, confirming it catches the original defect.

### C3 — The soft quota filter is dead code · **High** · FIXED

`config/gateway.yaml` ships `subscription_quota_limit: 50`, documented as "max subscription-billed requests per
model per rolling 5-hour window". `QuotaTracker.Exhausted` implements it. Nothing in `src/` ever calls it:

```
$ grep -rn "Exhausted(" --include=*.cs src/
src/Confluente/QuotaTracker.cs:116:    public bool Exhausted(string model, DateTime now)
```

Only `QuarantinedIds` (the 429 backstop) feeds the router's exclusion set. The operator believes subscription
depletion is being paced; it is not. The entire `_requests` bookkeeping — including the startup ledger replay
(**P1**) — exists purely to feed a predicate nobody asks.

**Shipped.** `QuotaTracker.ExhaustedIds` returns the subscription models at their limit, and `Program.cs` unions it
into the model-exclusion set beside the 429 quarantine. The subscription-eligible id list is computed once at
startup, since only those models can burn subscription quota.

One coupled bug found while verifying it: the **dry-run path never called `Record`**, yet it writes
`billing: subscription` to the ledger — which the startup replay *does* count. The live counter and the file it is
rebuilt from therefore disagreed, and a restart would invent spend that the running process never saw. Dry-run now
records like the real path.

Verified live with `subscription_quota_limit: 2`: Opus serves 2 requests, then routing moves to Sonnet, then Haiku,
then falls through to paid `deepseek-v4-flash` — each subscription model spending exactly its allowance before
stepping aside, and the request still getting served rather than 529-ing. After a restart the eleventh request still
routes to deepseek, confirming the ledger replay carries the spend across process boundaries.

### C4 — Classifier mutation drifts across failover attempts · Medium · FIXED

`ClassifierGuard.PrepareClassifierRequest(req, modelDef, provider.Wire)` mutates the **caller's** `req` in place:
it sets `req.Thinking` and raises `req.MaxTokens`. `AnthropicNativeClient` deep-clones before its own mutations,
precisely so "the caller's object survives intact for a 429 failover re-route" — but `ClassifierGuard` runs before
that clone, so the protection does not apply to it.

Consequence: attempt 1 routes against a model with `thinking: always_on`, which injects `thinking` into the request
and raises `max_tokens` from 64 to 2048. Attempt 2 (after a failover) re-derives capabilities from the *mutated*
request: `Capabilities.Derive` now emits a `thinking` tag that the original request never required, and
`needCtx = est + req.MaxTokens` is 1984 tokens larger. The failover route is filtered against requirements the
client never asked for — it can pick a different model than it should, or find no candidate at all and 529.

`est` is likewise computed once before the loop while `req` changes inside it, so the two disagree from attempt 2 on.

**Shipped.** `PrepareClassifierRequest` returns a copy when it must rewrite thinking/max_tokens (and the caller's
request otherwise), built on a new `AnthropicRequest.Clone()`. `RunAttempt` reassigns its local `req` to the result,
so the handler's request is never mutated and a failover re-derives capabilities from the request as it arrived. A
regression test asserts the caller's `Thinking` and `MaxTokens` are untouched.

### C5 — `.force` pin read races with `force auto` · Medium · FIXED

```csharp
var pin = File.Exists(pinFile) ? File.ReadAllText(pinFile).Trim() : null;
```

Runs on every request. If `confluente force auto` deletes `.force` between the two calls, `ReadAllText` throws
`FileNotFoundException`, which no catch covers → 500. Wrap in try/catch, or better, cache the pin with a
`FileSystemWatcher` (see **P3**).

**Shipped**, as part of **P3**'s `PinFile` type: the value is checked and read from the same `FileInfo` snapshot,
and a file that vanishes mid-read is treated as "no pin", so the delete can no longer surface as a 500.

### C6 — Forced routes with no price are logged as free · Medium

`Router.Make` falls back to `(CostIn: 0.0, CostOut: 0.0, "flat")` when the price store has no entry, while the
ranked path uses `double.MaxValue` and refuses to route. A pinned model with no price data therefore writes
`cost_est: 0` to the ledger on every request, silently understating spend for exactly the configuration an operator
uses when experimenting with a new model. Use `double.NaN` (or null) and record the absence explicitly, so
aggregation can distinguish "free" from "unknown".

### C7 — Multi-line SSE data is truncated · Medium

```csharp
else if (line.StartsWith("data:", ...)) data = line[5..].Trim();   // overwrites, never appends
```

The SSE specification allows a single event to carry several `data:` lines, concatenated with `\n`. This assignment
keeps only the last one. No current provider triggers it (Anthropic sends single-line data), so this is latent — but
it fails silently and corrupts the relayed stream when it does fire. Accumulate into a `StringBuilder` and join with
`\n`. Note the paired constraint in `SseWriter.EventAsync`, which documents that `dataJson` must not contain
newlines: fixing the reader requires the writer to re-split, or both stay consistent by design.

### C8 — `prices update` can crash mid-fetch · Low

`PriceUpdater.FetchDeepSeekAsync` guards only `missPeak`/`missOff` before indexing, then reads `d["outPeak"]`
unguarded → `KeyNotFoundException` on a page whose output row failed to parse. That exception is not in the caller's
filter (`HttpRequestException or TaskCanceledException or InvalidDataException`), so it escapes `CliPrices` and
aborts the whole update, discarding the providers not yet fetched. Same class of gap: `P()` calls
`double.Parse` on regex captures and can throw `FormatException`. Guard the lookups and widen the catch.

### C9 — `PriceStore.Save` is not atomic · Low

`File.WriteAllText` straight onto `prices.json`. An interrupted write leaves a truncated file; `Load` tolerates it
(falls back to seeds), so the failure is degraded-but-silent rather than fatal. Write to `prices.json.tmp` and
`File.Move(..., overwrite: true)`.

### C10 / C11 — Price-tier edge cases · Low

`w.Days == "all"` / `== "weekdays"` is ordinal and case-sensitive, so a hand-edited `days: Weekdays` silently means
"never peak" — the model then always bills at the off-peak rate in the estimate. Use
`StringComparison.OrdinalIgnoreCase` and reject unknown values at load. Separately, `RateAt` derives the hour from
the `DateTime` it is handed without asserting `Kind == Utc`; every current caller passes `DateTime.UtcNow`, but a
future caller passing a local time gets a silently wrong tier. Assert, or take a `DateTimeOffset`.

---

## 3. Are the computations and the resulting dataset coherent?

**Now yes.** The ledger is the project's only record of what routing actually cost, and three independent defects
made its rows internally inconsistent. **D1, D2 and D3 were fixed on 2026-09-16** — the sections below are kept as
the record of what was wrong, each carrying a note describing what shipped.

### D1 — `cost_est` is not derived from the token counts stored beside it · **High** · FIXED

Every ledger row carries `input_tokens`, `output_tokens` and `cost_est`. The first two are the upstream's real
counts when the provider reports them. `cost_est` is `RouteResult.Cost`, computed at routing time from
`estPromptTokens` (a `chars / 4` heuristic) and `req.MaxTokens` — the *ceiling* on output, not the actual output:

```csharp
// Router.cs:256
var cost = rate.CostIn * estPromptTokens / 1_000_000 + rate.CostOut * req.MaxTokens / 1_000_000;
```

A request that was allowed 8192 output tokens and produced 40 is billed in the ledger as if it produced 8192. Summing
`cost_est` across the ledger overstates spend by whatever the average `max_tokens`-to-actual ratio is — routinely
an order of magnitude. The row contains everything needed to compute the truth and does not do it.

**Fix.** Keep `cost_est` (it is the number the ranking used, and it belongs in the row for auditing the decision) but
add `cost_actual`, recomputed from the harvested `input_tokens`/`output_tokens` at ledger-append time. Extract a
`CostCalculator.For(rate, inTokens, outTokens)` used by both sites so they cannot drift.

**Shipped.** `Pricing.Cost(rateIn, rateOut, inTokens, outTokens)` is the one formula, used by the router's ranked and
forced paths and by the ledger's new `cost_actual`. `RouteResult` now carries `RateCostIn`/`RateCostOut` — the rates
actually in force at the chosen tier — so the ledger prices the real token counts without re-reading the price store
at a possibly different clock reading. `cost_actual` stays `null` when the upstream reported no usage, and is `0.0`
for subscription-billed requests (whose marginal cost really is nil).

### D2 — The OpenAI wire discards the upstream's real token counts · **High** · FIXED

`OpenAiWire.ParseChunk` and `ParseCompletion` both parse `prompt_tokens` correctly. `Program.cs` then ignores it:

```csharp
// Program.cs:681-683 (streaming)             // Program.cs:699-701 (non-streaming)
if (chunk.CompletionTokens is int c2) outputTokens = c2;    outputTokens = completion.CompletionTokens ?? 0;
if (chunk.FinishReason is string fr) finishReason = fr;     finishReason  = completion.FinishReason ?? "";
//  chunk.PromptTokens — never read               completion.PromptTokens — never read
```

`inputTokens` therefore stays at `routed.EstPromptTokens` for every OpenAI-wire request, and the ledger records the
`chars / 4` guess in a field the anthropic wire fills with ground truth. Rows from the two wires are not comparable,
and calibrating the estimator against reality — the obvious next step for a cost router — is impossible from this
data. One line per site fixes it: `if (chunk.PromptTokens is int p) inputTokens = p;`.

**Shipped.** Both OpenAI-wire paths now harvest `prompt_tokens` into `inputTokens` (streaming from the usage chunk,
non-streaming from the completion). A `TokensEstimated` flag records whether the count is measured or the heuristic,
so estimated and measured rows are finally distinguishable — the prerequisite for calibrating the estimator. On the
streaming path the wire still commits the pre-call estimate in `message_start` (it must, before any token arrives),
but the ledger is written after the stream ends and carries the real count. Verified live against DeepSeek's
OpenAI-compat endpoint: a short request that estimated 5 prompt tokens reported 35 real, and the ledger recorded
`tokens_estimated: false, input_tokens: 35, output_tokens: 15, cost_actual: 1.666e-05 < cost_est: 2.884e-05`.

### D3 — Three hand-written ledger schemas that have already drifted · Medium · FIXED

The ledger entry is constructed as an anonymous object at three separate sites (`Program.cs:209`, `:605`, `:706`).
The dry-run row is missing `auth`, `auth_fp`, `unified_5h_utilization`, `unified_7d_utilization` and
`unified_overage_status`; the other two carry them. A consumer reading the file must treat every field as optional
and cannot tell "absent because dry-run" from "absent because the provider sent no quota header". `QuotaTracker`
already depends on this schema (`billing`, `model`, `ts` are load-bearing per its own doc comment) with no
versioning to protect it.

**Fix.** One `LedgerEntry` record, one `Ledger.Append(LedgerEntry)` overload, a `schema_version` field, and nullable
fields written explicitly as `null` rather than omitted.

**Shipped.** One `LedgerEntry` record replaced all three anonymous objects, serialized snake_case with nulls written
explicitly and a `schema: 1` field. `QuotaTracker`'s three load-bearing fields (`ts`, `model`, `billing`) keep their
names, pinned by test. One trap surfaced along the way: `SnakeCaseLower` renders `Unified5hUtilization` as
`unified5h_utilization`, dropping the underscore before the digit — a silent rename of the old `unified_5h_utilization`
that would have broken any reader of an existing ledger, so those two names are pinned with `[JsonPropertyName]`.

### D4 — Streaming providers that omit usage record zero output · Medium · FIXED

If an OpenAI-wire provider does not send a final usage chunk, `outputTokens` stays 0 and the ledger claims the
request produced nothing — while `cost_est` simultaneously claims it produced `max_tokens`. The same row asserts both.
Record `output_tokens: null` when no usage arrived, and count such rows so the gap is visible.

**Shipped.** `OutputTokens` is now `int?` and stays null when the upstream reported no usage, distinct from a real
zero; `CostActual` is null in the same case, so a request whose usage never arrived no longer reads as a free call.

### D5 — `cache_hit_in` is collected, stored, and never used · Low

`PriceDef.CacheHitIn` / `OffPeakCacheHitIn` are scraped by all four fetchers, persisted in `prices.json`, and read
back by `PriceStore`. No cost computation references them. Claude Code sends `cache_control` blocks on the system
prompt, so cache hits are the dominant input mode in a real session, and the router ranks every model at its
cache-*miss* rate — systematically mis-ranking providers whose cache discount differs (DeepSeek's is ~10×). Either
model the cache-hit fraction in the ranking or document the field as informational.

### D6 — The estimator over-counts structured payloads · Low

`EstimateInputTokens` counts `chars / 4` over raw JSON, including braces, quotes and schema keywords. For
tool-heavy Claude Code requests the JSON structural overhead is a large fraction of the payload, so the estimate runs
high — which inflates `cost_est` (**D1**) and tightens the context filter (`Context >= est + max_tokens`) enough to
exclude models that would in fact have fit. The code's own comment flags SharpToken calibration as pending; **D2** is
the prerequisite, since calibration needs real counts to calibrate against.

---

## 4. Performance bottlenecks

| # | Bottleneck | File | Risk | Status |
|---|---|---|---|---|
| P1 | Full ledger replayed synchronously at every startup | `QuotaTracker.cs:52` | **High** | **Fixed** |
| P2 | Whole request payload serialized + deserialized per attempt | `AnthropicNativeClient.cs:358,429` | **High** | **Fixed** |
| P3 | Two filesystem syscalls per request for the `.force` pin | `Program.cs:128` | Medium | **Fixed** |
| P4 | `EstimateInputTokens` materializes the entire payload as strings | `Translator.cs:432` | Medium | open |
| P5 | Ledger append: global lock + open/close/flush per request | `Ledger.cs:43` | Medium | open |
| P6 | `HttpClient` with an infinite timeout and no connection lifetime | `Program.cs:62` | Medium | open |
| P7 | `requests.jsonl` never rotates | `Ledger.cs` | Medium | **Fixed** |

### P1 — Unbounded startup replay · **High** · FIXED

`QuotaTracker`'s constructor reads **every line of every `*.jsonl` file** in the ledger directory, parses each as
JSON, and keeps every subscription-billed timestamp in memory — with no date filter, even though only the trailing
5 hours can ever matter. Combined with **P7** (the file never rotates) this grows without bound: a few months of
routine use is hundreds of megabytes parsed synchronously before the listener accepts its first connection. And per
**C3** the resulting data structure is never read.

**Shipped, in two stages.** The replay first dropped out-of-window entries as it read them, bounding the *retained*
set by 5 hours. Now, with **P7**'s daily rotation in place, it walks the files newest-first and skips a dated file
outright once its date predates the window — rotation names each file for its own UTC day, so a file older than the
cutoff's date cannot hold an in-window entry, and the first such file ends the whole replay. At most the current
file and the previous day's are read, so startup is O(one day) rather than O(all history). The date-skip is strict
(`fileDate < cutoff.Date`), so the boundary case — a window crossing midnight, where yesterday's file still matters
— is read, and is covered by a test. A legacy monthly `requests-YYYY-MM.jsonl` has no parseable date and is read in
full rather than skipped.

### P2 — Double payload copy per attempt · **High**

```csharp
req = JsonSerializer.Deserialize<AnthropicRequest>(JsonSerializer.Serialize(req, Json.Snake), Json.Snake)!;
```

Both `StreamAsync` and `CompleteAsync` open with this. For a Claude Code session near its context limit the request
is multiple megabytes; this allocates a full string copy plus a full object graph copy, per attempt, before the
request even leaves the process. On failover it happens again. Every one of those strings is large enough for the
Large Object Heap, so the cost is gen-2 pressure, not just allocation.

The clone exists to protect the caller's `req` from `NormalizeToolChoice` / `StripThinkingBlocks` / the `Model` and
`Stream` assignments — four narrow, well-understood mutations.

**Shipped**, as the "snapshot and restore the four mutated fields" option. `SerializeForWire` snapshots `Model`,
`Stream`, `ToolChoice` and every assistant message's `Content`, applies the mutations, serializes once, and restores
in a `finally`. There is now one serialize and zero deserialize per attempt instead of two serializes plus a
deserialize. The restore is load-bearing rather than cosmetic: two anthropic-wire providers can disagree on
`strip_thinking`, so a request stripped for Z.ai must still carry its thinking blocks when the next attempt routes
to DeepSeek (`strip_thinking: false`). Regression tests pin the restore of thinking blocks, model and tool_choice.

### P3 — Pin file polled per request · Medium · FIXED

`File.Exists` + `File.ReadAllText` on every `/v1/messages` — two syscalls on the hot path for a value that changes
only when the operator runs `force`. Cache it behind a `FileSystemWatcher`, or at minimum a 1-second TTL. Fixes
**C5** at the same time.

**Shipped**, as a `PinFile` type: the value is cached and re-read only when the file's existence or last-write time
changed, so the steady state costs one stat and no read per request. A `FileSystemWatcher` was considered and
rejected — for a single rarely-changed file it buys the removal of one stat at the cost of a background thread, its
disposal, and its missed-event handling, none of which the pin's rarity justifies. `force` still takes effect on the
next request, since a write bumps the file's mtime.

### P4 — Estimator allocates the payload again · Medium

```csharp
r.Messages.Sum(m => m.Content.ToString().Length)
```

`JsonElement.ToString()` on an array re-serializes the element into a fresh string purely to take its `.Length`.
Every message, every request — and `count_tokens` exposes it unauthenticated (**S4**). `GetRawText()` has the same
problem; what is wanted is the raw span length. Compute it once at deserialization time, or use a
`Utf8JsonReader` pass that counts bytes without materializing.

### P5 — Ledger writes serialize the request path · Medium

`File.AppendAllText` under a process-wide `lock` opens the file, writes, flushes and closes — synchronous blocking
I/O executed on the async request path while holding a lock every other request needs. At low request rates this is
invisible; with parallel subagents it is a hard serialization point, and it blocks a thread-pool thread while doing it.

**Fix.** A `System.Threading.Channels` producer/consumer with a single background writer holding one open
`StreamWriter`, flushed on an interval. `Append` becomes a non-blocking `TryWrite`.

### P6 — No upstream timeout · Medium

`new HttpClient { Timeout = Timeout.InfiniteTimeSpan }` is correct for streaming responses but means a provider that
accepts the connection and then goes silent hangs the request forever — no failover, no error, the client just waits.
Nothing sets `PooledConnectionLifetime` either, so a provider's DNS change is never picked up in a long-running
process.

**Fix.** Keep the infinite overall timeout, but set a per-request `CancellationTokenSource` timeout covering
connect + response-headers (`HttpCompletionOption.ResponseHeadersRead` already splits this out cleanly), and a
`SocketsHttpHandler` with `PooledConnectionLifetime = TimeSpan.FromMinutes(5)` and an explicit `ConnectTimeout`.

### P7 — No ledger rotation · Medium · FIXED

`requests.jsonl` grows forever. Drives **P1**, and eventually makes the file unwieldy for any consumer. Roll daily
(`requests-YYYY-MM-DD.jsonl` — `QuotaTracker` already globs `*.jsonl`, so the reader needs no change) and prune
beyond a configurable retention.

**Shipped.** The current `requests.jsonl` rolls over to `requests-YYYY-MM-DD.jsonl` on the first append after
midnight UTC, keyed off the file's last-write time so it survives a restart. Files older than
`ledger_retention_days` (default 30, `0` = keep) are pruned at startup and on each rollover. The current filename is
unchanged, so `tail -f` and the existing `.gitignore`/docs keep working; the reader still globs `*.jsonl`, and a
legacy monthly file is read in full rather than pruned.

---

## 5. Is a refactor worth the effort?

Yes, but a targeted one. The codebase is in good shape overall — the documentation is unusually thorough, the wire
DTOs are well factored, and the pure logic (`Router`, `ClassifierGuard`, `Translator`, `QuotaExhaustion`) is
genuinely unit-testable and well tested. The problems are concentrated in three places, and all three are the places
the defects above cluster.

**R1 — Break up `Program.cs` (740 lines) · High value. DONE 2026-09-16.** The `/v1/messages` handler was one
~260-line lambda holding the failover loop, the dry-run path, key resolution, nine catch clauses and two of the
three ledger schemas. It was the only significant part of the system with no direct test coverage, and **C4**,
**D1**, **D2** and **D3** all lived inside it.

**Shipped** in two passes: the bug-fix passes (C4/D1/D2/D3) had already extracted `RequireAuth`, `RunAttempt`,
`Row`, `UpstreamClientMessage` and `SecretScrub`; the refactor pass then pulled the ~60-line dry-run body into
`WriteDryRun` and the three duplicated "JSON-vs-SSE error" blocks into `WriteError`, and fixed the dry-run block's
mis-indentation. The handler is now ~140 lines with the failover loop as the only remaining non-trivial shape. The
full `RouteAttempt → Outcome` state machine the audit sketched is deliberately deferred: the `when`-guard
classification it would extract is the part the tests cannot exercise (no TestServer harness), so restructuring it
buys no testability today and risks the streaming/failover behavior that is only covered by live smoke. Verified
live after the refactor: dry-run (JSON, SSE, ledger row) and the error envelope are byte-identical to before.

**R2 — One `LedgerEntry` record · High value, low effort. DONE 2026-09-16.** Kills **D3**, was the precondition for
**D1**'s `cost_actual` and **D4**'s nullable output, and gave the schema a version field. The one `Ledger.Append`
call site is now the dry-run/classifier/relay rows' single point of truth, so a future field change cannot drift
between them again.

**R3 — Consolidate the two trackers · High value, low effort. DONE 2026-09-15.** `QuotaTracker` and `FailureTracker`
were the same pattern (a quarantine map plus a counter) implemented twice with three different locking disciplines
between them, which is exactly why **C1** and **C2** existed. A single `Quarantine` type over `ConcurrentDictionary`
now owns every bench; the trackers are thin wrappers, and both bugs are unrepresentable. It also forced two implicit
behaviours into the open — the zero-cooldown disagreement and the never-shorten rule — which are now documented and
tested rather than accidental.

**R4 — A `Pricing` module · Medium value. DONE 2026-09-16.** `RateAt`, the ranking formula and the (missing)
actual-cost computation are the system's reason to exist and were spread across `PriceStore`, `Router.Route` and
`Router.Make` with inconsistent missing-price semantics (**C6**). One `Pricing.Cost` module now owns "what does this
cost", closing **D1**; **C6** (the forced-route `$0` fallback) and **D5** (cache-hit) remain for a later pass over
the rate tiers.

**Not worth refactoring.** `Translator.SanitizePattern` and `EscapeBracketInClass` are gnarly, but they are pure,
well-commented, covered by tests, and encode hard-won knowledge about four providers' regex validators — leave them
alone. `PriceUpdater`'s scrapers are inherently brittle by nature, not by construction; they fail loudly and degrade
correctly (**C8** aside). The wire DTO layer needs nothing.

---

## Open items

Checked against the code on 2026-12-17. No security finding is open.

| Item | State |
|---|---|
| C6–C11 | Open |
| P4, P5, P6 | Open. P6 matters most: an upstream that accepts a connection and then goes silent hangs the request |
| D5 | Partly addressed: cached input is priced for session affinity and in `cost_actual`; other candidates rank at the miss rate |
| D6 | Open |

Found in later reviews and still open, all low:

- Tool-input repair (`repair_tool_input`) runs only on streaming responses.
- That repair decodes any JSON-looking string when the schema also allows a container, so it can convert a string the
  model meant as a string. It is best-effort and off by default.
- It reads `type` on a property and on its direct `anyOf`/`oneOf`/`allOf` branches only. Deeper schemas are left alone.
- The Z.ai price parser records `0` when only one of the input and output cells is unreadable, so "unknown" reads as
  "free".
- It maps page names to registry ids by lower-casing; a name that differs in another way keeps its old price.
- A relative `token_file` resolves against the config directory in the gateway but against the current directory in the
  shell wrappers. Use an absolute or `~` path.

---

## Suggested order

1. ~~**S1** (auth bypass) and **S3** (rebinding) — together, they are the only issues with an external attacker in the loop.~~ **Done 2026-09-15** (with S2 and S6).
2. ~~**C1**/**C2** via **R3** — stability under the concurrency the client actually generates.~~ **Done 2026-09-15.**
3. ~~**C3** — either wire up the filter or delete the setting and its bookkeeping.~~ **Done 2026-09-15** (wired up).
4. ~~**R2**, then **D2** and **D1** — make the ledger mean what it says before anything is built on it.~~ **Done 2026-09-16** (with D3, D4 and R4).
5. ~~**P7**, finishing **P1** — rotate the ledger, then make the replay O(newest file) rather than O(history).~~ **Done 2026-09-16.**
6. ~~**C4**, **C5**, **P2**, **P3** — hot-path correctness and cost.~~ **Done 2026-09-16.**
7. ~~**R1** — once the above have shown exactly which seams the handler needs.~~ **Done 2026-09-16** (helper extraction; state machine deferred — see R1).

# Confluente — Two-Driver Model Gateway for Claude Code

**Status:** Draft spec v0.2 (2026-08-15)
**Phase 1 scope:** cloud providers only — **DeepSeek, Z.ai (GLM), Kimi (Moonshot)**.
Local inference (Ollama / llama.cpp) deferred to phase 2.
**Drivers:** exactly two — **API cost** and **model capability**. Nothing else
ranks models. (Complexity estimation feeds the capability filter, §4.7.)
The cost score carries a per-model **quality weight** — a preference knob that
scales a model's effective cost, not a third driver.

---

## 1. Purpose

Confluente is a small local HTTP service that sits between the Claude Code CLI
and the user's three cloud providers, with a strict division of labor:

- **Backends (phase 1).** DeepSeek (`api.deepseek.com/anthropic`,
  **Anthropic-native**), Z.ai GLM (`api.z.ai/api/anthropic`,
  **Anthropic-native**), Kimi/Moonshot (`api.moonshot.ai/anthropic`,
  **Anthropic-native**). API keys live in a local vault,
  pooled per provider.
- **Gateway.** The only decision-maker. Routes each request to the *cheapest
  model that can actually do the job* — capability filter first (fed by request
  structure and, optionally, a complexity estimate), then cost minimization —
  and picks the key within the chosen provider's pool. The user can **force** a
  model at any time, bypassing both drivers.
- **Price store.** Per-model prices are stored locally and refreshed on demand /
  on a TTL, because provider prices move and must never be hardcoded.
- **Claude Code.** Does everything else — agent loop, tools, context
  management, compaction, sessions. Unmodified, pointed at the gateway.

**Design invariant:** routing has exactly two drivers. Operational inputs
(backend health, key validity, price data) are *filters*: they remove
candidates, they never rank them. Forcing is an explicit user decision, not a
driver. A model's `quality` weight is part of the cost driver itself: it
divides the cost score (§4.3), never ranks separately.

## 2. Feasibility — Yes

1. **Single integration point.** Claude Code supports custom
   Anthropic-compatible endpoints via `ANTHROPIC_BASE_URL` /
   `ANTHROPIC_AUTH_TOKEN`. Nothing else to integrate.
2. **The provider set is translator-friendly.** Z.ai serves the Anthropic
   Messages API natively (zero translation); DeepSeek and Kimi speak
   OpenAI-compatible chat completions, so **one** Anthropic⇄OpenAI translator
   covers two of three providers. (Update: DeepSeek also ships an
   Anthropic-native leg and moved onto it — OpenAI-wire translation of
   thinking-mode histories proved lossy: Claude Code sessions carry tool-call
   turns with no thinking material, which DeepSeek's thinking mode rejects.
   The translator stays for OpenAI-compat providers without a native leg,
   e.g. OpenRouter.)
3. **Prior art proves the plumbing** — claude-code-router routes Claude Code
   across providers through this exact seam; LiteLLM's `/v1/messages` is used
   the same way. The two-driver decision surface plus the local price store is
   the part we build.

## 3. Architecture

```
┌─────────────────────────┐
│  Claude Code CLI         │  agent loop, tools, context mgmt — unchanged
│  ANTHROPIC_BASE_URL ───▶ │  http://127.0.0.1:8787
└────────────┬─────────────┘
             │  Anthropic Messages API
┌────────────▼─────────────┐
│  CONFLUENTE GATEWAY  :8787
│  Anthropic front         │  /v1/messages (SSE+JSON) · /count_tokens · /models
│  Router (2 drivers)      │  capability filter (structure + complexity)
│                          │  → min expected cost  (+ forced override)
│  Translator              │  Anthropic ⇄ OpenAI-compat (DeepSeek, Kimi)
│  Price store             │  local JSON · refresh CLI · TTL · drift check
│  Key vault + health      │  3 provider pools · quarantine · rotation
│  Ledger                  │  JSONL + /stats + dry-run
└──────┬──────────┬────────┴─────────────┐
       │          │                      │
┌──────▼─────┐ ┌──▼───────────────┐ ┌────▼──────────────┐
│ Z.ai (GLM) │ │ DeepSeek         │ │ Kimi (Moonshot)   │
│ Anthropic- │ │ Anthropic-native │ │ Anthropic-compat  │
│ native     │ │ api.deepseek.com │ │ api.moonshot.ai   │
│ api.z.ai   │ │ /anthropic       │ │ /anthropic        │
└────────────┘ └──────────────────┘ └───────────────────┘
```

**Request flow:** front (token check, parse) → forced-model check → capability
derivation (structure + complexity, §4.7) → registry filter (caps + health +
key availability) → cost score from price store → translate → backend call →
stream translation back → failover loop if needed → ledger append.

## 4. Components

### 4.1 Anthropic front

Emulates the subset of the Messages API Claude Code uses:

- **`POST /v1/messages`** — streaming (SSE, `text/event-stream`) and
  non-streaming (JSON). SSE contract: `message_start` (usage `input_tokens`),
  `content_block_start`, `content_block_delta` (`text_delta` /
  `thinking_delta` / `input_json_delta` with `partial_json`),
  `content_block_stop`, `message_delta` (stop_reason + `output_tokens`),
  `message_stop`, `ping`, `error`.
- **`POST /v1/messages/count_tokens`** — used by Claude Code for context
  bookkeeping / auto-compact; must be accurate (±5% target). Native where the
  provider exposes it (Z.ai Anthropic-native); calibrated per-model estimator
  for OpenAI-compat providers; drift logged.
- **`GET /v1/models`** — lists virtual + concrete ids.
- **Headers.** Pass `anthropic-beta:*` through to the Z.ai leg, ignore on
  OpenAI-compat legs — never reject unknown betas.
- **Errors.** `{"type":"error","error":{"type":…,"message":…}}` with codes
  400/401/403/404/413/429/500/529; upstream errors mapped into it.

### 4.2 Registry, provider catalog, price store

```yaml
# providers.yaml
providers:
  deepseek:
    api_base: https://api.deepseek.com/anthropic  # Anthropic-native /v1/messages
    wire: anthropic
  zai:
    api_base: https://api.z.ai/api/anthropic   # Anthropic-native /v1/messages
    wire: anthropic
    # alt: https://api.z.ai/v1 (OpenAI-compat) — verify at seed
  kimi:
    api_base: https://api.moonshot.ai/anthropic   # Anthropic-native /v1/messages
    wire: anthropic
  qwen:
    api_base: https://dashscope-intl.aliyuncs.com/apps/anthropic  # Anthropic-native
    wire: anthropic

# models.yaml — costs are seeds; the authoritative matrix lives in the price
# store (`confluente prices update` fetches the provider pricing pages:
# api-docs.deepseek.com/quick_start/pricing, docs.z.ai/guides/overview/pricing,
# platform.kimi.ai/docs/pricing/chat-*,
# www.qwencloud.com/models/<id> marketplace pages).
models:
  - id: deepseek-v4-flash            # 1M ctx; peak 01-04 & 06-10 UTC weekdays
    provider: deepseek
    caps: [tool-use:basic, thinking, coding, speed:fast]
    prices:
      cost_in: 0.44                  # peak cache-miss input
      cost_out: 1.32
      off_peak_in: 0.22              # all other hours, weekends included
      off_peak_out: 0.66
      cache_hit_in: 0.014
      peak_windows_utc: [ { start: 1, end: 4, days: weekdays },
                          { start: 6, end: 10, days: weekdays } ]
  - id: deepseek-v4-pro              # 1M ctx; same windows; reliable tier
    provider: deepseek
    caps: [tool-use:reliable, thinking, coding]
  - id: deepseek-v4-flash-vision-exp # 1M ctx; vision + basic tier
    provider: deepseek
    caps: [tool-use:basic, vision, thinking, coding, speed:fast]
  - id: glm-5.3                      # 1M ctx, text-only, thinking always-on
    provider: zai
    caps: [tool-use:reliable, thinking, coding]
  - id: glm-5.3-flash                # 1M ctx, multimodal; 50% promo to 2026-09-09
    provider: zai
    caps: [tool-use:reliable, vision, thinking, coding, speed:fast]
  - id: glm-4.6v                     # 128K ctx, vision
    provider: zai
    caps: [tool-use:basic, vision, thinking]
  - id: kimi-k2.7-code               # 256K ctx, multimodal; requires thinking on;
    provider: kimi                    # tool_choice tool/any + thinking → 400
    caps: [tool-use:basic, vision, thinking, coding]
  - id: kimi-k3                      # 1M ctx flagship; accepts thinking off
    provider: kimi                    # and forced tool_choice
    caps: [tool-use:reliable, thinking, coding]
  - id: kimi-k2.6                    # 256K ctx, vision; thinking must be enabled
    provider: kimi
    caps: [tool-use:basic, vision, thinking]
  # kimi-k2.7-code-highspeed deliberately not registered: speed is not a driver
  - id: qwen3.7-flash                # 1M ctx; thinking always-on; cheapest flat leg
    provider: qwen
    caps: [tool-use:basic, vision, thinking, speed:fast]
  - id: qwen3.7-plus                 # 1M ctx; 20% off promo (no published end date)
    provider: qwen
    caps: [tool-use:reliable, vision, thinking]
  - id: qwen3.8-flash                # 1M ctx; rejects tool_choice tool/any (400)
    provider: qwen                    # disabled: true — registered, not advertised
    caps: [tool-use:basic, vision, thinking, speed:fast]
  - id: qwen3.8-max                  # 1M ctx; expensive — pin for extreme jobs
    provider: qwen
    caps: [tool-use:reliable, vision, thinking, coding]

virtual:
  auto: { require: [] }        # cheapest model that satisfies the derived caps
```

Caps are **provisional and pessimistic** until M0 golden fixtures pass for a
given model; untested models default to `tool-use:basic`.

**Time-of-day pricing** (2026-08-28): the price store carries the full matrix
per model — peak/off-peak input/output rates and the UTC windows that bill at
peak; the router scores each candidate at the *current* UTC time and records
the tier (`flat|peak|off-peak`) in the ledger. A passed `promo_until` deadline
counts as stale, forcing a re-fetch warning.

**Capability tag set (closed, v1):** `tool-use:reliable|basic|none`, `vision`,
`thinking`, `coding`, `ctx:<N>` (derived: context ≥ est. prompt + max_tokens),
`speed:fast|slow`.

**Price store.** Local JSON (`<cfg>/prices.json`), versioned, one entry per
model: `{cost_in, cost_out, currency, source_url, fetched_at}`. Rules:

- Seeded from shipped defaults; **every seeded value is a placeholder until the
  first refresh** — provider prices move and this spec must not hardcode them.
- `confluente prices update` re-pulls from configured sources (provider pricing
  pages; OpenRouter's public models API as a cross-check for models it lists)
  and writes `fetched_at`.
- **TTL 7 days** — stale prices trigger a startup warning, not a routing change.
- Manual `prices.overrides.yaml` wins over fetched values (user pins a promo
  rate, etc.).
- Price changes are appended to a log (`old → new`), so historical ledger
  entries can be re-costed.
- **Drift check:** ledger-computed spend per provider vs the provider's usage
  dashboard, reconciled on demand; mismatches flagged.

### 4.3 Router — the two drivers, plus forcing

**Forced override (checked first, bypasses both drivers).** Three levers,
precedence high → low:

1. `/model <id>` in Claude Code — the request body then carries a concrete
   model id, which pins the route (ledger reason: `forced`).
2. `confluente force <id>` / `confluente force auto` — gateway-level pin in
   config.
3. `default_model:` in config.

**Driver 1 — capability (binary filter).** Required tags derived from request
*structure* (and optionally the complexity estimate, §4.7):

| Request feature | Required tag |
|---|---|
| no tools | — |
| `tools` present | `tool-use:basic` |
| ≥3 tools, or nested/`anyOf` schemas | `tool-use:reliable` |
| image content block | `vision` |
| `thinking` param | `thinking` |
| est. prompt tokens + `max_tokens` | `ctx:≥N` |
| complexity estimate ≥ threshold (§4.7 Tier B) | `tool-use:reliable` + `coding` |
| session escalated on evidence (§4.7 Tier C) | `tool-use:reliable` |

A candidate passes iff every required tag ∈ its `caps`, its provider is healthy,
a key is available, and context fits. **Failover never silently drops a
required tag** — a fallback candidate missing a tag the original satisfied is
skipped (that is a capability downgrade, not a route change).

**Driver 2 — cost (scalar rank), from the price store.**

```
score = (cost_in × est_prompt_tokens/1M + cost_out × max_tokens/1M) / quality
```

`quality` is a registry-level preference weight (default 1.0): higher values
lower the effective cost. It is a knob, not price data — the price store never
carries it. Seeded in models.yaml; tune freely. (E.g. deepseek quality 10
makes its off-peak rate beat the cheaper flat-rate models while its peak rate
still loses to them.)

Pick the minimum; ties go to the larger context window. Decision + all
runners-up logged with route reason (`forced | cheapest | capability |
failover`).

**Statefulness.** Routing is re-evaluated per request; Claude Code is stateless
against the API. The *only* gateway state is the per-session escalation flag
(Tier C, keyed by `metadata.user_id`) — an evidence-driven filter, not a driver.

### 4.4 Translator (Anthropic Messages ⇄ OpenAI Chat Completions)

The Z.ai, DeepSeek and Kimi legs forward unchanged (Anthropic-native). For
OpenAI-compat providers (OpenRouter and friends):

Request mapping: `system` → system message; tool definitions pass through;
`tool_result` blocks → assistant `tool_calls` message + `role:"tool"` message;
`tool_choice` maps auto/any/required/`{type:"tool",name}`; `stop_sequences`
pass through; `max_tokens` passes through **clamped to backend limits** (Claude
Code injects 8192; strict backends reject >4096 unless streaming);
`cache_control` stripped; `thinking` → provider-specific param where documented
(else the request never reaches this model: models without the `thinking` cap
are filtered out by Driver 1).

Response mapping: assistant `content` → content blocks (text + `tool_calls`);
finish_reason `stop`→`end_turn`, `tool_calls`→`tool_use`, `length`→`max_tokens`;
usage → `prompt_tokens`/`completion_tokens` (OpenAI-compat fields) → Anthropic
`input_tokens`/`output_tokens`.

SSE specifics: buffer partial tool-call JSON until the argument closes before
emitting `input_json_delta` events; emit `message_delta` (stop_reason + usage)
before `message_stop`; propagate client disconnects as upstream aborts.

### 4.5 Key vault, health, failover

- **Key material (M1, shipped 2026-08-28)** — never in config files or logs.
  Keys live in text files under `~/.secrets/`; config references them via
  `key_file` (per model in models.yaml, or per provider in providers.yaml),
  with `key_env` as fallback. Precedence: model `key_file` → provider
  `key_file` → provider `key_env`. `~` expands to `$HOME`, relative paths
  resolve against the config dir. Files are read per request (rotation =
  rewrite the file, no restart); a configured file that is missing/empty
  fails loudly (529 naming the file), never falls back silently.
- **Pools per provider** — `deepseek: [k1, …]`, `zai: [k1, …]`, `kimi: [k1, …]`, `qwen: [k1, …]`.
- **Per-key state** — `healthy | quarantined(until, reason)`. Quarantine on 401
  (revoked), 429 (respect `Retry-After`), 529.
- **Rotation** — round-robin within pool; retry once on quarantine.
- **Fallback chain** — on backend error, re-run the two-driver filter with the
  failed candidate excluded; required-tag invariant holds. Up to
  `max_failovers` re-routes per request (until no candidate qualifies).
  Credit/token-quota exhaustion — a `402`, or a 429 whose body carries money
  wording ("Insufficient Balance", arrears, 余额) — benches the provider
  immediately for `credit_exhaustion_seconds` (no strike counting: one 402
  proves the account is empty). From the second attempt on, a forced route
  (request-body model or pin) falls back to the ranking when its provider is
  benched — ledger reason `forced-failover`; the first attempt still honors
  the pin.
- **Health** — lazy probe (count_tokens or models call) per provider with
  exponential backoff; per-provider concurrency semaphore so a slow/ratelimited
  provider (e.g. deepseek under load) doesn't queue the session.

### 4.6 Ledger

JSONL append per request: `ts`, virtual/model, provider, key *fingerprint*
(never the key), tokens in/out, cost estimate (from price store version),
required tags, route reason, complexity estimate (when Tier B ran), failover
chain, latency. `GET /stats`, `GET /ledger?last=N`, **dry-run mode** (full
decision + ledger entry, no backend call).

### 4.7 Complexity estimation (feeds the capability filter only)

Complexity never ranks models — it raises or lowers the capability bar. Cost
still picks the cheapest model above the bar. Three tiers, all optional beyond
Tier A:

**Tier A — structural signals (always on, free, zero latency).** The decision
table in §4.3: tools, schema complexity, thinking, images, token counts,
history depth. Deterministic, but blind to *semantic* difficulty — "fix this
race condition" is 4 tokens and structurally trivial.

**Tier B — judge-model estimator (opt-in, `complexity.judge: on`).**
1. Take the **delta**: the last user message (+ new tool state) since the
   previous estimate — never the whole history.
2. Send it to the cheapest pool model with a rubric prompt:
   `"Rate 1–5: does this require deep reasoning, debugging, or multi-step
   design? Reply with a single integer."` — ~200–500 tokens, < $0.001 on
   glm-5.3-flash (promo) or deepseek-v4-flash off-peak, 200–500 ms.
3. Cache by (message hash, tool state) so repeated turns don't re-judge.
4. score ≥ 4 → require `tool-use:reliable` + `coding`; score ≤ 2 → cheapest
   tier allowed regardless of other tags' margin.
5. Ledger stores estimate vs outcome for calibration (thresholds live in
   config, not code).

**Tier C — escalation on evidence (default on, no estimation needed).**
- Count per-session failures: N consecutive tool-call errors, empty/looping
  tool_use cycles, repeated re-prompts of the same request.
- On trigger: the session's remaining turns require `tool-use:reliable`
  (escalation flag keyed by `metadata.user_id`, in-memory + ledger-backed).
- This converts misclassification from "wasted work" into "one slow retry" —
  the safety net that makes pre-classification affordable.

**Why tiers:** pre-classification adds latency and cost to *every* turn;
escalation adds cost only when actually needed. A+C on by default satisfies
"always prefer cheaper"; B is the opt-in for users who want pro-active
upgrading.

### 4.8 Classifier requests (auto mode)

Claude Code's auto permission mode sends a classifier request for each
Bash/Write/Edit it must judge: an ordinary `POST /v1/messages` marked
`query_source: "auto_mode"`, no tools. **Classifier calls use the SDK's
NON-streaming `create()` — the request carries no `stream` field and the
client parses a JSON message**, so `AnthropicRequest.Stream` is nullable and
absent means non-streaming (a `= true` default answered SSE to a JSON client
and auto mode died with "Classifier unavailable - blocking for safety").
Stage 1 carries `stop_sequences: ["</block>"]` and a tiny `max_tokens` (64);
stage-2 re-asks carry neither (`max_tokens` 8192). On third-party sessions
the `model` field is the conversation model (or `auto`) — the client cannot
reach a separate classifier endpoint, so the gateway must answer it.

The client's verdict parser is strict and **fails closed** on anything else
("Auto mode could not evaluate this action"). On third-party sessions it
parses BOTH stages with the block parser: exactly one distinct
`<block>yes|no</block>` match in the visible text (thinking sections
stripped), severity tags never consulted; unparseable output retries then
blocks. (First-party severity-scale sites would select `["</severity>"]` in
stage 1 — unreachable through the gateway, but kept working.) Backend
verbatim output violates this constantly — missing closing tags
(`<block>no`), double tags, rambling, verdicts buried in thinking blocks.
Gateway behavior for `query_source: "auto_mode"`:

1. **Routing floor** — unpinned classifier requests require the
   `tool-use:reliable` tier even without tools; concrete `/model` pins are
   honored (forced).
2. **Buffer + sanitize, both response modes** — the backend text is
   buffered (visible text only), never relayed. `ClassifierGuard.CleanVerdict`
   extracts the verdict from the buffered text per the `stop_sequences`
   selector and the gateway re-emits ONE clean tag (` <severity>N</severity>`
   / ` <block>yes|no</block>`), `stop_reason` always `end_turn`. Multiple
   distinct values or no parseable verdict → fail-closed deny
   (` <severity>90</severity>` / ` <block>yes</block>`). The response
   mirrors the request: SSE when `stream: true`, a JSON message otherwise.
   Auto mode degrades to "deny with reason", never to "temporarily
   unavailable".
3. **Per-model thinking policy** (`thinking` in models.yaml, verified live
   against the endpoints) — `always_on` (Z.ai GLM 5.x: `thinking:disabled`
   → 400 error 1210) and `requires_on` (Kimi K2.7/K2.6: → 400) get
   `thinking: {type: enabled, budget_tokens: 1024}` on classifier requests
   (an explicit client budget is respected), and `max_tokens` is raised
   above the budget so stage 1's 64 doesn't end the stream mid-think —
   always-on models think no matter what. `flexible` models (qwen, kimi-k3,
   deepseek — verified accepting `disabled`) pass through untouched; the
   openai wire doesn't map thinking.
4. **Ledger** — classifier entries carry `"classifier": true` for
   cost/quality tracking of the classifier pool.

## 5. Claude Code wiring

```bash
export ANTHROPIC_BASE_URL=http://127.0.0.1:8787   # no trailing slash
export ANTHROPIC_AUTH_TOKEN=local-only-token      # AUTH_TOKEN, not API_KEY
export ANTHROPIC_MODEL=auto
export ANTHROPIC_SMALL_FAST_MODEL=auto            # background tasks stay cheap
```

Set these per session (the wrappers do), not in a `settings.json` `env` block:
there they redirect every Claude Code session to the gateway. Leave `ANTHROPIC_API_KEY`
empty (not unset) so auth falls through to the gateway token. If gateway models
aren't discovered, set `CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1`. MCP tool
search is disabled by default on non-first-party base URLs — expected.

**Forcing:** `/model glm-5.3-flash` pins the session (concrete ids pass
through); `confluente force kimi-k3` pins globally; `confluente force auto`
restores two-driver routing.

## 6. Milestones — phase 1

| # | Milestone | Acceptance |
|---|---|---|
| M0 | **Translator + one provider end-to-end.** Anthropic front + OpenAI-compat translator → DeepSeek (worst-case translation); Z.ai native passthrough (shipped 2026-08-28). Golden-record fixtures | Full Claude Code session (streaming + tools, multi-turn) via gateway on DeepSeek; fixtures green |
| M1 | **Registry + price store + router + forcing.** All three providers registered; `prices update` + TTL; two-driver routing; `/model` pin + `confluente force`; dry-run | `auto` picks cheapest capable provider, observable in ledger; stale-price startup warning fires; forced model pins all turns |
| M2 | **Key vault + failover + ledger.** 3 pools, quarantine/rotation, fallback re-filter, `/stats`, drift reconciliation | Revoked key on one provider → failover to next eligible provider, no client-visible crash; ledger shows per-session cost |
| M3 | **Complexity.** Tier A on, Tier C escalation on, Tier B judge opt-in, calibration report | Complex task (tools + >32K prompt) never lands on `tool-use:basic`; 3 consecutive tool failures escalate the session |

**Phase 2 backlog (deferred):** the local Ollama ≥ 0.14 Anthropic-native leg
shipped 2026-09-22, config-gated (`auth: none`, `auto_eligible: false`,
commented out by default — see `docs/reference/configuration.md#local-models-ollama`).
Still deferred: a llama.cpp leg, local `count_tokens`, abort propagation,
`auto-local` / `auto-cloud` virtuals (today a local model is pin-only, never
an `auto` candidate — the virtuals would let `auto` prefer local capacity
without a full opt-in). Machine prerequisite for a local leg to actually
route anywhere: a running Ollama server with a model pulled (`ollama pull`) —
GPU is not required for a small model but a working NVIDIA driver
(`nvidia-smi`) makes larger local models practical.

## 7. Risks & mitigations

| # | Risk | Mitigation |
|---|---|---|
| 1 | Pricing drift — providers change prices silently; seeded numbers stale by definition | Local store + TTL + `prices update` + OpenRouter cross-check + ledger↔dashboard reconciliation; all seeds are placeholders until refreshed |
| 2 | Capability mislabeling (tools, thinking, max_tokens limits per provider) | Provisional pessimistic caps; M0 fixtures gate tagging; ledger exposes failure patterns per model |
| 3 | Complexity misclassification | Tier C escalation-on-evidence backstop (default on); conservative thresholds; judge opt-in |
| 4 | Judge adds latency/cost to every turn | Delta-only judging + hash cache; skipped when structural signals are decisive |
| 5 | SSE translation edge cases (split tool deltas, usage placement) | Golden fixtures at M0; strict event-order validator |
| 6 | Inaccurate `count_tokens` breaks Claude Code compaction | Native where available (Z.ai), calibrated per-model estimators, ±5% target, drift warnings |
| 7 | Key leakage | 127.0.0.1 bind, 0600 vault, fingerprint-only logging, no auth-header logging |
| 8 | API drift / beta headers | Forward `anthropic-beta:*` to Anthropic-native leg, ignore elsewhere; version-pinned contract tests |
| 9 | Supply chain (LiteLLM 1.82.7/1.82.8 credential-harvesting, Mar 2026) | Build thin: minimal pinned deps with hashes |
| 10 | One provider rate-limited under load (deepseek 429s) | Per-provider concurrency semaphore; 429 quarantine with Retry-After; failover re-filter |

## 8. Build vs reuse

**Build a thin gateway** (~1–2k LOC; **C# / .NET**, targeting `net8.0` —
decided 2026-08-15: typed wire contracts attack the project's top risk
(SSE/translation drift), `dotnet publish` yields a single binary, and any
.NET 8 SDK can build it). The two-driver router + price store *is* the
product; LiteLLM carries
known bugs in this niche (Anthropic/OpenAI request state pollution,
litellm#22249; tool serialization pitfalls with the `ollama/` prefix) and a
recent supply-chain incident — not worth taking as a dependency when the
translation surface is one small table. **Reference:** claude-code-router
(env-var seam), LiteLLM `/v1/messages` (SSE contract), anthropic-proxy (Go
reference), Morph's router API (judge-model pattern).

## 9. Open decisions

1. **Implementation language** — *Resolved 2026-08-15:* **C# / .NET, target
   `net8.0`** (builds with any .NET 8 or newer SDK; deploy
   via `dotnet publish` single file).
2. **Judge estimator default** — off (recommended); Tier A+C on.
3. **`thinking` mapping per provider** — glm-5.3/glm-5.3-flash and kimi-k3
   are always-on thinking models; deepseek-v4-flash/pro expose no thinking
   param → the registry `thinking` cap controls routing: requests with
   `thinking` simply don't route to models lacking it (cap filter).
4. **Price-store source precedence** — provider page vs OpenRouter API vs
   manual override.
5. **Escalation session key** — `metadata.user_id` vs connection identity.
6. **Local build quirks (distribution SDK built from source, .NET 8.0.127):** NuGet signature
   verification has no working CA trust store → restore with
   `DOTNET_NUGET_SIGNATURE_VERIFICATION=false`; SDK RID graph resolves a
   non-existent distro RID for the apphost pack → `<UseAppHost>false</UseAppHost>`
   in the project (we run via `dotnet`, the apphost is never needed).

## 10. Acceptance criteria — phase 1

- [ ] Full Claude Code session through the gateway on each of the three
      providers; streaming byte-shape parity with a direct provider call (M0)
- [x] `auto` routes to the cheapest candidate satisfying derived caps, route
      reason in ledger (M1 — verified 2026-08-15 via dry-run smoke)
- [x] `/model glm-5.3-flash` pins all turns; `confluente force auto` restores
      (M1 — verified 2026-08-15; `/model` pin via request-body model, global
      pin via `.force` file)
- [x] Stale prices (> 7 days) trigger startup warning; `prices update`
      refreshes the store (M1 — verified 2026-08-15, re-verified 2026-08-28
      against the real registry: provider pricing pages are the programmatic
      source — api-docs.deepseek.com/quick_start/pricing,
      docs.z.ai/guides/overview/pricing, platform.kimi.ai/docs/pricing/chat-* —
      with the OpenRouter public API as fallback for `or_slug` models)
- [x] Peak/off-peak price matrices honored: router scores candidates at the
      current UTC time, records the tier (`flat|peak|off-peak`) in the ledger,
      and a passed `promo_until` counts as stale (M1 — unit-tested 2026-08-28
      with deterministic dates; DeepSeek windows 01–04 & 06–10 UTC weekdays)
- [ ] Revoked key on one provider → failover to next eligible provider, no
      client-visible crash (M2)
- [ ] Ledger shows per-session cost estimates; `/stats` aggregates (M2)
- [ ] Tools + >32K prompt never routes to `tool-use:basic`; 3 consecutive tool
      failures escalate the session (M3)

# Context handoff between models — audit and specification

Status: **section 4.6 (ledger fields) implemented**; the rest is proposal. Findings are verified against the code at `a8bd7cb` and
the ledger of 2026-10-12 (214 rows). Only 4.6 is implemented.

## 1. Question

When `auto` routing moves a session from one provider/model to another, the
new model has no memory of the conversation. What does that cost, and does
confluente do anything to reduce it?

## 2. How a handoff works today

Claude Code is **stateless on the wire**: every `/v1/messages` call carries
the full history (system prompt, tools, all messages). The gateway holds no
session state, so a handoff is not a "reload": the new model simply receives
the same full body the old one would have. Correctness is preserved by
construction. The cost is not.

### 2.1 What the code does (verified)

| Concern | Behavior | Where |
|---|---|---|
| Routing memory | **None.** `Router.Route` is a pure function of the request, prices, quarantine state and clock. No last-model, session or affinity input. | `Router.cs:186` |
| Rank | `cost / quality`, priced at the **cache-miss** rate for every candidate. | `Router.cs:259`, `docs/concepts/pricing.md` "Cache-hit rates" |
| Cache-hit prices | Stored (`cache_hit_in`) but deliberately unused by the router. | `PriceStore.cs:22` |
| Failover | Re-runs the full ranking excluding the failed provider; resends the **whole** body. Up to `max_failovers` (4) attempts. | `Program.cs:297-308` |
| Thinking blocks | Stripped from history on the native leg (foreign signatures are rejected); optionally backfilled empty. On the OpenAI leg they travel as `reasoning_content`. | `AnthropicNativeClient.cs:415-465`, `Translator.cs:67-95` |
| `cache_control` | Passed through to Anthropic; per-provider `strip_cache_control` removes it for others. The gateway never adds or relocates breakpoints. | `AnthropicNativeClient.cs:517` |
| Ledger | Records `input_tokens` and cost, but **not** cache read/creation tokens, and nothing identifying a session. | `docs/reference/ledger.md` |

### 2.2 What it costs: measured

Three main-thread handoffs on 2026-10-12, all failovers (claude-* then deepseek-v4-pro abandoned), landing on `glm-5.3-flash`:

| Time (UTC) | From | Cold input tokens | Latency | Cost |
|---|---|---|---|---|
| 08:23 | claude-opus-5 (+deepseek-v4-pro failed) | 201,024 | 20.5 s | $0.0302 |
| 12:37 | claude-sonnet-5 (+deepseek-v4-pro failed) | 92,123 | 13.2 s | $0.0139 |
| 14:36 | claude-opus-5 (+deepseek-v4-pro failed) | 200,499 | 32.6 s | $0.0304 |

Compare the Anthropic rows around them: `input_tokens` 2, because the prefix was
served from cache and the ledger counts only uncached tokens. So a handoff
turns a ~2-token marginal input into a 90k-200k-token cold prefill.

Dollar impact was small only because the landing model is the cheapest
(`$0.15/MTok` miss vs `$0.03` hit: 5x). The same 200k handoff onto
`glm-5.3` ($1.40 vs $0.26) costs $0.28 cold vs $0.052 warm; onto
`deepseek-v4-pro` peak ($1.32 vs $0.044) $0.264 vs $0.009. **Latency is the
larger cost**: 13-33 s to first useful token, every time.

Other observed, and benign: 12:38-12:59 shows ~35 alternations between
`claude-haiku-4-5` and `glm-5.3-flash` with 100-3,600-token inputs. These are
small independent calls, so there is no large prefix to lose.

### 2.3 Verdict

Confluente is **correct but not efficient** across handoffs. It makes no
attempt to preserve provider-side prefix caches or to size the cost of
leaving a warm one. Three structural reasons:

1. **Stateless router.** A near-tie between two providers can flip request
   to request (peak/off-peak boundary, quality weights, quarantine expiry),
   discarding a warm cache each flip.
2. **Cost model ignores cache state.** Staying on the incumbent is priced as
   if it were cold. The real marginal cost of staying is up to 5-30x lower
   than the router believes; the cost of leaving is invisible.
3. **No visibility.** Without cache tokens and a session key in the ledger,
   the loss cannot even be measured; the table above had to be inferred from
   `input_tokens` shape.

Caveat: provider caches are best-effort and TTL-bound (Anthropic ~5 min,
DeepSeek/GLM/Kimi automatic, undocumented lifetimes), and a failover off an
exhausted or erroring provider **must** move regardless. Only *voluntary*
switches are avoidable.

## 3. Goals and non-goals

Goals: (a) never switch voluntarily when the saving is smaller than the
re-prefill penalty; (b) make the penalty measurable; (c) keep the decision
structural.

Non-goals: summarizing or truncating history, or reading prompt content. The
routing invariant (`Router.cs` remarks, spec §4.3: structure only, never
content) stands. Compaction stays the client's job (Claude Code `/compact`).

## 4. Specification

### 4.1 Session key (no content)

Derive `session_key` = truncated SHA-256 of
`auth_fp-or-token-fingerprint + system-prompt hash + first-user-message hash`
(the stable prefix; hashes only, nothing stored but the digest). Reuse the
existing `auth_fp` approach. Classifier requests are excluded.

### 4.2 Affinity table

In-memory `SessionAffinity`: `session_key -> { model, provider, last_ts,
prefix_tokens }`, LRU-capped (e.g. 256 sessions), entries expire after
`affinity_ttl_seconds` (default 300, matching the shortest relevant cache
TTL). Updated on every successful response. Lost on restart: acceptable.

### 4.3 Switch-penalty term in the router

`Route` gains an optional `incumbent` parameter. When the incumbent is a
candidate, ranking uses an effective cost:

```
stay_cost  = rate_in_hit * prefix_tokens + rate_in * (est - prefix_tokens) + out
move_cost  = rate_in_miss * est + out          (any other candidate)
```

using `cache_hit_in` (already in the store) for the incumbent only; every
other candidate stays at the miss rate. A switch happens only if
`move_cost / quality` beats `stay_cost / quality` outright. Add a latency
guard: `switch_min_prefix_tokens` (default 20,000), below which affinity is
ignored because the cold prefill is cheap in time and money.

Hard rules, unchanged: forced routes bypass affinity; capability, context,
quarantine and provider-exclusion filters run **before** affinity, so the
incumbent never survives if it is unhealthy, over context, or lacks a
required capability. Failover continues to leave the incumbent.

New config (gateway.yaml): `affinity: on|off` (default `off` until measured),
`affinity_ttl_seconds`, `switch_min_prefix_tokens`.

### 4.4 Make failover landing choose by prefill, not just rate

On failover with a large prefix (`est >= switch_min_prefix_tokens`), among
surviving candidates prefer one that already served this `session_key`
within TTL (still warm), then fall back to the cost ranking. Cheap, and it
would have helped when a session bounces between two backups.

### 4.5 Cache-preserving request shaping

- Keep the request prefix **byte-stable** per provider: do not reorder tools,
  fields or whitespace between calls (provider caches key on exact prefix).
  Add a golden test that two serializations of the same request are
  identical.
- For `anthropic`-wire providers that honor it, keep `cache_control` (the
  default); do not strip unless the provider rejects it.
- OpenAI-wire providers with automatic caching (DeepSeek, GLM, Kimi): nothing
  to add; stability of 4.5 bullet 1 is the whole game.

### 4.6 Observability

**Implemented.** Additive nullable fields, so `schema` stays 1 (a bump is only for a field changing meaning): add `cache_read_tokens`,
`cache_write_tokens` (from Anthropic usage and OpenAI
`prompt_tokens_details.cached_tokens` / DeepSeek
`prompt_cache_hit_tokens`), `session` (4.1 digest, 8 hex), and
`switched_from` (previous model of the session, null if none). Derived
metrics: voluntary vs forced switch
rate, cold tokens re-prefilled, and `cost_actual` of switch requests minus the
counterfactual stay cost. `cost_actual` should price cache reads at
`cache_hit_in` once measured, fixing today's overestimate.

### 4.7 Docs to update on implementation

`docs/concepts/routing.md` (new "Affinity" section; the "structure, never
content" box still holds), `docs/concepts/pricing.md` (replace the "Cache-hit
rates" paragraph), `docs/reference/configuration.md`,
`docs/reference/ledger.md`.

## 5. Rollout and test plan

1. Ship 4.6 first (measure only). Run a week; confirm the baseline switch
   rate and cold-token volume.
2. Ship 4.1-4.3 behind `affinity: off`; unit tests in `RouterTests`:
   incumbent kept when saving < penalty, left when saving > penalty, left when
   unhealthy/over-context/missing capability, ignored below
   `switch_min_prefix_tokens`, bypassed by forced routes.
3. Replay the 2026-10-12 ledger through the router offline to estimate
   avoided cold tokens before enabling.
4. Enable `affinity: on` and compare cold tokens per day.

## 6. Open questions

- Does each provider's automatic cache survive across the gateway's
  connections (same API key, same prefix)? Probe with two identical calls
  and read the cached-token field, per provider, before trusting `cache_hit_in`.
- Z.ai/Kimi cache TTLs are undocumented; measure, then set per-provider
  `affinity_ttl_seconds`.
- Should the gateway warn the client (response header) when a voluntary
  switch is about to re-prefill > N tokens? Probably not: the client cannot
  act on it mid-turn.
- Subscription quota exhaustion is the dominant forced switch today
  (all three events failed over off `claude-*` first, cause not recorded in the ledger; check `incidents-*.jsonl` to confirm quota vs error). Better quota prediction (`subscription_quota_limit: 50`
  is a soft estimate) would reduce forced mid-session switches more than any
  cache work; worth a separate look.

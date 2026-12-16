# Organized mode — role-based delegation (draft spec)

Status: **draft for discussion**, 2026-11-22; Colibri added 2026-12-06 and
probed 2026-12-16 (section 6.6). Roles are not implemented; the same split works
today through forced routes (6.2, 6.6).
This document is an addendum to `spec.md`; section 12 lists the edits `spec.md`
needs before any code lands (CONTRIBUTING invariant: routing changes go through
the spec first).

## 1. Purpose

Run a Claude Code session where the difficult work (planning, design, debugging,
review) goes to a strong model (Claude on subscription, kimi-k3, deepseek pro)
and the mechanical code writing goes to a cheap or local model (Ollama with a
qwen coder, or a Colibri engine), without the user switching models by hand.

Two local runtimes are in scope: **Ollama** and **Colibri** (`coli serve`).
The design treats them alike: each is a provider on loopback with `$0` models.
Nothing in the router knows which runtime a model runs on.

**Goals**

- The planner/implementer split costs the user no per-request action.
- A local model is used when it is registered, healthy and able to serve the
  request; otherwise the request goes to a cloud model, visibly.
- The ledger shows what each role cost, so the mode can be judged on numbers.

**Non-goals**

- The gateway does not decide what is "difficult". It never reads prompt content.
- The gateway does not orchestrate agents, hold plans, or manage file locks.
- No new routing driver. Capabilities, then cost, stay the only two.

## 2. Background

### 2.1 Why the gateway cannot classify difficulty

"Is this request hard?" is a judgment about prompt content. Capability
derivation reads request structure only, and the router has exactly two
drivers. The signal therefore has to arrive from the client as structure.

Note: `spec.md` §4.7 Tier B (judge-model estimator) describes an opt-in content
classifier. It is not implemented and conflicts with the structure-only
invariant in CONTRIBUTING.md. Organized mode does not depend on it; the
conflict should be resolved separately (section 13, decision 7).

### 2.2 Prior art

Two projects were reviewed on 2026-11-22. Both are client-side orchestrators,
not gateways, and both declare the model per role instead of inferring it.

| Project | Shape | What it does | Relevant idea |
|---|---|---|---|
| [nexmesh](https://github.com/nextime/nexmesh) | Rust hub + node daemons driving agent CLIs | Team of CLIs with shared log, memory, plan, file locks. Model set per CLI descriptor. No tiering, no Ollama handling. | Roles belong to agents; the model is a declared property of the agent. |
| [Gestalt](https://dyne.org/gestalt) | Codex plugins and skills | Director (read-only supervisor) plus executor (the only code writer, fresh per milestone). The plan names model and effort per milestone. | Single writer; fresh short-context executor; the planner chooses the worker tier per task. |

The review covered the READMEs and part of the nexmesh guide. Gestalt's
model-policy reference was not read.

Conclusion: orchestration belongs in the client. Claude Code already has it
(main loop plus subagents with a `model:` field). The gateway's part is mapping
a declared role to a set of backends, and handling availability, context fit
and cost accounting, which neither project covers.

## 3. Design overview

A **role** is a virtual model id (for example `confluente-plan`,
`confluente-impl`) that names a pool of registered models. A request whose
`model` field equals a role id is routed with the normal two drivers, with the
candidate set restricted to that pool.

```
Claude Code main loop        model: confluente-plan  ─┐
  └─ subagent "implementer"  model: confluente-impl  ─┤
                                                      ▼
                         Router: role → pool → caps filter → cost rank
                                                      │
               plan pool: claude-*, kimi-k3, deepseek-pro
               impl pool: ollama-coder, colibri-*, <cloud coder>, <cloud coder>
```

Properties:

- The role is read from the `model` field: structure, not content.
- The pool is a pre-filter of the same kind as `auto_eligible`, `disabled` and
  quarantine. Inside it, capabilities filter and cost ranks, unchanged.
- "Local first" needs no preference mechanism. A local model is priced at $0,
  so cost ranking picks it whenever it survives the filters; when it is
  filtered out (context, caps, quarantine) the next cheapest pool member wins.
- "Strong first" on the planner side works the same way. Subscription models
  rank at zero cost while quota lasts, then the cheapest remaining pool member
  takes over.
- Roles are inert unless requested. There is no global mode switch; sessions
  using `auto` or concrete ids behave exactly as today.

## 4. Configuration

New optional top-level `roles:` map. Location is open (section 13, decision 1);
the sketch assumes `models.yaml` siblings in a new `roles.yaml`.

```yaml
# roles.yaml
confluente-plan:
  models: [claude-fable-5-2, claude-opus-5-5, kimi-k3, deepseek-v4-pro]
  on_exhausted: error        # 529 with diagnostic; never a silent downgrade

confluente-impl:
  models: [ollama-coder, colibri-qwen3-coder, qwen-coder-plus, deepseek-v4-flash]
  on_exhausted: auto         # fall back to normal auto routing, recorded
  waive: [thinking]          # see 6.3
```

| Field | Type | Default | Meaning |
|---|---|---|---|
| `models` | list of model ids | required unless `min_quality` set | Explicit pool. |
| `min_quality` | number | unset | Alternative or additional pool rule: every enabled model with `quality >=` this value. Combined with `models` as a union. |
| `on_exhausted` | `error` \| `auto` | `error` | What happens when no pool member survives the filters. |
| `waive` | list of cap tags | empty | Capability requirements the role drops, with the matching request field stripped before dispatch. Only `thinking` is allowed in phase 1. |

Model ids in the sketch are placeholders; use the ids in `config/models.yaml`.

**Validation at startup (fail fast, name the file):**

- A role id must not equal any model id, nor `auto`.
- Every id in `models` must exist in `models.yaml`. A `disabled` model is
  allowed and simply never survives.
- An empty resolved pool is an error.
- `waive` accepts only the allowed tags.

**`auto_eligible` and pools.** Listing a model in `models` is an explicit
opt-in, so pool membership ignores `auto_eligible`. This lets a local model
stay `auto_eligible: false` (it never wins plain `auto`) and still serve the
implementer role. A model admitted only through `min_quality` still requires
`auto_eligible: true`.

## 5. Routing semantics

Changes are confined to `Router.Route` (`src/Confluente/Router.cs`).

### 5.1 Precedence

1. Global pin (`.force`, non-`auto` `default_model`), when set. See decision 2.
2. Request `model` equals a registered model id → `forced` (unchanged).
3. Request `model` equals a role id → role routing (new).
4. Anything else → `auto` two-driver routing (unchanged).

Today the request-body model is checked before the global pin. Step 1 only
reorders the pin relative to role ids, not relative to concrete ids: a concrete
id in the request still beats the pin as it does now.

### 5.2 Role routing

Same pipeline as `auto`, with two differences:

- The candidate source is the role's pool instead of all `auto_eligible`
  models.
- `Capabilities.Derive` output has the role's `waive` tags removed.

Everything else applies unchanged: `disabled`, context fit
(`context >= est prompt + max_tokens`), required caps, provider present,
quarantine and failure exclusions, the subscription quota filters, price
tiers, `quality` weighting, tie-breaks, session affinity.

### 5.3 Exhaustion

When no pool member survives:

- `on_exhausted: error` → no route; the client gets the existing 529 with a
  diagnostic naming the role, the derived requirements and the needed context.
- `on_exhausted: auto` → route again as plain `auto`. The ledger records the
  role and a distinct reason (section 8), and an incident row is written.

### 5.4 Failover

A failover re-route stays inside the role's pool with the failed provider
excluded, up to `max_failovers`. When the pool is exhausted mid-request,
`on_exhausted` applies. A fallback never drops a required capability
(`spec.md` §4.3); waived tags are not required to begin with.

### 5.5 Classifier requests

`query_source: "auto_mode"` requests keep their `tool-use:reliable` floor and
the buffered-verdict path. Decision 3 covers whether a classifier request that
names a role id honours the pool or ignores it. Recommended: ignore the role
and route as an unpinned classifier request, since a verdict from a small local
model fails closed and blocks the user.

### 5.6 Session affinity

No change. The session key hashes credential, system prompt and first message,
so a subagent is its own session and warmth never crosses roles. Warm pricing
applies only to candidates inside the pool.

## 6. Local model reality check

This section decides whether the mode is useful on the current hardware. The
facts below come from `config/models.yaml` and `config/providers.yaml`.

### 6.1 Current local entries

| Model | Context | Caps | Consequence |
|---|---|---|---|
| `ollama-coder` (qwen2.5-coder:7b, 8k) | 8192 | none | Filtered out of every request that carries tools. |
| `ollama-qwen3` (qwen3:8b) | 4096 | `tool-use:basic`, `thinking` | Tool calls work, but 4096 tokens cannot hold a Claude Code prompt. |

A Claude Code subagent that edits files sends tool definitions, so its requests
require at least `tool-use:basic`, and `tool-use:reliable` at three or more
tools. As configured, **neither local model can serve an implementer subagent**.
With the design above the pool's cloud tail would take every implementer
request. That is correct behaviour, but it means zero local usage.

### 6.2 Ways forward (to be measured, milestone M0)

1. **Grant `ollama-coder` a tool cap.** The `ollama` provider already has
   `inline_tool_calls: true`, which converts the model's plain-text tool call
   into a real `tool_use` block. If that holds up under an implementer agent
   limited to one or two tools, `tool-use:basic` can be added to its caps.
   Needs a live probe; the cap comment in `models.yaml` must record the result.
2. **Slim implementer agent.** At most two tools (keeps the requirement at
   `tool-use:basic`), short system prompt, one milestone per invocation.
   Measure the real prompt size of such a subagent request against 8192.
3. **Larger local context.** A bigger `num_ctx` tag spills to CPU on the 6 GB
   card (12k spills 9%, 32k 21% and halves generation speed). Hardware limit.
4. **Tool-less code generation.** The implementer returns code as text and the
   planner applies it. Rejected as a default: the strong model re-emits the
   code as output tokens, which is the cost the mode exists to avoid.

**Probe results, 2026-11-22** (`qwen2.5-coder:7b-8k`, two tools `Write` and
`Bash`, short system prompt, about 230 to 450 input tokens):

- Single-step instructions: 5 of 5 answered with one well-formed inline call
  naming the right tool; a plain question got a plain answer.
- Multi-turn: after a successful `tool_result` it issued the next call, after
  the last one it stopped; after an error result it rewrote the file.
- Multi-step instructions: it emits every step in one text block (newline
  separated objects, fenced objects, sometimes trailing prose). The converter
  handled only a single object, and the streaming path emitted `message_start`
  after the content blocks. Both are fixed in `AnthropicNativeClient.cs`.
- Because it plans all steps up front, later calls do not see earlier results
  (it wrote a `DONE` file unprompted in 3 of 6 multi-step runs). An implementer
  prompt should ask for one step per turn.

**Real subagent request, 2026-11-22** (Claude Code 2.1.330, agent with
`tools: Write, Bash`, captured with a local mock upstream and replayed through
the gateway):

| Fact | Value | Consequence |
|---|---|---|
| Prompt size | about 2020 tokens (system 2.1k chars, tools 4.6k chars) | Fits 8192 with room. |
| Tools | 2 | Requires `tool-use:basic` only. |
| Forced onto `ollama-coder` | correct `tool_use`, 2 s warm, 100% GPU | The local model can serve it. |
| `model: ollama-coder` in the agent file | sent verbatim as the request model | Direct ids work (variant B); the route is `forced` today, no role needed. |
| `model: haiku` | sent as `claude-haiku-5-5` | Not registered, so it routes as `auto`. |
| `thinking` | `{type: adaptive}` on every request | `auto` and role routing require the `thinking` cap; `ollama-coder` is filtered. `waive: [thinking]` is needed. |
| `max_tokens` | 32000 with a custom model id, 128000 with a Claude id | `context >= prompt + max_tokens` rejects every small model. See below. |

**New requirement: output ceiling.** The admission rule adds the client's full
`max_tokens` to the prompt, and Claude Code asks for 32000 or more. A model
with an 8192 window can never pass, whatever the prompt size. Role routing
needs a per-model `max_output` in `models.yaml`: the fit check and the cost
estimate use `min(max_tokens, max_output)`, and the same clamp is applied to
the outgoing request. This is a change to the capability filter and goes
through `spec.md` §4.3.

Until roles, `waive` and `max_output` exist, the working setup is a forced
route: the implementer agent names `ollama-coder` (or `ollama-qwen3`) as its
model. A forced route bypasses the filters, and a failed local provider falls
over to the ranked candidates (`forced-failover`).

Config changed on the same date: `ollama-coder` gained `tool-use:basic`;
`ollama-qwen3` moved to an 8192 tag (80% GPU, 25 tok/s against 84% and 29 at
4096). Still unmeasured: behaviour at three or more tools.

If M0 shows the local model cannot serve a slim implementer agent, the mode
still has value as "strong planner, cheap cloud coder", and the local model
joins the pool when hardware allows. The design does not change.

### 6.3 Thinking on implementer requests

When the session has thinking enabled, subagent requests may carry `thinking`
too, which requires the `thinking` cap and filters out a coder model without
it. `waive: [thinking]` lets a role drop that requirement; the gateway then
strips the `thinking` field before dispatch. This is an explicit operator
choice per role. `vision` and the tool-use tags cannot be waived, because
dropping them changes what the request can do.

Whether Claude Code actually sends `thinking` on subagent requests under a
custom model id is to be verified in M0.

### 6.4 Availability

No health probe in phase 1. Existing mechanisms cover it, for Ollama and
Colibri alike (Colibri specifics in 6.6):

- Ollama stopped → connection refused → provider strike → failover inside the
  pool within the same request. After `provider_failure_limit` strikes the
  provider is quarantined for `provider_quarantine_seconds`.
- Model not pulled → upstream error → same path.

The cost is one fast failed attempt per request until quarantine trips.

### 6.5 Concurrency

One local GPU serves requests serially. Several parallel implementer subagents
queue inside Ollama. Spilling the overflow to a cloud model would be routing on
load, which is a third driver and is out of scope (decision 6).

Colibri behaves differently here: its own queue is bounded and answers 429
when full, which the gateway's existing failure handling turns into a failover
(6.6, decision 9).

### 6.6 Colibri

Colibri (`colibri` 2.3.0, packaged locally as an RPM) runs large Mixture-of-Experts models on CPU, optionally
with a Vulkan GPU, streaming experts from disk. Its launcher `coli serve`
exposes an OpenAI-compatible API and an Anthropic Messages API on the same
port (default `127.0.0.1:8000`).

**Live results, 2026-12-16** (colibri 2.4.0, `qwen3-coder-q3` =
Qwen3-Coder-30B-A3B Q3, `COLI_VULKAN=1 coli serve --ctx 32768 --ram 12`, RTX
3060 6 GB). A CPU-heavy build was running at the same time, so the timings are
pessimistic.

| Check | Result |
|---|---|
| Claude planner (subscription) delegating to an `implementer` subagent with `model: colibri-coder` | Works. Planner turns went to `claude-sonnet-5`, all ten subagent turns to Colibri; files correct, tests pass. 5 min 16 s, part of it spent on Bash calls the test's own permission list refused. |
| Implementer agent alone (two files, run the test) | Works. 4 turns, 139 s, 2000 to 2700 prompt tokens. |
| Tool calls, 2 and 5 simple tools | 9 of 9 correct through the gateway. Directly from Colibri 9 of 11 came back as text (see below). |
| Plain question with tools present | Answered `2+2` with a Bash call: over-eager, harmless for an implementer. |
| Speed | About 4 to 9 tok/s generation. First subagent turn 80 to 92 s, later turns 7 to 42 s. |
| CPU only (no `COLI_VULKAN=1`) | 85 to 130 s for a 400-token prompt. Not usable. |
| Server stopped | Connection refused, failover in the same request. |
| Five parallel requests, `--max-queue 2` | Three served in turn, two got 429 and failed over to `ollama-coder`. |
| `auto` with one or two tools and no `thinking` | Picks Colibri over `ollama-coder` (larger context wins the `$0` tie). |
| `auto` with the real Claude Code shape (`thinking: adaptive`) or three or more tools | Colibri filtered: no `thinking` and no `tool-use:reliable` cap. `waive` is needed, as for `ollama-coder`. |

**What Colibri gives the mode that Ollama on this machine does not.** It is
bounded by RAM and disk speed, not by the 6 GB card, so it can run a 30B-class
coder (`qwen3-coder`, Qwen3-Coder-30B-A3B) or a general model with thinking
and tools (`qwen36-35b`, Qwen3.6-35B-A3B) with a context far above 8192. The
price is speed: roughly a fifth of `ollama-coder` on this machine.

**Integration is configuration only.** No gateway code names Ollama, and none
needs to name Colibri:

```yaml
# providers.yaml
colibri:
  api_base: http://127.0.0.1:8000   # anthropic leg appends /v1/messages
  wire: anthropic
  auth: none                        # or key_env: COLI_API_KEY, see below
  inline_tool_calls: true           # Qwen3-Coder drops its opening tag

# models.yaml
- id: colibri-coder
  provider: colibri
  upstream: qwen3-coder-30b-a3b-colibri   # the id /v1/models reports
  context: 32768                    # the --ctx the server runs with
  caps: [tool-use:basic]
  auto_eligible: false              # pool member only, never plain auto
```

| Server behaviour (from source) | Consequence for the gateway |
|---|---|
| `/v1/messages`, `/v1/messages/count_tokens`, Anthropic SSE with keepalive events, Anthropic error envelope | `wire: anthropic` leg, relayed near-verbatim. |
| One model per `coli serve` process; a request naming any other `model` gets 404 `model_not_found` | `upstream:` must equal the served id. Two Colibri models means two ports and two provider blocks. |
| Tool calls are parsed server-side per model family. Qwen3-Coder usually omits the opening `<tool_call>` but keeps the closing one; Colibri recovers a call only when both are missing and no prose precedes it | The call arrives as text with `end_turn` and no tool runs. `inline_tool_calls: true` is **required**; since 2026-12-16 it also converts this tagged form (`NativeRelay.MatchFunctionTagCalls`). Worth reporting upstream. |
| `tool_choice` `auto`, `any`, `none`, `tool` are translated | `strip_tool_choice: false`. `auto` verified live. |
| `thinking.type` `enabled`, `disabled`, `adaptive` accepted. `adaptive` means the family default; families without a thinking mode (Qwen3-Coder) ignore it silently | A Colibri model never rejects Claude Code's `thinking: adaptive`. The gateway's own cap filter still requires the `thinking` tag, so a coder model without it needs `waive: [thinking]` like `ollama-coder`. A thinking-capable family (Qwen3.6) can carry the tag and needs no waiver. |
| Thinking blocks come back with the fixed signature `colibri-local` | Not exercised: Qwen3-Coder has no thinking mode. To probe with Qwen3.6. |
| `max_tokens` is required, and is lowered to the server ceiling instead of rejected | The wire clamp of `max_output` is not needed for Colibri. The admission-side clamp (`min(max_tokens, max_output)` in the fit check) still is. |
| A prompt over the engine context: a streaming request gets HTTP 200 and an SSE `error` event (`invalid_request_error`) | The gateway sees a success, so there is no failover and no incident. `context` in `models.yaml` must not exceed the server's `--ctx`, so the filter rejects the request before dispatch (verified for `auto`). A forced route skips the filter and passes the error to the client. |
| `top_k` gets 400 | Claude Code does not send it; other clients would hit a terminal error. To probe whether a strip flag is worth adding. |
| `cache_control`, `metadata`, `context_management`, `output_config` | Ignored; verified live. No strip flag needed. |
| Queue: one inference slot by default (`--kv-slots`), 8 waiting (`--max-queue`), 300 s wait (`--queue-timeout`); overflow and timeout answer 429 with `Retry-After: 1` | See concurrency below. |
| `/health` answers 503 `engine_down` or `restarting` while the HTTP side is up | A stopped or reloading engine is a non-400 error: strike, failover in the pool. |
| Loopback bind by default; a non-loopback bind is refused without `COLI_API_KEY`; with a key, `Authorization: Bearer` and `x-api-key` are both accepted | Default setup is `auth: none`. With a key, `key_env: COLI_API_KEY` works, since the anthropic leg sends a bearer. The key follows the existing rules: never logged, fingerprint only. |

**Concurrency (differs from Ollama).** When Colibri's queue is full or a
request waits past the timeout, it answers 429 with `Retry-After: 1`. Verified
live: the gateway benches that model for one second and re-routes the request
to the next candidate, usually a paid cloud coder. That is failure handling,
not a third driver, and it needs no new code. A burst of parallel
implementer subagents therefore spends money. A queued request gets no bytes
at all until it is admitted, so the 300 s default wait is five silent minutes;
start the server with a lower `--queue-timeout` (60 was used here).

**Latency.** Once a request is admitted, Colibri streams a ping about every
10 s during the prefill. The gateway relays pings and `message_start` live
even while `inline_tool_calls` buffers the answer. Claude Code waited through
92 s turns without trouble. Background haiku calls must not land on Colibri
(variant A in section 7 would send them there; use variant B).

**Sharing the GPU with Ollama.** Colibri's Vulkan tier takes about 5.3 of the
6 GB. With it loaded, an `ollama-coder` request that failed over took about
60 s instead of 2. On this machine run one local runtime at a time.

**Lifecycle.** The gateway does not start, stop or install Colibri, exactly as
with Ollama. `coli start`, `coli stop` and `coli status` are the operator's
tools. Weights are not in the package; `coli setup` downloads them after
asking. Confluente never calls `coli mcp`, whose install tool downloads
without asking.

**Packaging.** Until `colibri` is in the official repositories the Confluente
RPM must not name it in `Requires` or `Recommends`. A later `Suggests:
colibri` is harmless. The shipped `providers.yaml` and `models.yaml` carry
Colibri entries commented out, like the Ollama ones.

**Licences.** The package is Apache-2.0 AND MIT. Each model's weights carry
their own licence, to be checked per model before its entry ships as a
sample (the two Ollama models were checked on 2026-11-22).

**Planner pool.** A thinking-capable Colibri model could be listed in a
planner pool as the last, free member. It is not recommended as a default:
the planner is the role where quality and latency matter most. Nothing in the
design prevents it; it is the operator's list.

**Still to probe:** speed on an idle machine; three or more tools with nested
schemas (before granting `tool-use:reliable`); thinking blocks and their
signature with Qwen3.6.

## 7. Client wiring (Claude Code)

To be verified in M0 against the current Claude Code release, in particular
whether subagent `model:` accepts an arbitrary gateway id or only tier aliases.

**Variant A, tier aliases (safe if only aliases are accepted):**

```bash
export ANTHROPIC_MODEL=confluente-plan
export ANTHROPIC_DEFAULT_OPUS_MODEL=confluente-plan
export ANTHROPIC_DEFAULT_SONNET_MODEL=confluente-plan
export ANTHROPIC_DEFAULT_HAIKU_MODEL=confluente-impl
```

The implementer agent then declares `model: haiku`. Side effect: Claude Code's
own background haiku calls (titles, summaries) also go to the implementer
pool. They are small and mostly tool-less, so the local model can take them.

**Variant B, direct ids (if accepted):** the agent declares
`model: confluente-impl`, and background calls keep `auto`.

**Sample agents shipped in `docs/`:**

- `implementer`: writes code for one milestone from an explicit instruction.
  Minimal tool list, short prompt, no planning.
- Optional `planner` guidance for the main loop: read and decide, delegate
  every edit, review the returned diff. This follows Gestalt's single-writer
  rule and keeps strong-model output tokens low.

A third role (for example `confluente-impl-strong`, cloud coders only) lets the
planner send a hard implementation to a better worker by choosing a different
agent, with no gateway logic.

## 8. Observability

**Ledger (`requests.jsonl`).** One new nullable field, `role`, holding the role
id the request named. `reason` keeps its existing values for the decision
inside the pool (`cheapest`, `affinity`, `forced-failover` does not apply), and
gains `role-exhausted` for a request that fell back to `auto` under
`on_exhausted: auto`. The change is additive; follow the schema-version policy
in `Ledger.cs`.

**Incidents.** One row when a role pool is exhausted, naming the role and the
diagnostic, whether the outcome was a 529 or an `auto` fallback.

**`/v1/models`.** Role ids are listed so Claude Code's gateway model discovery
and `/model` can see them.

**`dry_run`.** Returns the role, the resolved pool, the survivors and the
winner, so a pool can be checked with curl and no key.

**Logs.** Role id as a `(name, value)` field on the request event.

## 9. Security and invariants

- Structure-only derivation holds: the role is the `model` field.
- Two drivers hold: the pool is a pre-filter, `waive` lowers a requirement by
  explicit operator config, and nothing ranks except cost.
- No key material is involved. Role config holds model ids only.
- No bind or auth change.
- `waive` rewrites the outgoing request. It is limited to `thinking`, is off by
  default, and the strip is covered by a wire test.

## 10. Tests

- `RouterTests`: role picks the cheapest pool member; a model outside the pool
  never wins even when cheaper; local $0 member wins when it fits; local member
  filtered by context, by caps, by quarantine → next pool member; pool ignores
  `auto_eligible` for listed models; `min_quality` pool; `waive` removes the
  requirement; exhaustion with `error` and with `auto`; failover stays in the
  pool; global pin precedence; classifier request naming a role; affinity
  inside a pool.
- Config tests: each validation error in section 4.
- Wire test: `thinking` stripped when waived, untouched otherwise.
- Ledger test: `role` written, absent when no role was named.
- Smoke: `tools/mock-upstream.py` as the local leg, including a refused
  connection to exercise in-pool failover.

## 11. Milestones

| # | Content | Exit condition |
|---|---|---|
| M0c | Colibri probes of 6.6. | **Done 2026-12-16**, except the "still to probe" list in 6.6. |
| M0 | Measurements, no code: implementer subagent prompt size and tool count; `ollama-coder` tool calls through `inline_tool_calls`; whether subagent requests carry `thinking`; which `model:` values Claude Code accepts. | Section 6 and 7 open points answered; go/no-go on local usage. |
| M1 | `spec.md` edits (section 12). | Spec merged. |
| M2 | Config schema, validation, `Router.Route` role path, exhaustion, tests. | `RouterTests` green; `dry_run` shows role decisions. |
| M3 | Ledger `role`, incidents, `/v1/models`, logs. | A real session's ledger splits cost by role. |
| M4 | `waive: [thinking]` with the request strip. | Wire test green; skipped if M0 shows it is not needed. |
| M5 | Docs: `docs/concepts/routing.md`, configuration reference, a new organized-mode guide with sample agents, README mention. | `mkdocs build --strict` passes. |

## 12. Required `spec.md` edits

- §4.2: `roles` config block.
- §4.3: role ids in the precedence list; the pool as a pre-filter; statement
  that roles add no driver; new ledger reason.
- §4.6: `role` field.
- §4.8: classifier behaviour for role ids.
- §5: organized-mode wiring.
- §7: risks from section 14.

## 13. Open decisions

1. **Config location.** New `roles.yaml` (recommended: keeps `models.yaml` a
   pure registry) or a `roles:` block in `gateway.yaml`.
2. **Global pin vs role.** Pin wins (recommended: `confluente force X` stays an
   operator override for everything) or role wins, matching how a concrete
   request id beats the pin today.
3. **Classifier requests naming a role.** Ignore the role (recommended) or
   honour the pool with the reliable floor.
4. **Default `on_exhausted`.** `error` (recommended, no silent downgrade) with
   the sample config setting `auto` for the implementer role.
5. **Planner pool rule.** Explicit list, `min_quality`, or both. Both are
   specified; the sample config uses an explicit list.
6. **Local concurrency.** Leave queueing to Ollama (recommended) or add a
   per-provider concurrency cap that returns 429. Spill-to-cloud needs its own
   spec change.
7. **`spec.md` §4.7 Tier B.** Remove or mark as rejected, given the
   structure-only invariant.
8. **Feature name.** "Organized mode", "roles", or other; role id prefix
   `confluente-`.
9. **Colibri overflow.** Accept that a full Colibri queue fails over to a paid
   pool member (recommended: no new code, visible in incidents), or raise
   `--max-queue` and wait. Measured: the model is benched for one second only.
10. **Local order.** With Ollama and Colibri both in a pool, both cost `$0`.
    The existing tie-break is warm cache first, then the larger context
    window (`Router.cs`), so a Colibri model with a large context wins over
    `ollama-coder` whenever both survive, even if it is much slower. Options:
    accept it; list only one local model per role (recommended: M0c measured
    Colibri at roughly a fifth of Ollama's speed, and they compete for the GPU); or let pool order break cost ties, which changes the
    ranking rule and goes through `spec.md` §4.3 first.

## 14. Risks

| Risk | Mitigation |
|---|---|
| Local model writes poor code and the planner spends strong tokens fixing it, raising total cost. | Ledger `role` field makes the cost comparable; `confluente-impl-strong` role as an escape hatch. |
| Local model never qualifies (caps, context), so the mode silently equals "cloud coder". | `dry_run` and the ledger show the winner; M0 measures before any code. |
| Background haiku calls land on a slow local model and delay the UI (variant A). | Variant B, or leave the haiku alias on `auto`. |
| `waive: [thinking]` changes model behaviour unexpectedly. | Off by default, single allowed tag, wire test. |
| Colibri is too slow for interactive subagents, or its long queue wait stalls the session. | M0c measures before it is listed in a sample pool; `--queue-timeout` lowered; forced route stays available. |
| `context` in `models.yaml` drifts from the `--ctx` the server runs with, giving errors inside a 200 stream that nothing fails over. | Documented in the guide; `/health` reports the real value. |
| Role ids collide with future real model ids. | `confluente-` prefix; startup validation. |
| Users expect the gateway to judge difficulty. | Docs state that the client declares the role. |

## 15. Acceptance criteria

1. With roles configured, a request for `confluente-impl` never routes outside
   the pool unless `on_exhausted: auto` applies, and that case is visible in
   the ledger and incidents.
2. With Ollama or Colibri stopped, an implementer request completes on the
   next pool member within the same request. The same holds when Colibri
   answers 429 for a full queue.
3. Requests for `auto` and concrete model ids route exactly as before; existing
   `RouterTests` pass unmodified.
4. A classifier request never receives a verdict from a model without
   `tool-use:reliable`.
5. The ledger attributes cost to a role for every role-routed request.
6. `dry_run` reports the role decision with no key and no upstream call.
7. A Colibri model is added with configuration only: no gateway code names the
   runtime.

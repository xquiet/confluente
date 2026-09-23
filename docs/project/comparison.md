# Confluente compared to other gateways

Which *client* can talk to Confluente is a separate question from which
*rival* exists — see [Clients other than Claude Code](clients.md) for the
agent-client compatibility matrix.

Facts in this page were checked against primary sources (official docs,
GitHub, PyPI) on **2026-09-09**. Claims that could not be verified are marked
*(unverified)*. Tools move fast — re-check before relying on a specific
feature.

## The short answer

Confluente overlaps with several tools on one axis only: *all of them can sit
between Claude Code and multiple LLM providers*. They differ on what they
optimize. Confluente is a **single-user, local, cost-minimizing model
selector**; the others are either **team gateways** (keys, budgets, quotas,
observability) or **hosted aggregators**. No surveyed tool routes the way
Confluente does — per request, across *models*, on exactly two drivers
(capability derived from request structure, then price in force right now).

| | Confluente | claude-code-router | LiteLLM | new-api | Bifrost | Portkey | OpenRouter | Cloudflare AI Gateway |
|---|---|---|---|---|---|---|---|---|
| Runs | local, loopback | local | self-host / cloud | self-host | self-host | SaaS + OSS gateway | SaaS only | SaaS edge |
| Tenancy | single user | single user | multi-tenant | multi-tenant | multi-tenant | multi-tenant | hosted account | hosted account |
| Picks the **model** per request | yes — capability filter + cheapest-now | no — config rules and per-task roles | no — strategy across deployments of a model group | no — weighted-random channels | no — load balancing / failover | no — fallback / loadbalance configs | no — provider choice per model | no — fallback list |
| Price-aware | per request, peak/off-peak matrix, promo expiry | per-request cost *logged*, not routed on | `cost-based-routing` strategy (built-in price map) | quota billing, not routing | no | user-level cost tracking | default LB weighted by price *(same model, across providers)* | cost analytics |
| Claude Code via `/v1/messages` | native (it is the product) | core use case | official | yes (cross-converts) | `/anthropic` drop-in; `/v1/messages` undocumented | yes | official guide | Anthropic path |
| Key pools / rotation | yes (file vault, per-request read) | yes | virtual keys (+ Postgres) | channels + token groups | weighted keys | virtual keys | BYOK | BYOK |
| Failover | re-runs capability filter, never downgrades required tags | ordered fallback list | fallback chains | retry on failure | automatic | nested configs | `models` array | model fallback |
| Config surface | 3 small YAML files | config/UI | `config.yaml` + optional DB/Redis | web UI, DB | config / plugins | web UI | — | dashboard |
| Database required | none | none | only for keys/budgets/teams | yes | no (enterprise clustering) | cloud-side | — | — |
| Implementation | C#/.NET, ~4.2k LOC | TypeScript/Node, v3 UI-driven | Python SDK + Rust core migration (2026, *unverified scope*), ~500k LOC *(community estimate)* | Go + React | Go | TypeScript | — | — |
| License | AGPL-3.0-or-later | MIT | MIT + `enterprise/` carve-out | AGPL-3.0 + attribution terms | Apache-2.0 | MIT (OSS); cloud commercial | proprietary | proprietary |

## Three families

**Local single-user routers** — Confluente, claude-code-router. Bind to
loopback, no database, exist to change which model a *personal* Claude Code
session hits. Differ in the decision: claude-code-router is config/UI-rule
driven (per-task roles like think/background/long-context in v1; v3 is a
desktop-app rewrite); Confluente derives requirements from each request's
structure and picks the cheapest capable model at the price in force.

**Team / org gateways** — LiteLLM, new-api, Bifrost, Portkey. Built for many
users: virtual keys, budgets, rate limits, quotas, audit, admin UIs. Routing
answers "which deployment of the configured model group is healthiest /
fastest", not "which model is cheapest that can still do this". Confluente
deliberately does none of this: no multi-tenancy, no billing, no SSO.

**Hosted aggregators** — OpenRouter, Cloudflare AI Gateway. One account and
one bill across many providers, with caching, analytics and fallbacks at
their edge. Nothing to run, but your prompts traverse a third party and
model selection stays coarse (provider choice for a chosen model, or a
fallback list).

## LiteLLM in detail

The closest large project and the obvious "why not just use it" question.

**What it is.** Python SDK + proxy server ("AI gateway"), ~58.4k stars,
release 1.100.0 (2026-09-06); the repo now advertises a Rust core with a
Python SDK. Serves an Anthropic-compatible `POST /v1/messages` — pointing
Claude Code's `ANTHROPIC_BASE_URL` at it is documented and works. Routing
strategies: `simple-shuffle`, `least-busy`, `usage-based-routing(-v2)`,
`latency-based-routing`, `cost-based-routing` — applied across the
deployments of a `model_name` group in `config.yaml`.

**Where it overlaps Confluente.** Anthropic-front emulation, streaming SSE,
Anthropic⇄OpenAI translation, key pools, failover chains, spend/cost
tracking, `cost-based-routing`, a per-model price map. Conceptually the
closest single tool.

**Where it differs.**

- *Routing axis.* LiteLLM's strategies pick among deployments of the same
  model group. "Cheapest model that satisfies this request's structural
  requirements" is not a strategy it has; there is no capability filter
  (tools count, schema nesting, images, thinking) and no time-of-day pricing
  (DeepSeek peak windows, promo expiries). Its price map is broad but a
  bundled snapshot — Confluente fetches provider pricing pages, records the
  tier per request, TTLs stale data, and accepts manual overrides.
- *Claude Code specifics.* Confluente implements what Claude Code actually
  sends: the `query_source: "auto_mode"` classifier requests (routing floor
  on `tool-use:reliable`, buffered verdict sanitizer that fails closed),
  per-model `thinking` policies (`always_on` / `requires_on` 400s on Z.ai and
  Kimi), calibrated `/count_tokens` for compaction, model discovery. These
  are the bugs third-party gateways typically die on; LiteLLM's own tracker
  shows the friction (issue #22249: OpenAI `/v1/chat/completions` traffic
  polluting Anthropic `/v1/messages` pass-through state — closed *as not
  planned*, 2026-02-27).
- *Footprint and supply chain.* Confluente is one ~4.2k-LOC C# binary, no
  database, no Redis. LiteLLM keys/budgets/teams want Postgres (Prisma);
  caching and `usage-based-routing-v2` want Redis. Its dependency surface has
  repeatedly hurt: **1.82.7/1.82.8 on PyPI were compromised in March 2026**
  (malicious `litellm_init.pth` credential stealer, exfil domain registered
  the day before discovery; versions yanked, PyPI quarantined the project
  briefly — issues #24512/#24515/#24517/#24518), and 14 security advisories
  followed April–August 2026, two critical (SQLi in key verification,
  host-header auth bypass). This is the recorded reason spec §8 chose a thin
  build over a LiteLLM dependency.
- *License.* Core MIT, with an `enterprise/` carve-out (SSO/SCIM, JWT, audit
  logs, several guardrails) behind a commercial `LITELLM_LICENSE` key.
  Confluente is AGPL-3.0-or-later end to end.

**When LiteLLM is the right choice anyway.** More than one user; budgets per
team/key; guardrails framework; Prometheus/Langfuse; 100+ providers; an admin
UI. Confluente intentionally serves none of that.

## Other tools, briefly

- **claude-code-router** (MIT, TypeScript, ~37k stars, active) — the nearest
  *neighbor* in scope: local, single-user, exists for Claude Code. Routing is
  explicit configuration (role rules, fallback lists, rewrites), not derived
  from request structure; cost is logged, not routed on. If you want manual
  control and broad transformers, it does that; Confluente automates the
  decision instead and adds the price store, ledger and classifier handling.
- **new-api** (AGPL + attribution terms, Go, ~48k stars, active fork of the
  stale one-api) — CN-ecosystem quota/billing gateway; channels with
  weighted-random selection, token groups, top-ups. Serves
  Claude-format `/v1/messages` via cross-conversion. Different problem: it
  *sells* access, it doesn't minimize cost.
- **Bifrost** (Apache-2.0, Go, ~8k stars, active) — performance-focused
  gateway (self-reported ~11 µs overhead); load balancing, weighted keys,
  failover, governance, semantic cache. Anthropic drop-in at `/anthropic`;
  explicit Claude Code `/v1/messages` support undocumented. No price-aware
  model selection.
- **Portkey** — OSS gateway (MIT, ~13k stars, activity slowed 2026) plus a
  commercial control plane; docs in 2026 present the product as
  "PRISMA AIRS AI Gateway" after a Palo Alto Networks acquisition
  *(unverified)*. Strong on guardrails and nested routing configs; still
  config-authored, not cost-derived.
- **OpenRouter** (SaaS) — official Claude Code guide; provider-level routing
  for a chosen model is price-weighted by default, with `provider.sort`,
  fallbacks, BYOK. Cross-*model* cost minimization, per-request capability
  inference, and loopback privacy are out of scope — and prompts leave the
  machine.
- **Cloudflare AI Gateway** (SaaS) — edge proxy with caching, retries,
  fallbacks, analytics; Anthropic path works with Claude Code's base-URL
  seam. Same trade-off as OpenRouter: coarse selection, third-party transit.
- **Envoy AI Gateway** — renamed "Agent Router" in 2026 *(rename and
  foundation status unverified)*; Kubernetes CRDs, OpenAI-shaped client API.
  Infra-plane tool, different layer entirely.
- **Helicone** (Apache-2.0) — observability first; routing delegated to an
  embedded Bifrost. Complementary rather than competing.
- **RouteLLM** (LMSYS) — trained strong/weak routers with real cost/quality
  research claims (~85% cost cut at 95% GPT-4 quality), but last pushed
  2024-08, OpenAI-format only. Its learned "which prompt needs which model"
  is semantically what Confluente's structural Tier A + escalation Tier C
  approximates without a model — and without an unmaintained dependency.

## What only Confluente does (as of 2026-09)

1. **Two-driver per-request routing across models** — capability required-set
   derived from request structure (tools, ≥3 tools / nested schemas, images,
   thinking, context fit), then minimum cost at the price tier in force
   (DeepSeek peak/off-peak windows, promo expiry, quality weights). No
   surveyed tool combines a structural capability filter with time-of-day
   price-aware cross-model selection.
2. **Local price store as a product** — fetched from provider pricing pages
   (OpenRouter API fallback), TTL + startup staleness warnings, manual
   overrides, per-request tier in the ledger.
3. **Claude Code auto-mode classifier support** — `query_source:
   "auto_mode"` routing floor plus the fail-closed verdict sanitizer
   (`<block>yes|no</block>` re-emission); without it, auto permission mode
   breaks on third-party models.
4. **Legibility** — every request logged with model, route reason, token
   counts, cost estimate and price tier; dry-run mode answers routing
   decisions without calling a backend.
5. **Trust surface** — loopback-only, no DB, no Redis, keys read per request
   from `~/.secrets/` files (rotation without restart, loud 529 on missing),
   key fingerprints only in logs.

## Summary

Overlap is real but shallow: everyone can front Claude Code and translate
wires. The substantial difference is the decision surface — Confluente's
competitors route *traffic* (deployments, keys, regions, fallback order);
Confluente routes *cost against capability* per request for one user. Pick a
team gateway (LiteLLM, Bifrost, new-api) when many humans share the gateway;
pick a SaaS aggregator (OpenRouter, Cloudflare) when self-hosting is the
enemy; pick claude-code-router when you want to dictate routes by hand; pick
Confluente when the goal is "unattended Claude Code at the lowest cost that
doesn't break the job", with every decision on the record.

## Sources

- LiteLLM: docs.litellm.ai (`anthropic_unified`, `routing`, `virtual_keys`,
  `enterprise`, quick start), github.com/BerriAI/litellm releases +
  security advisories + issues #22249, #24512–#24518, PyPI JSON API,
  HN/BleepingComputer/LWN coverage of the March 2026 compromise.
- claude-code-router: github.com/musistudio/claude-code-router.
- OpenRouter: openrouter.ai/docs (`provider-routing`, Claude Code cookbook).
- new-api / one-api: github.com/QuantumNous/new-api,
  github.com/songquanpeng/one-api.
- Bifrost: github.com/maximhq/bifrost. Portkey: portkey.ai/docs,
  github.com/portkey-ai/gateway.
- Cloudflare AI Gateway:
  developers.cloudflare.com/ai-gateway/providers/anthropic/.
- Envoy AI Gateway / Agent Router: github.com/theagentrouter/agent-router.
- Helicone: helicone.ai, github.com/Helicone/helicone.
- RouteLLM: github.com/lm-sys/RouteLLM.
- Claude Code gateway seam: code.claude.com/docs/en/model-config.

# Routing

Two drivers, applied in order. A binary filter, then a scalar rank.

## Driver 1 — capability (filter)

Each request implies a set of capability tags, derived from its **structure**:

| Tag | Emitted when |
|---|---|
| `tool-use:basic` | 1–2 tools, all with simple schemas |
| `tool-use:reliable` | 3+ tools, **or** any tool with a complex schema |
| `thinking` | The request carries a `thinking` field |
| `vision` | Any message contains an `image` content block |

A model is eligible only if its `caps` list contains **every** derived tag.
The reliable tier implies the basic one, so only the stricter of the two is
ever emitted.

A schema counts as complex when it uses `anyOf`, `allOf` or `oneOf`, or nests
objects — a property that is itself an object, or an array whose items are.

!!! info "Structure, never content"
    Derivation never reads what the prompt *says*. This is a hard invariant,
    not a current limitation: content-based routing would make the gateway's
    decisions depend on user text, which is both unpredictable and a privacy
    problem. Complexity estimators may refine the structural signal in M3;
    they will not start reading prompts.

Two further filters apply alongside the capability check:

- **Context window** — `model.context >= estimated_prompt + max_tokens`.
- **Exclusions** — models currently quarantined after an upstream 429, models
  marked `disabled: true`, and every model served by a provider that is
  currently quarantined or just failed this request. Exclusion never applies
  to a forced model; a pin is a decision the user already made.

If nothing survives, the gateway returns 529 with a diagnostic naming the
requirements and the context size it could not satisfy.

## Driver 2 — cost (rank)

Survivors are ranked by estimated cost for *this* request:

```
cost = rate_in  × estimated_prompt_tokens / 1e6
     + rate_out × max_tokens              / 1e6
```

`rate_in` and `rate_out` come from the [price store](pricing.md) at the current
UTC time — peak, off-peak, or flat.

### The quality weight

Ranking does not use that cost directly. It uses:

```
score = cost / quality
```

`quality` defaults to `1.0`. A higher value shrinks a model's *effective* cost,
making the router prefer it. This is a preference knob, not price data: it
lives in the model registry and is never touched by `prices update`.

The distinction matters for the ledger. `cost_est` records the **real** cost;
only the ranking sees the adjusted score.

The working example in `models.yaml`: DeepSeek carries `quality: 10`, so its
off-peak rate beats the Qwen and GLM flash tiers, while its peak rate — twice
the off-peak — still loses to them. One number expresses "prefer DeepSeek when
it is genuinely cheap, not merely when it is available".

!!! note "Quality is floored"
    A weight at or below `0.01` is clamped to `0.01`, so a zero or negative
    value cannot explode the score into a division blow-up.

Ties break first toward a model that is not subscription-billed, then toward
the larger context window. The first rule matters when a `$0` local model ties
the zero-cost `claude-*` entries in a subscription session: both cost nothing
at the margin, but only the subscription draws down a shared quota, so the
local model takes the request.

A model with no price data ranks at infinity. If *every* candidate is in that
state, the gateway returns 529 rather than picking arbitrarily.

## Forcing

Forcing bypasses both drivers. By design — a forced model is a decision the
user has already made.

| Method | Scope | Mechanism |
|---|---|---|
| `model` field in the request | One request | `/model <id>` in Claude Code, or `ANTHROPIC_MODEL` |
| `config/.force` | Global | `confluente force <id>`; read per request |
| `default_model` | Global | `gateway.yaml`; used when no `.force` exists |

Precedence: request body, then `.force`, then `default_model`. A `disabled`
model is unreachable through `auto`, but a force still reaches it.

A pin naming a model that is not in the registry is an error — 529, not a
silent fallback to `auto`.

## Worked example

A request with four tools, one carrying a nested-object schema, an estimated
12,000 prompt tokens and `max_tokens: 4096`, at 14:00 UTC on a Wednesday:

1. **Derive**: `[tool-use:reliable]` — four tools crosses the count threshold
   on its own.
2. **Filter**: models whose `caps` include `tool-use:reliable`, with
   `context >= 16096`, not disabled, not quarantined.
3. **Price** each survivor at 14:00 UTC. DeepSeek's peak windows are 01–04 and
   06–10 UTC on weekdays, so it prices at its **off-peak** rate here.
4. **Rank** by `cost / quality`, and pick the winner.

Verify any of this without spending money by setting `dry_run: true` — the
gateway answers with the decision instead of calling a backend.

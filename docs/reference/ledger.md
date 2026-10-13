# Ledger format

Every served request appends one JSON object, one line, to
`<ledger_dir>/requests.jsonl`. Append-only; the gateway never rewrites it.

```json
{"schema":1,"ts":"2026-09-08T14:22:31.4471820Z","model":"deepseek-v4-flash","provider":"deepseek",
 "reason":"cheapest","classifier":false,"billing":"usage","auth":"key_file",
 "auth_fp":null,"input_tokens":892,"output_tokens":247,"tokens_estimated":false,
 "cost_est":0.000522,"cost_actual":0.000514,"price_tier":"off-peak","failovers":[],
 "unified_5h_utilization":null,"unified_7d_utilization":null,"unified_overage_status":null,
 "latency_ms":3841}
```

## Fields

| Field | Type | Meaning |
|---|---|---|
| `schema` | int | Row schema version; bump when a field changes meaning |
| `ts` | string | Round-trip UTC timestamp of completion |
| `model` | string | Registry id actually used |
| `provider` | string | Provider that served it |
| `reason` | string | `cheapest`, `affinity` (session warmth changed the winner), `forced`, `forced-failover`, or `dry-run:<reason>` |
| `classifier` | bool | Whether this was a permission-classifier request |
| `billing` | string | `subscription` or `usage` |
| `auth` | string? | `key_file`, `key_env`, or `passthrough`; null on dry-run |
| `auth_fp` | string? | SHA-256 of the passthrough bearer; null otherwise |
| `input_tokens` | int | Upstream's count when reported, else the estimate |
| `output_tokens` | int? | Upstream's count; `null` when never reported |
| `tokens_estimated` | bool | True when `input_tokens` is the estimate, not a measured count |
| `cost_est` | number | Estimated USD, priced on the `max_tokens` ceiling |
| `cost_actual` | number? | Real USD at the measured token counts, cached prompt tokens priced at the cache-hit rate (see below); `null` when no usage arrived; `0.0` for subscription-billed |
| `price_tier` | string | `flat`, `peak`, or `off-peak` |
| `failovers` | array | Model ids abandoned after a 429 before this one served |
| `unified_5h_utilization` | string? | Anthropic subscription header |
| `unified_7d_utilization` | string? | Anthropic subscription header |
| `unified_overage_status` | string? | Anthropic subscription header |
| `latency_ms` | int | Wall time from request arrival to completion |
| `request_id` | string? | 8-hex correlation id joining the console line, this row and any incident rows |
| `cache_read_tokens` | int? | Prompt tokens the upstream served from its prefix cache; `null` when the provider reports none (not the same as `0`) |
| `cache_write_tokens` | int? | Prompt tokens this request wrote to the upstream cache (Anthropic only); `null` when not reported |
| `session` | string? | 8-hex digest identifying the conversation (hash of system prompt, first message and caller credential; no content). `null` for classifier rows and dry runs |
| `warm_tokens` | int | Prompt tokens the router presumed warm in this model's cache (session affinity); `0` when affinity was off or did not apply. Compare with `cache_read_tokens` |
| `switched_from` | string? | Model that served this session's previous request, when it differs and was within 30 minutes; marks a model handoff. `null` when the session stayed put or is new |

### Reading the cache fields

`cost_actual` prices `cache_read_tokens` at the model's published
`cache_hit_in` (its off-peak twin in the off-peak tier); the rest of the
prompt, including `cache_write_tokens`, bills at the plain input rate. When a
model publishes no cache-hit price the cached tokens bill at the full input
rate, so no discount is ever invented. Routing is unaffected: `cost_est` and
the ranking still price every candidate at the miss rate.

Providers disagree on whether `input_tokens` includes the cached part.
Anthropic's `input_tokens` **excludes** cache reads (a fully cached turn shows
`input_tokens` of 2), while the OpenAI-compatible wires' `prompt_tokens`
**includes** them. So on `anthropic`-wire rows the full prompt is
`input_tokens + cache_read_tokens + cache_write_tokens`, and on
`openai`-wire rows it is `input_tokens` with `cache_read_tokens` as the cached
share. A handoff's cold re-prefill shows up as a row with a `switched_from`
and a low or zero `cache_read_tokens` next to a large prompt.

These are additive nullable fields, so `schema` stays `1`.

Dry-run entries carry `reason` prefixed `dry-run:`, set `auth`/`auth_fp` to null
(no key was resolved), and leave `cost_actual` null.

`cost_est` is what the router *decided* on, before the call: estimated prompt
tokens at the requested `max_tokens`. `cost_actual` is what *happened*, priced
from the harvested token counts at the same tier. For usage-billed requests the
two differ by however far the real output fell short of `max_tokens` (or, on
OpenAI-wire providers whose real prompt count exceeds the estimate, by more).
Sum `cost_actual`, not `cost_est`, for real spend; `cost_actual` being `null`
means the upstream reported no usage at all, not that the call was free.

## Security

The ledger contains no prompts, no completions, and no key material.
Passthrough bearer tokens appear only as SHA-256 fingerprints, which are enough
to tell two sessions apart and useless for anything else.

It does record request *shape* over time — sizes, models, timing — so it is not
nothing. It is git-ignored by default.

## Queries

Spend by model:

```sh
jq -s 'group_by(.model)[] | {model: .[0].model, n: length,
       usd: (map(.cost_actual // .cost_est) | add | .*1000000 | round / 1000000)}' \
  config/ledger/requests.jsonl
```

What `auto` has been choosing today:

```sh
jq -r 'select(.ts > "'"$(date -u +%Y-%m-%d)"'") | .model' \
  config/ledger/requests.jsonl | sort | uniq -c | sort -rn
```

Requests that hit a failover:

```sh
jq -c 'select(.failovers | length > 0) | {ts, model, failovers}' \
  config/ledger/requests.jsonl
```

Subscription utilization trend:

```sh
jq -r 'select(.billing=="subscription") | [.ts, .model, .unified_5h_utilization] | @tsv' \
  config/ledger/requests.jsonl | tail -20
```

Peak-rate requests — candidates for rescheduling:

```sh
jq -c 'select(.price_tier=="peak") | {ts, model, cost_est}' \
  config/ledger/requests.jsonl | tail
```

## Startup replay

The quota tracker reads the ledger directory at startup, counting entries with
`billing: "subscription"` into their rolling five-hour windows. A restart
therefore does not forget what the subscription has already spent.

The replay is bounded by the window, not by history: it walks files newest-first
and skips a dated file outright once its date predates the window, because
rotation names each file for its own UTC day. At most the current file and the
previous day's are read in full.

Entries without a `billing` field predate subscription support and were
usage-billed; they are skipped. Corrupt lines are skipped individually, so a
truncated write cannot stop the gateway from starting.

## Rotation

`requests.jsonl` holds today's entries only (UTC). On the first append after
midnight it is renamed to `requests-YYYY-MM-DD.jsonl` and a fresh current file
begins, so the current file stays small and readers can date whole files. Files
older than `ledger_retention_days` (default 30) are deleted at startup and on
each rollover; set it to `0` to keep everything.

The tracker reads every `requests*.jsonl` in the directory, so rotating is safe.
A legacy monthly file from the old manual procedure — `requests-2026-08.jsonl` —
is still read in full.

Compressed files are not read. Compress only what is older than the five-hour
window, which is to say: anything from yesterday.

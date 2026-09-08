# Ledger format

Every served request appends one JSON object, one line, to
`<ledger_dir>/requests.jsonl`. Append-only; the gateway never rewrites it.

```json
{"ts":"2026-09-08T14:22:31.4471820Z","model":"deepseek-v4-flash","provider":"deepseek",
 "reason":"cheapest","classifier":false,"billing":"usage","auth":"key_file",
 "auth_fp":null,"input_tokens":892,"output_tokens":247,"cost_est":0.000522,
 "price_tier":"off-peak","failovers":[],"unified_5h_utilization":null,
 "unified_7d_utilization":null,"unified_overage_status":null,"latency_ms":3841}
```

## Fields

| Field | Type | Meaning |
|---|---|---|
| `ts` | string | Round-trip UTC timestamp of completion |
| `model` | string | Registry id actually used |
| `provider` | string | Provider that served it |
| `reason` | string | `cheapest`, `forced`, or `dry-run:<reason>` |
| `classifier` | bool | Whether this was a permission-classifier request |
| `billing` | string | `subscription` or `usage` |
| `auth` | string | `key_file`, `key_env`, or `passthrough` |
| `auth_fp` | string? | SHA-256 of the passthrough bearer; null otherwise |
| `input_tokens` | int | Upstream's count when reported, else the estimate |
| `output_tokens` | int | Upstream's count; `0` when never reported |
| `cost_est` | number | Estimated USD; `0.0` for subscription-billed |
| `price_tier` | string | `flat`, `peak`, or `off-peak` |
| `failovers` | array | Model ids abandoned after a 429 before this one served |
| `unified_5h_utilization` | string? | Anthropic subscription header |
| `unified_7d_utilization` | string? | Anthropic subscription header |
| `unified_overage_status` | string? | Anthropic subscription header |
| `latency_ms` | int | Wall time from request arrival to completion |

Dry-run entries carry `reason` prefixed `dry-run:` and omit the auth fields —
no key was resolved.

!!! warning "Not a billing record"
    `cost_est` is an estimate: computed from an estimated prompt size and the
    *requested* `max_tokens` rather than tokens actually generated. It runs
    high on output. `input_tokens` and `output_tokens` are the trustworthy
    numbers whenever the upstream reported them. Reconciling the two is the M2
    work.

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
       usd: (map(.cost_est) | add | .*1000000 | round / 1000000)}' \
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

The quota tracker reads every `*.jsonl` in the ledger directory at startup,
counting entries with `billing: "subscription"` into their rolling five-hour
windows. A restart therefore does not forget what the subscription has already
spent.

Entries without a `billing` field predate subscription support and were
usage-billed; they are skipped. Corrupt lines are skipped individually, so a
truncated write cannot stop the gateway from starting.

## Rotation

There is none. `requests.jsonl` grows without bound. Rotating it is safe —
the tracker reads every `*.jsonl` in the directory, so a rotated
`requests-2026-08.jsonl` alongside it is still counted:

```sh
mv config/ledger/requests.jsonl "config/ledger/requests-$(date +%Y-%m).jsonl"
```

Compressed files are not read. Compress only what is older than the five-hour
window, which is to say: anything from yesterday.

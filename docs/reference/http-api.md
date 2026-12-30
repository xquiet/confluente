# HTTP API

The gateway emulates the subset of the Anthropic Messages API that Claude Code
actually uses, plus one endpoint of its own (`GET /stats`). Five endpoints.

## Authentication

Credentials go in `Authorization: Bearer <token>` or `x-api-key: <token>`.
Every mode requires the gateway token; the modes differ only in which header
carries it. What is accepted depends on `auth_mode`:

| Mode | Accepts |
|---|---|
| `static` | The bearer equals the gateway token (`token_file:` or `token:` in `gateway.yaml`) |
| `subscription` | The bearer is an OAuth token (`sk-ant-oat01-…`) for the passthrough leg, **and** the gateway token arrives in `X-Confluente-Token` (sent by Claude Code via `ANTHROPIC_CUSTOM_HEADERS`) |
| `both` (default) | Either arrangement |

The `sk-ant-oat01-` prefix is published documentation, not a secret — it
identifies a bearer as OAuth, it never authenticates one.

A rejected request returns 401:

```json
{"type":"error","error":{"type":"authentication_error","message":"invalid gateway token"}}
```

`/v1/messages`, `/v1/models` and `/v1/messages/count_tokens` all authenticate.
`/healthz` is open — the wrappers probe it with no credential to detect a
running gateway — and reports only `status`, no version.

---

## `GET /healthz`

Liveness only.

```sh
curl -s http://127.0.0.1:8787/healthz
```

```json
{"status": "ok"}
```

---

## `GET /stats`

An operational snapshot of this instance: what it has served, what it cost, and
what went wrong. Not part of the Anthropic API — it is the gateway's own.

**Authenticated exactly like `/v1/messages`**, deliberately not open like
`/healthz`: these numbers are the instance's spend and a fingerprint of its
configuration.

```sh
curl -s -H "Authorization: Bearer $TOKEN" 'http://127.0.0.1:8787/stats?days=7' | jq
```

| Query | Meaning |
|---|---|
| `days` | Replay window, in days. Defaults to `stats_window_days` (1). Clamped to `ledger_retention_days` — past that the files have been pruned, so a larger number would report a shorter window than it claims. |

Two sources, kept apart in the response rather than merged:

- **`process`** — in-memory counters since this process started. Free to read,
  lost on restart, which `started_at` states plainly.
- **`local_upstreams`** — one entry per `auth: none` provider (Colibri,
  Ollama) that has at least one enabled model: whether its server answered a
  2-second probe of `GET /v1/models` just now. Cached for 30 seconds.
  `confluente-claude` reads this to warn when a local coder is down, and the
  dashboard shows the same condition as a warning chip.
- **everything else** — replayed from `requests.jsonl` and `incidents.jsonl`
  over the window. Survives a restart.

They are not summed: every row written since startup is in both, so adding
them would double-count it.

```json
{
  "version": "0.4.0",
  "started_at": "2026-12-21T06:02:11.0000000Z",
  "uptime_seconds": 8025,
  "window": {"since": "2026-12-15T00:00:00.0000000Z", "days": 7},
  "process": {"served": 412, "classifier": 96, "dry_run": 0,
              "with_failover": 14, "incidents": 19,
              "incident_write_failures": 0,
              "input_tokens": 1284221, "output_tokens": 98443},
  "requests": {"total": 412, "classifier": 96, "dry_run": 0,
               "streaming": 305, "with_failover": 14},
  "latency_ms": {"samples": 412, "p50": 1840, "p90": 6120,
                 "p95": 9400, "p99": 23110, "max": 41002},
  "tokens": {"input": 1284221, "output": 98443, "cache_read": 8812,
             "cache_write": 2010, "input_estimated_rows": 37},
  "cost_usd": {"actual": 0.4182, "estimated": 0.7731, "subscription_rows": 88},
  "by_provider": [{"provider": "deepseek", "requests": 260, "with_failover": 3,
                   "cost_usd": 0.2011, "input_tokens": 904221,
                   "output_tokens": 68443, "latency_p50_ms": 1200,
                   "latency_p95_ms": 7300, "last_seen": "…",
                   "subscription_requests": 0}],
  "by_model": [{"model": "deepseek-flash", "provider": "deepseek", "...": "…"}],
  "by_hour": [{"hour": "2026-12-21T09:00:00.0000000Z", "requests": 41,
               "incidents": 0, "cost_usd": 0.021,
               "input_tokens": 90122, "output_tokens": 8431}],
  "bucket_seconds": 3600,
  "incident_summary": {"total": 19,
    "by_kind": {"failover": 14, "upstream_error": 4, "model_quarantined": 1},
    "by_provider": {"zai": 12, "kimi": 7}},
  "recent": [{"type": "request", "...": "…"}],
  "local_upstreams": [{"provider": "colibri",
                       "api_base": "http://127.0.0.1:8000",
                       "reachable": true}],
  "quarantine": {"providers": ["kimi"], "models": ["claude-opus-5"],
                 "subscription_blocked": false},
  "subscription": {"limit_per_5h": 0, "utilization_limit": 0.95,
                   "used_per_model": {"claude-sonnet-5": 12}, "exhausted": []},
  "gateway": {"bind": "http://127.0.0.1:8787", "default_model": "auto",
              "pin": null, "dry_run": false, "affinity": true,
              "subscription_mode": "auto", "max_failovers": 4,
              "max_concurrent_requests": 8, "incidents_enabled": true},
  "models": [{"id": "deepseek-flash", "provider": "deepseek", "wire": "anthropic",
              "context": 1000000, "caps": ["tool-use:basic"], "quality": 10.0,
              "subscription": false, "auto_eligible": true, "local": false,
              "key_state": "ok",
              "key_source": "key_file '~/.secrets/deepseek.key'"}]
}
```

Notes on reading it:

- **`quarantine`, `subscription` and `models` are live process state.** Nothing
  on disk can reconstruct them, which is the reason this endpoint exists at all
  rather than leaving everything to `jq` over the ledger.
- **`key_state` and `key_source` report key status, never key material.**
  `key_state` says whether the provider key for that model resolves right now:
  `ok`, `missing`, `not_needed` (`auth: none`), `passthrough` (client OAuth, no
  fallback key) or `passthrough_fallback` (client OAuth with a resolvable
  fallback key). `key_source` says where the key was looked for — the
  `key_file` path or `key_env` variable name, exactly as the gateway's own
  error diagnostics name it. Never a value.
- **`by_hour` is a continuous axis**, including buckets with no rows.
  `bucket_seconds` widens with the window (1 hour → 6 hours → 1 day), so a
  long window does not produce thousands of entries.
- **`cost_usd.actual` is what to sum for real spend.** `estimated` prices the
  `max_tokens` ceiling rather than what was generated, so it overstates.
- **`subscription_requests` per provider** is read off the ledger's `billing`
  field, not inferred from the provider name: the `anthropic` provider serves
  both subscription and API-key traffic.
- Latency percentiles are exact over the window's rows, and exclude dry runs
  (which never call upstream).

Read-only, no side effects. Reading one or two ledger files per call costs a
few MB at worst, and the endpoint is operator-driven rather than per-request.

[`confluente-dashboard`](../operations/dashboard.md) is a packaged web UI over
this endpoint and the ledger files.

---

## `GET /v1/models`

The models this gateway will serve, `auto` first. Disabled models are omitted.

```json
{
  "data": [
    {"type":"model","id":"auto","display_name":"auto",
     "created_at":"2026-08-15","context_window":null},
    {"type":"model","id":"deepseek-v4-flash","display_name":"deepseek-v4-flash",
     "created_at":"2026-08-15","context_window":1000000}
  ],
  "has_more": false,
  "first_id": "auto",
  "last_id": "deepseek-v4-flash"
}
```

`context_window` comes from the registry, letting discovery-aware clients plan
auto-compaction against the real window instead of assuming 200k. It is null
for `auto`, which has no fixed window of its own.

Claude Code calls this only with
`CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1`.

---

## `POST /v1/messages/count_tokens`

Token estimate for a request body.

```json
{"input_tokens": 892}
```

The same four-characters-per-token heuristic the router uses. A malformed body
returns `1` rather than an error — the endpoint is advisory, and failing it
would break clients for no benefit.

---

## `POST /v1/messages`

The real endpoint. Accepts an Anthropic Messages request; answers with an
Anthropic Messages response, streaming or not.

### Request fields

| Field | Type | Notes |
|---|---|---|
| `model` | string | `auto`, or a registry id to force |
| `max_tokens` | int | Feeds the context filter and the cost estimate |
| `messages` | array | Standard Messages turns |
| `system` | string **or** array | Claude Code sends an array of blocks |
| `tools` | array | Count and schema shape drive capability derivation |
| `tool_choice` | object **or** string | String shorthand is normalized to the object form |
| `stop_sequences` | array | Also the classifier's tag selector |
| `stream` | bool | **Absent ≠ false** — see below |
| `thinking` | object | Presence adds the `thinking` capability requirement |
| `metadata` | object | Passed through |
| `query_source` | string | Client-internal; consumed and stripped |
| anything else | any | Forwarded verbatim on the `anthropic` wire — see below |

#### `stream`

Nullable on purpose. Absent means the client wants a JSON message; `true` means
SSE. Classifier calls omit it entirely, and answering those with SSE breaks
Claude Code's auto mode. See
[Classifier requests](../concepts/classifier.md).

#### `tool_choice`

Claude Code in gateway mode sends the string shorthand
(`auto`/`any`/`tool`/`none`). Upstream Anthropic accepts only the object form
and otherwise replies "tool_choice: Input should be an object", so the gateway
rewrites it to `{"type": "<value>"}`. Object values pass through untouched.

#### `query_source`

Claude Code marks permission-classifier requests with
`query_source: "auto_mode"`. Not an Anthropic field: the gateway consumes it
for routing and nulls it before anything goes upstream.

#### Untyped fields

Claude Code gains request fields with every release, and the gateway treats
the body as an open list: a field it does not type is carried through to the
`anthropic` wire unchanged and returned on the response the same way (unknown
keys survive `message_start`, `message_delta` and non-streaming bodies). The
one that matters today is `safeguards`, which asks the upstream to run auto
mode's safety checks server-side; dropping it turns that feature off silently,
and Claude Code falls back to its own billed classifier calls. The `openai`
wire is the exception: it is built from the typed fields only, so nothing
unknown is forwarded to a Chat Completions provider.

### Non-streaming response

Standard Anthropic message shape, with `model` set to the registry id the
gateway chose — not the upstream's own name.

```json
{
  "id": "msg_a1b2c3…",
  "type": "message",
  "role": "assistant",
  "model": "deepseek-v4-flash",
  "content": [{"type": "text", "text": "…"}],
  "stop_reason": "end_turn",
  "stop_sequence": null,
  "usage": {"input_tokens": 892, "output_tokens": 47}
}
```

### Streaming response

`text/event-stream`, in the standard Anthropic event sequence:

```
event: message_start
event: content_block_start
event: content_block_delta   (× many)
event: content_block_stop
event: message_delta
event: message_stop
```

Tool calls arrive as `tool_use` blocks whose arguments stream in
`input_json_delta` fragments.

### Errors

| Status | Type | Cause |
|---|---|---|
| 400 | `invalid_request_error` | Malformed body; the message names the offending field path, never its content |
| 401 | `authentication_error` | Rejected credential (`/stats` included) |
| 429 | `rate_limit_error` | Upstream rate limit that survived the failover retry |
| 529 | `overloaded_error` | No usable model, missing key, or any other upstream failure |

```json
{"type":"error","error":{"type":"overloaded_error",
 "message":"no model satisfies derived requirements [tool-use:reliable] with context >= 260096 tokens"}}
```

529 is deliberately broad. It is the status Claude Code retries, so a transient
upstream problem behaves like one rather than surfacing as a hard failure.

When an error occurs **after** streaming has begun, it arrives as an SSE
`error` event instead of a JSON body — the status line is long gone.

Upstream error bodies are truncated (200 characters for parse errors, 300 for
upstream failures) before being relayed.

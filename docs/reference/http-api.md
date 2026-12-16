# HTTP API

The gateway emulates the subset of the Anthropic Messages API that Claude Code
actually uses. Four endpoints.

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
| 401 | `authentication_error` | Rejected credential |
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

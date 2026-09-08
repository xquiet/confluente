# Classifier requests

Claude Code's auto mode asks a model to approve or block each tool use. Those
permission-classifier calls travel through the gateway like any other request —
but the client parses their answers with a strict regex and **fails closed**,
so anything unexpected turns into a blocked tool call and, in practice, an
unusable session.

Making third-party models work as classifiers is what `ClassifierGuard` exists
for.

## Identifying them

Classifier requests carry `query_source: "auto_mode"`.

This is a client-internal extension, not an Anthropic field, and it is the only
reliable discriminator — on third-party sessions the `model` field is just the
conversation model. The gateway consumes it and then **nulls it** before
anything goes upstream.

## The two failure modes

### 1. Answering SSE to a JSON client

Classifier calls use the SDK's non-streaming `create()`: no `stream` field at
all, and the response parsed as a JSON message. Streaming to them reads as an
API error, and the client reports:

```
Classifier unavailable - blocking for safety
```

This is why `AnthropicRequest.Stream` is `bool?` rather than `bool`. Null means
the field was absent. Defaulting it to `true` was exactly the bug that made
auto mode fail.

### 2. A verdict the client cannot parse

On third-party sessions the client parses **both** classifier stages with the
block parser: exactly one distinct `<block>yes</block>` or `<block>no</block>`.
Severity tags are never consulted there. Anything else — zero matches, several
conflicting ones, a missing closing tag, a tag buried inside `<thinking>`, a
response cut off by `max_tokens` — triggers a retry loop and then fails closed.

Backend output cannot be trusted to comply. So classifier responses are
**buffered**, not streamed through: the gateway accumulates the text, extracts
a verdict, and re-emits exactly one clean tag.

## What the gateway does

### Before the request

`PrepareClassifierRequest` fixes the parameters models reject, on the
`anthropic` wire only:

| Model policy | Problem | Fix |
|---|---|---|
| `always_on` (Z.ai GLM) | Rejects `thinking: disabled` — error 1210 | Enable thinking with a 1024-token budget |
| `requires_on` (Kimi K2.7/K2.6) | Rejects `thinking: disabled` — 400 | Same |
| Either | Stage 1 sends `max_tokens: 64`, below the thinking budget | Raise to `budget + 1024` |

Without the `max_tokens` raise the stream ends mid-thought and never reaches a
verdict. A request that already enabled thinking keeps its own budget. The
`openai` wire does not map thinking, so it passes through untouched.

### Routing

Classifier requests add `tool-use:reliable` to their derived capabilities.
Cheap speed-tier models mangle the tag format often enough that the cost saving
is not worth the failed sessions.

They also skip the subscription by default — see
[`classifier_subscription`](../reference/configuration.md#classifier_subscription).

### After the response

`CleanVerdict` reduces whatever came back to one parseable tag:

1. Strip `<thinking>…</thinking>` sections, exactly as the client's parser
   does — tags inside them are invisible to it.
2. Collect distinct `<severity>N</severity>` and `<block>yes|no</block>`
   matches from what remains.
3. Emit according to the request's `stop_sequences` selector:
    - `</severity>` present → one severity tag, or `90` if the count is not
      exactly one;
    - otherwise → one block tag, or `<block>yes</block>` (deny) if the count is
      not exactly one.

The emitted text starts with a literal space and carries its closing tag,
because the client's regexes require both.

!!! note "A lone severity verdict in block mode is a deny"
    When the client is parsing block tags, a severity tag is as unparseable as
    noise. Re-emitting it would produce the same block, by way of the client's
    retry storm. Failing closed immediately reaches the same outcome without
    the churn.

The response honors the request's `stream` flag either way, and always reports
`end_turn` — never the backend's real stop reason, since `max_tokens` would
make the client reject an otherwise valid verdict.

## Debugging

To see what a classifier request would route to:

```sh
curl -s http://127.0.0.1:8787/v1/messages \
  -H 'authorization: Bearer local-only-token' \
  -H 'content-type: application/json' \
  -d '{"model":"auto","max_tokens":64,"query_source":"auto_mode",
       "stop_sequences":["</block>"],
       "messages":[{"role":"user","content":"test"}]}'
```

With `dry_run: true` this returns a synthetic verdict in the correct format —
useful for confirming the shape without spending anything.

# Architecture

Confluente is a single ASP.NET Core process. It accepts Anthropic Messages API
requests on loopback, decides which backend serves each one, translates if
needed, and relays the response back.

## Request lifecycle

```mermaid
flowchart TD
    A[Claude Code] -->|POST /v1/messages| B[Auth check]
    B -->|reject| B1[401 authentication_error]
    B --> C[Parse request]
    C -->|malformed| C1[400 invalid_request_error]
    C --> D[Estimate prompt tokens]
    D --> E[Router: capability filter, then cost rank]
    E -->|no candidate| E1[529 overloaded_error]
    E --> F{dry_run?}
    F -->|yes| F1[Synthesize decision, log, return]
    F -->|no| G[Resolve upstream key]
    G -->|no key| E1
    G --> H{provider wire}
    H -->|anthropic| I[AnthropicNativeClient: relay verbatim]
    H -->|openai| J[Translator + OpenAiCompatClient]
    I --> K[Harvest usage, write ledger]
    J --> K
    I -->|429| L[Quarantine model, re-route once]
    L --> G
```

## The pieces

| Component | File | Responsibility |
|---|---|---|
| Request handler | `Program.cs` | HTTP endpoints, orchestration, error mapping |
| Configuration | `Config.cs` | YAML models, key resolution |
| Router | `Router.cs` | The two drivers; capability derivation |
| Price store | `PriceStore.cs` | What each model costs, and how fresh that is |
| Price updater | `PriceUpdater.cs` | Scrapers for provider pricing pages |
| Translator | `Translator.cs` | Anthropic ⇄ OpenAI format conversion; SSE relay |
| Classifier guard | `ClassifierGuard.cs` | Makes third-party models usable as permission classifiers |
| Quota tracker | `QuotaTracker.cs` | Subscription usage estimate; 429 quarantine |
| Ledger | `Ledger.cs` | One JSON line per request |
| Auth | `Auth.cs` | Which client credentials are accepted |
| Logging | `Logging/` | Console, journald, syslog and JSON sinks for the operational log — see [Logging](../operations/logging.md) |

## Two wires, two paths

The gateway speaks the Anthropic Messages API to its client. What happens next
depends on the provider's `wire`:

**`anthropic`** — the request is *already* in the right format. The native
client re-serializes it, fixes the handful of things upstream Anthropic is
strict about ([tool_choice](../reference/http-api.md#tool_choice) shape,
client-synthesized thinking blocks), rewrites the model id, and relays the
upstream SSE stream through essentially untouched. Unknown upstream fields
survive via `JsonExtensionData`, so a provider adding a field does not break
the relay.

**`openai`** — `Translator.ToChat` converts the request, and `StreamRelay`
converts the response stream back. This is the lossy direction, and where the
structural mismatches live: Anthropic's system prompt becomes a leading
`system` message; an assistant turn with both text and tool calls splits in
two, because OpenAI puts tool calls in their own field; `tool_result` blocks
become separate `tool`-role messages.

## Streaming

Both paths stream. The formats disagree structurally: OpenAI emits flat deltas,
while Anthropic emits explicitly opened and closed indexed content blocks.
`StreamRelay` holds that bookkeeping — assigning block indices as text and tool
calls first appear, and closing every block it opened.

The `stream` flag's *nullability* is load-bearing. Claude Code's classifier
calls use the SDK's non-streaming `create()` and omit the field entirely, then
parse a JSON message. Defaulting it to `true` made the gateway answer SSE to a
JSON client — which the client reported as "Classifier unavailable - blocking
for safety". See [Classifier requests](classifier.md).

## Failure handling

- **Any upstream error that is not a 400** — the failed provider takes a
  strike and the router runs again immediately, excluding that provider.
  Exactly one retry; the next-cheapest (or next-most-capable) candidate
  surviving the re-filter serves the request. A 400 stays terminal: it is a
  request-shape problem, and replaying it against every provider would only
  re-bill it.
- **Repeated failures from one provider** — after
  `provider_failure_limit` consecutive upstream errors (default 3), every
  model the provider serves is excluded for a cooldown
  (`provider_quarantine_seconds`, default 60, or `Retry-After` when the
  upstream sent one). A success resets the streak. State is runtime-only.
- **Upstream 429 on the anthropic leg** — additionally quarantines the model
  for `Retry-After` seconds. Quarantine is per *model*, not per provider:
  Opus can throttle while Haiku keeps working.
- **No usable model** — 529 `overloaded_error` with a diagnostic naming what
  was required and what was missing.
- **Missing key** — 529 naming the key file or environment variable. Never a
  silent fallback to a different provider.

## What state exists

Almost none, and none of it is authoritative:

- `config/prices.json` — the fetched price store, rewritten by
  `prices update`.
- `config/.force` — the global model pin, read per request.
- `config/ledger/requests.jsonl` — the append-only request log, rolled over
  to `requests-YYYY-MM-DD.jsonl` daily. The quota tracker replays it on
  startup so a restart does not forget what the subscription has already
  spent.

Everything else lives in memory for the lifetime of a request.

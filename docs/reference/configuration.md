# Configuration

Three YAML files, all required. A missing one is a startup error rather than a
silent empty config — a wrong `--config` directory is the usual cause.

| File | Purpose |
|---|---|
| `gateway.yaml` | Bind, auth, ledger, routing defaults |
| `providers.yaml` | Upstream endpoints and credentials |
| `models.yaml` | The model registry |
| `prices.json` | Fetched price store (generated) |
| `prices.overrides.yaml` | Manual price pins (optional) |
| `.force` | Global model pin (written by `force`) |

Keys are `snake_case`. Relative paths resolve against the config directory, not
the process working directory.

## gateway.yaml

```yaml
bind: http://127.0.0.1:8787
token_file: ~/.secrets/confluente.key
default_model: auto
ledger_dir: ledger
incidents: true
stats_window_days: 1
dry_run: false
price_ttl_days: 7
auth_mode: both
subscription_mode: auto
classifier_subscription: off
subscription_quota_limit: 0
subscription_utilization_limit: 0.95
provider_failure_limit: 3
provider_quarantine_seconds: 60
```

### `bind`
Listen address. Default `http://127.0.0.1:8787`.

!!! danger "Loopback is the security model"
    The gateway holds every configured provider key. A non-loopback bind
    exposes them to anyone who can reach the port, behind nothing but a shared
    static token. See [Security](../operations/security.md).

### `token_file`
Path to a file holding the bare gateway token. `~` expands; a relative path
resolves against the config directory. It wins over `token`. If the file cannot
be read, the gateway refuses to start. Keep it at mode `600`.

### `token`
The gateway token inline, used when `token_file` is not set. Prefer
`token_file`: `gateway.yaml` is tracked in git. The gateway refuses to start
while the token is empty or still the `local-only-token` placeholder.

Every auth mode requires this token. Clients send it as the bearer
(`ANTHROPIC_AUTH_TOKEN`), or in `X-Confluente-Token` when the bearer is a
subscription OAuth token.

### `default_model`
Global pin used when no `.force` file exists. `auto` (default) runs the two
drivers; any registry id forces that model.

### `ledger_dir`
Where the request log is written. Relative to the config directory, so
`ledger` means `config/ledger` no matter how the gateway was launched.

### `ledger_retention_days`
Days of rotated ledger files to keep. The current `requests.jsonl` rolls over
to `requests-YYYY-MM-DD.jsonl` at midnight UTC; older files are deleted at
startup and on each rollover. `0` never prunes. Default `30`.

### `stats_window_days`
Default replay window, in days, for [`GET /stats`](http-api.md#get-stats) when
the request carries no `?days=`. Clamped at read time to
`ledger_retention_days`, past which the files have been pruned. Default `1`.

### `dry_run`
When `true`, the gateway answers with its routing decision and writes a ledger
entry without calling any backend. No provider key needed. Default `false`.

### `price_ttl_days`
Age after which a fetched price is warned about at startup. Default `7`.

### `auth_mode`
`static` | `subscription` | `both` (default). See
[Subscriptions](../concepts/subscriptions.md#how-the-credential-flows).

### `subscription_mode`
`auto` (default) | `on` | `off`. `auto` enables zero-cost ranking for
subscription models when the `anthropic` provider is `auth: passthrough` **and**
the current request actually carries an OAuth-shaped bearer — a static
session has no way to reach the subscription leg, so it does not rank
`claude-*` as zero-cost and lose every routing tie to a model it can never
bill. `on` forces zero-cost ranking unconditionally, including for a static
session (that request will still 529 if it's actually routed there — `on`
is a deliberate override, not a promise of reachability); `off` never ranks
subscription models as zero-cost.

### `classifier_subscription`
Whether permission-classifier requests may use the subscription. Default `off`
— tiny frequent calls should not burn quota.

### `subscription_quota_limit`
Maximum subscription-billed requests per model per rolling five hours. `0`
disables the soft filter; the 429 quarantine remains the real backstop. Each
model it excludes is noted once in `incidents.jsonl` as `quota_soft_filter`.

### `subscription_utilization_limit`
Fraction (0-1) of Anthropic's reported 5-hour or 7-day subscription window
(`anthropic-ratelimit-unified-*` response headers) at which every subscription
model leaves routing until that window resets, or for ten minutes when no reset
time was sent. A `rejected` unified status trips it too. `0` disables it. Each
block is noted once in `incidents.jsonl` as `quota_utilization`.

### `provider_failure_limit`
Consecutive upstream errors tolerated per provider before the router skips
every model it serves for a cooldown. Default `3`; `0` disables the quarantine
(each failing request still fails over to another provider once).

### `provider_quarantine_seconds`
Provider quarantine cooldown in seconds, used when the upstream sent no
`Retry-After`. Default `60`.

### `max_concurrent_requests`
Maximum simultaneous `/v1/messages` requests. Requests beyond this are
answered `429` rather than queued, so a runaway client cannot drive unbounded
upstream spend. `0` disables the cap. Default `8`.

### `affinity`
Session affinity — see [Routing](../concepts/routing.md#session-affinity).
Default `off`. When on, a model that served the current conversation recently
is ranked with the warm part of the prompt at its cache-hit rate, so the router
does not abandon it for a marginally cheaper rival and pay a cold re-prefill.

### `affinity_ttl_seconds`
How long after serving a conversation a model is presumed to still hold its
prefix in cache. Default `300`. Provider cache lifetimes are short or
undocumented; measure with the ledger's `cache_read_tokens` before raising it.

### `switch_min_prefix_tokens`
Smallest estimated prompt for which affinity applies. Default `20000`. Below it
a cold start costs little in money or time, so plain cheapest-wins is kept.

### `logging`
Where the operational log goes: `console`, `file`, `journald`, `syslog`
(local, UDP, TCP or TLS) and `json`, in any combination, each with its own
level. Anything a sink fails to deliver goes to a fallback text file,
`confluente.log` in the ledger directory by default (`fallback: off`
disables it).

```yaml
logging:
  level: info
  sinks:
    - type: journald
    - type: syslog
      target: tls://logs.example.lan:6514
      ca_file: /etc/pki/rsyslog/ca.pem
      incidents: true
```

Absent: `journald` when systemd started the gateway with its output on the
journal, `console` otherwise. Every key is described in
[Logging](../operations/logging.md).

## providers.yaml

A map of provider name to definition. The name is what `models.yaml` references
in its `provider` field.

```yaml
deepseek:
  api_base: https://api.deepseek.com/anthropic
  wire: anthropic
  key_env: DEEPSEEK_API_KEY

zai:
  api_base: https://api.z.ai/api/anthropic
  wire: anthropic
  key_file: ~/.secrets/zai.key

anthropic:
  api_base: https://api.anthropic.com
  wire: anthropic
  auth: passthrough
  key_env: ANTHROPIC_API_KEY
```

### `api_base`
Base URL. **The suffix convention differs by wire**, and getting it wrong
produces confusing 404s:

- `wire: openai` — the client appends `/v1/chat/completions`, so the base must
  **not** include `/v1`. Use `https://openrouter.ai/api`.
- `wire: anthropic` — the client appends `/v1/messages`, so the base includes
  whatever prefix the provider requires: `https://api.z.ai/api/anthropic`,
  `https://api.deepseek.com/anthropic`,
  `https://api.moonshot.ai/anthropic`.

### `wire`
`openai` (Chat Completions, translated) or `anthropic` (Messages, relayed).

### `auth`
`key` (default), `passthrough`, or `none`. Passthrough forwards the client's
OAuth bearer upstream; the provider key remains the fallback when the client
sent none. `none` is for an unauthenticated local endpoint — a local Ollama
server validates no API key — and sends no `Authorization` header at all; see
[Local models (Ollama)](#local-models-ollama) below.

### `key_env` / `key_file`
See [Installation](../getting-started/installation.md#providing-api-keys).
`key_file` wins where both are set. `~` expands to `$HOME`.

### `sanitize_schema`
Default `false`. Whether the `anthropic` wire rewrites tool `input_schema`
patterns before relaying them. Claude Code's tools ship ECMA-flavored regexes
— the Artifact tool carries `^[^\0]*$` — and a provider that compiles every
pattern refuses them: DeepSeek answers
`Invalid schema for function 'Artifact': "^[^\0]*$" is not a "regex"` and
fails the request (a pattern under `items` inside an `anyOf` gets the
`is not valid under any of the schemas listed in the 'anyOf' keyword`
wording instead). The sanitizer maps `\0` to `\x00` and drops patterns with no
portable spelling, leaving a schema without patterns byte-identical. Set it on
providers whose validator rejects the client's patterns (DeepSeek —
live-probed 2026-09-21; Anthropic, Z.ai, Kimi and Qwen take them unchanged).

### `backfill_thinking`
Default `false`. When set, the `anthropic` wire adds an empty `thinking` block
to each assistant turn that has a `tool_use` block but no thinking. DeepSeek
runs thinking mode even when the request has no `thinking` field, and it
fails any such turn with `The content[].thinking in the thinking mode must be
passed back to the API`. Claude Code drops thinking from history on older
turns, after recovering from a signature rejection, and on turns another
provider answered after an `auto` re-route. `strip_thinking: false` only keeps
the blocks the client sent, so it can't restore those. An empty block passes
the check and thinking stays on. Text-only turns need no block and are left
alone (live-probed 2026-09-22). The caller's request is restored after
serialization, so a failover to another provider sends the client's own
history.

### `anthropic_headers`
Default `true`. Whether the `anthropic` wire replays the client's `x-app`,
`anthropic-beta` and `anthropic-version` headers upstream. These headers make
the request look like Claude Code talking to Anthropic; a provider with its
own validator can reject a value it does not recognize. Set `false` for a
provider that 400s on an unexpected header.

### `strip_tool_choice`
Default `false`. Whether the `anthropic` wire drops `tool_choice` from the
outbound body. For a provider that does not support forcing or disabling
individual tools.

### `strip_metadata`
Default `false`. Whether the `anthropic` wire drops `metadata` (e.g.
`user_id`) from the outbound body.

### `strip_cache_control`
Default `false`. Whether the `anthropic` wire strips `cache_control` from the
system prompt and every message's content blocks before relay. Claude Code
marks a cache breakpoint on essentially every session; prompt caching is an
Anthropic-account feature a third-party endpoint has no reason to implement.

### `synthesize_signatures`
Default `false`. Whether the `anthropic` wire synthesizes an empty
`signature`/`signature_delta` for any `thinking` block the upstream closes
without one. For a provider whose thinking support is partial.

### `inline_tool_calls`
Default `false`. Whether the `anthropic` wire converts a tool call the model
serialized as a `text` block into a real `tool_use` response. Small local
models advertising `tools` (qwen2.5-coder on Ollama, caught live 2026-09-23)
answer a tool-capable prompt with
`{"name": "Bash run a shell command", "arguments": {…}}` as plain text,
which Claude Code reads as a malformed tool call
(`{"name": "None", "arguments": null}`). The conversion is conservative: it
only fires when the request carried tools, the message is exactly one text
block, and the emitted name resolves to one of those tools (exact match, or
the name up to the first whitespace, or the longest defined name that
prefixes it) — an ordinary JSON answer is never rewritten. Works on the
streaming and the non-streaming path; `stop_reason` is forced to
`tool_use`.

It also converts Qwen's tagged form,
`<function=NAME><parameter=KEY>value</parameter></function>`, when a
`<tool_call>` wrapper tag is missing (Qwen3-Coder on Colibri, caught live
2026-12-16). Prose before the calls is kept as text. Nothing is converted
unless the calls start on their own line outside a code fence, run to the end
of the answer, name defined tools, carry every required parameter and fit the
declared types.

The answer is buffered until it is complete; `message_start` and `ping` events
are still relayed as they arrive, so a slow local model does not look like a
dead connection.

All four flags above are restored after serialization the same way
`strip_thinking`/`backfill_thinking`/`sanitize_schema` are: the caller's
request survives intact for a failover re-route to a provider with different
settings. `inline_tool_calls` mutates nothing on the outbound request; it
only rewrites the upstream's answer.

## Local models (Ollama)

A local Ollama server (>= 0.14; probed against 0.32) speaks a subset of the
Anthropic Messages API at `/v1/messages`, so it takes the `anthropic` wire —
no translation layer, same relay every cloud anthropic-wire provider uses.
It needs a provider block and a model entry. `providers.yaml` ships the
`ollama` provider; `templates/local-coders/` in the source tree has a ready
model entry, the matching Modelfile and a Claude Code agent.

```yaml
# providers.yaml
ollama:
  api_base: http://localhost:11434
  wire: anthropic
  auth: none
  strip_tool_choice: true
  strip_metadata: true
  strip_cache_control: true
  synthesize_signatures: true
  inline_tool_calls: true
```

```yaml
# models.yaml
- id: ollama-local
  provider: ollama
  upstream: qwen3:8b        # ollama pull qwen3:8b; ollama list to see the tag
  context: 32768             # ollama show qwen3:8b for the real number
  auto_eligible: false
  caps: [tool-use:basic]
  prices: { cost_in: 0.0, cost_out: 0.0 }
```

Two things make a local model different from every other entry in the
registry:

- **`upstream`** — the model name *Ollama* knows, when it differs from the
  registry `id` (see below). A local pull keeps its own tag (`qwen3:8b`); the
  registry id is a stable name the gateway advertises regardless of which tag
  is behind it.
- **`auto_eligible: false`** — a `$0`-priced model wins the cost-ranked driver
  every time, so without this the model would take over `auto` routing the
  moment it's registered. `false` still advertises it in `/v1/models` and
  still lets an explicit pin (a wrapper, `/model <id>`, the `force` CLI, or
  `default_model`) reach it — it only drops out of the ranked candidate list.
  Flip it to `true` once you actually want `auto` to consider it.

`auth: none` sends no key and no `Authorization` header — safe for a loopback
`api_base`, unsafe for anything else; the gateway warns at startup if
`api_base` is not loopback. The other flags shown above default to the
cautious side for a server whose Anthropic compatibility is a documented
subset, not the real thing — `tool_choice`, `metadata` and `cache_control`
are outside what Ollama's docs list as supported, and its thinking support is
"basic". Flip a flag off once a live request proves the server tolerates that
field.

## Local models (Colibri)

[Colibri](https://github.com/JustVugg/colibri) runs large Mixture-of-Experts
models on CPU and GPU together and serves the Anthropic Messages API itself.
Start it, then uncomment the `colibri` provider and the `colibri-coder` model,
or use the ready preset in `templates/local-coders/`, which has the provider,
the model entry, a start script and a Claude Code agent:

```sh
COLI_VULKAN=1 coli serve --model ~/colibri-models/qwen3-coder-q3 \
    --ctx 32768 --ram 12 --queue-timeout 60
```

- `upstream` must be the id that `curl localhost:8000/v1/models` reports; any
  other name gets a 404.
- `context` must not exceed `--ctx`. A streaming prompt that is too long comes
  back as an error inside a successful stream, so the gateway cannot fail over.
- One process serves one model and one request at a time. When its queue is
  full it answers 429 and the gateway fails over to the next candidate, which
  may be a paid one.
- Without `COLI_VULKAN=1` the GPU stays unused and a short request can take
  two minutes. With it, Colibri fills a 6 GB card; do not run Ollama beside it.

To use it for a Claude Code subagent, set `model: colibri-coder` in the agent
file and keep the tool list to one or two tools.

## models.yaml

A list. Order is irrelevant to routing.

```yaml
- id: deepseek-v4-flash
  provider: deepseek
  key_file: ~/.secrets/deepseekv4flash.key
  context: 1000000
  quality: 10
  caps: [tool-use:basic, thinking, coding, speed:fast]
  prices:
    cost_in: 0.44
    cost_out: 1.32
    cache_hit_in: 0.014
    off_peak_in: 0.22
    off_peak_out: 0.66
    off_peak_cache_hit_in: 0.007
    peak_windows_utc:
      - { start: 1, end: 4, days: weekdays }
      - { start: 6, end: 10, days: weekdays }
```

### `id`
Registry id. Reported to clients, and sent upstream when `upstream` is unset —
so with no `upstream`, it must be the provider's real model name.

### `upstream`
The model name the upstream itself knows, when it differs from `id`. Unset
means they're the same (the historical behavior). For local models: the
registry `id` the gateway advertises can stay stable while `upstream` names
whatever tag you actually pulled.

### `provider`
Key into `providers.yaml`. A model whose provider is not configured is silently
ineligible.

### `context`
Context window in tokens. Filter:
`context >= estimated_prompt + max_tokens`.

### `caps`
Capability tags. Routing consults only `tool-use:basic`,
`tool-use:reliable`, `thinking` and `vision`. Others (`coding`,
`speed:fast`, …) are documentation for now.

### `quality`
Preference weight in the cost driver; default `1.0`. Ranking uses
`cost / quality`, so above `1.0` makes a model *cheaper to the router* without
changing what it actually costs. Values at or below `0.01` are clamped. See
[Routing](../concepts/routing.md#the-quality-weight).

### `prices`
The seed price matrix. Overwritten in `prices.json` by `prices update` —
see [Pricing](../concepts/pricing.md). Legacy flat `cost_in`/`cost_out` at the
model level still work but are superseded by this block.

### `thinking`
How the model handles the Anthropic `thinking` parameter, on the `anthropic`
wire only:

| Value | Behavior |
|---|---|
| `flexible` (default) | Accepts enabled or disabled |
| `always_on` | Rejects `thinking: disabled` (Z.ai GLM, error 1210) |
| `requires_on` | Rejects `thinking: disabled` (Kimi K2.7/K2.6, 400) |

The latter two get classifier requests rewritten — see
[Classifier requests](../concepts/classifier.md).

### `or_slug`
OpenRouter slug, used only as a price fallback.

### `key_file`
Per-model key file, overriding the provider's. Useful where one provider
account holds separate keys per model.

### `subscription`
Eligible for zero-cost ranking in subscription mode.

### `disabled`
Registered but off: never advertised by `/v1/models`, never chosen by `auto`.
An explicit pin still reaches it — the way to park a model without deleting its
configuration.

### `auto_eligible`
Default `true`. Whether the two-driver `auto` router may pick this model.
Unlike `disabled`, an ineligible model still appears in `/v1/models` and is
still reachable by an explicit pin — this only removes it from the ranked
candidate list. Exists for `$0`-priced local models: without it, a free model
would win `auto`'s cost ranking on every request the moment it's registered.
See [Local models (Ollama)](#local-models-ollama).

## prices.overrides.yaml

Optional. Anything here wins over fetched data permanently and is never
considered stale.

```yaml
glm-5.3:
  cost_in: 0.29
  cost_out: 1.14
```

---

## dashboard.yaml

Read only by [`confluente-dashboard`](../operations/dashboard.md); the gateway
never reads this file. It lives in the same config directory, next to
`gateway.yaml`. A missing file means the dashboard runs on defaults — but it
still refuses to start without a token.

```yaml
bind: http://127.0.0.1:8788
token_file: ~/.secrets/confluente-dashboard.key
gateway_url: ""
gateway_token_file: ""
poll_seconds: 5
window_days: 7
read_only: true
```

### `bind`
Listen address. Loopback by default, for the same reason the gateway's is: the
token is the whole authentication boundary, and this surface serves the
instance's entire spend history. A non-loopback bind needs TLS in front of it.

### `token_file`
File holding the bare dashboard token; wins over `token:`. **Use a different
secret from the gateway's** — the browser holds this one in a cookie, which is
a weaker place than a shell environment variable, and a cookie leak must not
hand out the credential that spends money. The dashboard refuses to start on a
token shorter than 16 characters, and warns when the file is group- or
other-readable.

### `token`
Inline token. Leave empty and use `token_file`: `dashboard.yaml` is tracked in
git and installed into `/etc`.

### `gateway_url`
Gateway to poll for live state. Empty means the gateway's own `bind:` from
`gateway.yaml`, which is right whenever both run on this machine.

### `gateway_token_file`
File holding the token presented to the gateway's authenticated `/stats`.
Empty means the gateway's own `token_file`, which is the usual arrangement.

### `poll_seconds`
Seconds between gateway polls. Every connected browser is fed from one poll,
so this bounds the load on the gateway regardless of how many tabs are open.
Default `5`.

### `window_days`
Default replay window for the report. Bounded in practice by
`ledger_retention_days`. Default `7`.

### `read_only`
Reserved. The dashboard exposes no mutating endpoint today; this is the
explicit statement of that, so a future control surface has to check it rather
than appearing silently. Default `true`.

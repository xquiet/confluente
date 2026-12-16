# Troubleshooting

## Claude Code ignores the gateway

Almost always `ANTHROPIC_API_KEY` being set. That makes Claude Code talk to
Anthropic directly — silently, and at full price.

```sh
env | grep -i anthropic
```

You want `ANTHROPIC_AUTH_TOKEN`, and no `ANTHROPIC_API_KEY`. The
[wrappers](../getting-started/wrappers.md) get this right.

Also check `ANTHROPIC_BASE_URL` has **no trailing slash**.

## `auto` is missing from the model list

```sh
export CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1
```

Without it, Claude Code never calls `/v1/models`.

## 401 authentication_error

The gateway token is missing or does not match. The gateway reads it from
`token_file:` in `gateway.yaml` (default `~/.secrets/confluente.key`), or from
`token:` when no file is set.

With a static token, the bearer must equal it:

```sh
[ "$ANTHROPIC_AUTH_TOKEN" = "$(cat ~/.secrets/confluente.key)" ] && echo match
```

In a subscription session the bearer is the OAuth token, so the gateway token
must arrive in `X-Confluente-Token`:

```sh
export ANTHROPIC_CUSTOM_HEADERS="X-Confluente-Token: $(cat ~/.secrets/confluente.key)"
```

The bearer itself must be an OAuth token (`sk-ant-oat01-…`); an API key
(`sk-ant-api01-…`) is not one. Mint one with `claude setup-token`.

## 403 permission_error: "subscription passthrough is single-user"

The request carried a subscription OAuth bearer and came from another machine.
A subscription is forwarded only for a client on the gateway's own host. Reach
the gateway through an SSH tunnel, or use the static token so the request
bills a provider API key. See
[Subscriptions](../concepts/subscriptions.md).

## 529: "no model satisfies derived requirements"

The message names what was required:

```
no model satisfies derived requirements [tool-use:reliable, vision] with context >= 260096 tokens
```

Check, in order:

1. Does any model's `caps` list contain **all** those tags?
2. Is any such model's `context` at least that number?
3. Is its `provider` actually present in `providers.yaml`?
4. Is it `disabled: true`?
5. Is it quarantined right now after a 429? Wait for `Retry-After`, or check
   `failovers` in recent ledger entries.
6. Is its **provider** quarantined? After `provider_failure_limit` consecutive
   upstream errors from one provider, every model it serves is skipped for
   `provider_quarantine_seconds`. When every provider has failed recently,
   this 529 is the symptom — recent ledger lines with `failovers` populated
   and a provider you cannot pin the failure to confirm it.

A 400 from upstream does *not* fail over — it is treated as a request-shape
problem and surfaces as an error instead of being replayed against every
provider.

The context number is `estimated_prompt + max_tokens` — a large `max_tokens`
can push a request past a window the prompt alone fits in comfortably.

## 529: "no price data for any candidate model"

Capable models exist, but none has a usable price.

```sh
confluente prices update
```

If a provider's page cannot be parsed, pin the price by hand in
`config/prices.overrides.yaml` — overrides win and never go stale.

## 529 naming a key file

```
routed to 'glm-5.3' but no key for provider 'zai' (key_file '~/.secrets/zai.key' empty)
```

Exactly what it says. The gateway never falls back silently — a configured key
source that does not work is an error.

```sh
ls -l ~/.secrets/zai.key
wc -c ~/.secrets/zai.key    # 0 means empty
```

## "Classifier unavailable - blocking for safety"

Claude Code's auto mode could not parse a verdict. Check the routed model:

```sh
jq -c 'select(.classifier==true) | {ts, model, output_tokens}' \
  config/ledger/requests.jsonl | tail -5
```

Common causes:

- The model lacks `tool-use:reliable`, so it should not have been picked at
  all — classifier requests require that tier.
- The model needs a `thinking` policy it is not declared with. Z.ai GLM needs
  `always_on`; Kimi K2.7/K2.6 need `requires_on`. Without it, thinking is left
  disabled and the upstream rejects the request with a 400.
- `output_tokens` at or near the thinking budget means the verdict never had
  room. That should be handled automatically — if it is not, the model's
  `thinking` policy is probably mislabeled.

Background in [Classifier requests](../concepts/classifier.md).

## Requests are slower than expected

Check `latency_ms` in the ledger and which model actually served:

```sh
jq -c '{model, latency_ms, price_tier}' config/ledger/requests.jsonl | tail -20
```

The router optimizes cost, not latency, and does so deliberately: adding a
latency driver would make routing depend on transient network conditions and
therefore unpredictable. If a specific model is consistently too slow, either
pin something else or lower its `quality`.

## Prices look wrong

```sh
jq '.entries["glm-5.3"]' config/prices.json
```

Look at `source` and `fetched_at`. `source: seed` means it has never been
fetched. A stale `fetched_at` with no error from the last `prices update`
usually means the page shape changed and the fetcher silently found nothing —
"kept previous" in that command's output.

Pin it and move on:

```yaml
# config/prices.overrides.yaml
glm-5.3:
  cost_in: 0.29
  cost_out: 1.14
```

## Upstream 400 on the anthropic wire

The three known-and-handled cases:

| Upstream message | Cause | Handled by |
|---|---|---|
| `tool_choice: Input should be an object` | Client sent the string shorthand | `NormalizeToolChoice` |
| `Invalid \`signature\` in \`thinking\` block` | Client-synthesized thinking in history | `StripThinkingBlocks` |
| `system: Input should be a valid array` | An explicit null where the field should be absent | `WhenWritingNull` on the optionals |

A *new* 400 usually means the provider changed shape. The error body is relayed
truncated to 300 characters, which is normally enough to identify it.

## Build fails with a distribution SDK

With an SDK built from source by a Linux distribution, the usual causes are NuGet signature verification, or the apphost pack:

```sh
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false
```

`<UseAppHost>false</UseAppHost>` is already set in the csproj. Both are
explained in [Installation](../getting-started/installation.md#build-notes-for-source-built-distro-sdks).

## Seeing the decision without spending

Set `dry_run: true` and replay the request shape. The gateway answers with the
model, reason and cost estimate, and calls nothing.

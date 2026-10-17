# Subscriptions

A Claude Pro or Max subscription is already paid for. At the margin, a request
it covers costs nothing — which, to a router whose second driver is cost, makes
it the obvious first choice.

Confluente supports this by forwarding the client's own OAuth token upstream,
so the request bills against your subscription instead of an API key.

## Setup

1. Mint an OAuth token:

    ```sh
    claude setup-token
    ```

2. Configure the `anthropic` provider for passthrough:

    ```yaml
    anthropic:
      api_base: https://api.anthropic.com
      wire: anthropic
      auth: passthrough
      key_env: ANTHROPIC_API_KEY   # pay-as-you-go fallback
    ```

3. Mark the eligible models:

    ```yaml
    - id: claude-sonnet-5
      provider: anthropic
      subscription: true
      caps: [tool-use:reliable, thinking, vision]
      context: 200000
    ```

4. Launch with the subscription wrapper:

    ```sh
    ccclaude   # or: ccsub
    ```

    It unsets `ANTHROPIC_AUTH_TOKEN` and `ANTHROPIC_API_KEY`, so Claude Code
    authenticates with its own OAuth credential.

## How the credential flows

The gateway recognizes an OAuth bearer purely by its `sk-ant-oat01-` prefix. It
verifies nothing against Anthropic — on a loopback bind the trust model is
identical to the static token. An upstream 401 maps straight back to the
client.

| `auth_mode` | Accepts |
|---|---|
| `static` | Only a bearer equal to `token:` in `gateway.yaml` |
| `subscription` | Only an OAuth bearer |
| `both` (default) | Either |

When the provider is `auth: passthrough`:

- if the client sent an OAuth bearer, it is forwarded upstream and the request
  bills as `subscription`;
- if it did not, the provider's own key is used and the request bills as
  `usage`.

The ledger records `auth: passthrough` and `auth_fp`, a SHA-256 fingerprint of
the token. The token itself is never logged.

Two `anthropic-beta` flags are merged into every upstream request, because
subscription tokens are rejected with a 401 without them:
`oauth-2025-04-20` and `claude-code-20250219`. Client-supplied values are kept
and win; the required flags are appended only when missing.

## Zero-cost ranking

```yaml
subscription_mode: auto   # auto | on | off
```

`auto` — the default — turns zero-cost ranking on when the `anthropic` provider
uses `auth: passthrough`. `on` and `off` force it.

While it is on, a model that is `subscription: true` prices at `0.0` in the
ranking and therefore wins any capability-equivalent comparison. Its configured
prices remain the pay-as-you-go rates, used for `auth: key` requests and
recorded in the ledger.

## Not burning quota on classifiers

```yaml
classifier_subscription: off   # the default
```

Claude Code's permission classifiers fire constantly and are tiny. Sending them
to the subscription would spend a scarce, shared quota on requests a cheap
model handles fine. By default they skip the subscription path entirely and
route by ordinary cost.

## Quota management

The real quota is shared with claude.ai and invisible to the gateway. Two
mechanisms cope with that, both per model.

### Soft filter — a depletion estimate

```yaml
subscription_quota_limit: 50   # per model, per rolling 5 hours; 0 = off
```

The tracker counts subscription-billed requests in a rolling five-hour window,
rebuilt from the ledger on startup so a restart does not forget. Once a model
hits the limit it drops out of the candidate set and routing falls through to
paid models.

This is an estimate, deliberately conservative. It cannot see what claude.ai
has already spent.

### Hard backstop — 429 quarantine

When the upstream answers 429, that model is quarantined for `Retry-After`
seconds and the router runs again immediately, excluding it. Exactly one retry.

Quarantine is per **model**, never per provider: Opus can throttle while Haiku
keeps working, and taking the whole provider out would be a self-inflicted
outage.

## Observability

Anthropic sends utilization headers on subscription responses; the gateway
harvests them into the ledger:

| Ledger field | Header |
|---|---|
| `unified_5h_utilization` | `anthropic-ratelimit-unified-5h-utilization` |
| `unified_7d_utilization` | `anthropic-ratelimit-unified-7d-utilization` |
| `unified_overage_status` | `anthropic-ratelimit-unified-overage-status` |

They are null when absent — an unparseable quota header never fails a request.

```sh
jq -c 'select(.billing=="subscription") | {ts, model, unified_5h_utilization}' \
  config/ledger/requests.jsonl | tail -5
```

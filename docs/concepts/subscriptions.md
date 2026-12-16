# Subscriptions

A Claude Pro or Max subscription is already paid for. At the margin, a request
it covers costs nothing — which, to a router whose second driver is cost, makes
it the obvious first choice.

Confluente supports this by forwarding the client's own OAuth token upstream,
so the request bills against your subscription instead of an API key.

!!! danger "One subscription, one user"
    A Claude subscription covers the person who bought it. Anthropic's usage
    policy forbids providing access to Claude through "services that route
    requests through consumer subscriptions", and the Claude Code legal page
    forbids intermediating Claude.ai credentials on behalf of other users.

    Subscription passthrough is therefore for **you, on your own machine, with
    your own login**. Do not put a passthrough gateway in front of a team, a
    household, or customers. For shared use, give the `anthropic` provider an
    API key (`auth: key`), which is billed under Anthropic's commercial terms.

    The gateway enforces the machine boundary: an OAuth bearer is forwarded
    only when the connection comes from loopback. From any other address the
    request is refused with a 403 and an `auth_rejected` incident, whatever
    the bind and `auth_mode` say. An SSH tunnel
    ([Security](../operations/security.md)) arrives on loopback and keeps
    working. It cannot tell two people on the same machine apart; that part
    remains your responsibility.

    Anthropic also states that it does not support routing Claude Code to
    non-Claude models through a gateway. That is the whole point of this
    project, so expect no help from Anthropic when a non-Claude route
    misbehaves. This page is a description of the software, not legal advice;
    read the current [Consumer Terms](https://www.anthropic.com/legal/consumer-terms),
    [Usage Policy](https://www.anthropic.com/legal/aup) and
    [Claude Code legal page](https://code.claude.com/docs/en/legal-and-compliance)
    yourself.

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

The gateway recognizes an OAuth bearer by its `sk-ant-oat01-` prefix. The prefix
is public, so it only tells the gateway where the request may go; it never
authenticates the client. Every mode requires the gateway token. A subscription
session's `Authorization` header already carries the OAuth bearer, so the gateway
token travels in a second header, `X-Confluente-Token`. The wrappers set it; by
hand:

```sh
export ANTHROPIC_CUSTOM_HEADERS="X-Confluente-Token: $(cat ~/.secrets/confluente.key)"
unset ANTHROPIC_AUTH_TOKEN   # it would displace the OAuth bearer
```

The gateway does not check the OAuth bearer with Anthropic. If it is expired or
invalid, the upstream 401 maps straight back to the client.

A bearer is only accepted from a loopback connection (see the warning at the
top of this page). On a non-loopback bind, remote clients can still use the
static token and the provider's API key; they cannot use a subscription.

| `auth_mode` | Accepts |
|---|---|
| `static` | The gateway token as the bearer |
| `subscription` | An OAuth bearer, plus the gateway token in `X-Confluente-Token` |
| `both` (default) | Either arrangement |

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

The real quota is shared with claude.ai. Anthropic reports how much of it is
spent on every subscription response; three mechanisms act on that.

### Real-quota filter — the reported utilization

```yaml
subscription_utilization_limit: 0.95   # fraction of the 5h or 7d window; 0 = off
```

Each subscription response carries the account-wide 5-hour and 7-day
utilization. Once either reaches the limit, or the unified status reads
`rejected`, every subscription model drops out of routing until that window's
reset time. With no reset header the block lasts ten minutes, then one request
refreshes the reading. The switch is written once to `incidents.jsonl` as
`quota_utilization`.

### Soft filter — a depletion estimate

```yaml
subscription_quota_limit: 0   # per model, per rolling 5 hours; 0 = off
```

The tracker counts subscription-billed requests in a rolling five-hour window,
rebuilt from the ledger on startup so a restart does not forget. Once a model
hits the limit it drops out of the candidate set and routing falls through to
paid models.

This is an estimate, deliberately conservative. It cannot see what claude.ai
has already spent, and a fixed count trips early when several sessions run in
parallel — prefer the real-quota filter. Each model it excludes is written once
to `incidents.jsonl` as `quota_soft_filter`.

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

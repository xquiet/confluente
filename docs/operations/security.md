# Security

## The threat model

Confluente is designed for **one trusted user on one machine**. It binds to
loopback and holds every configured provider key in memory. That is the entire
security model, and it is sound only while the bind stays on `127.0.0.1`.

!!! danger "Binding to a non-loopback address"
    A gateway on `0.0.0.0` exposes every provider key you have configured to
    anyone who can reach the port, behind nothing but a shared static token.
    There is no rate limiting, no per-client accounting, no audit trail beyond
    the ledger, and no revocation short of editing the config and restarting.

    If you need remote access, terminate TLS and authenticate in front of it —
    an SSH tunnel is the simplest correct answer:

    ```sh
    ssh -N -L 8787:127.0.0.1:8787 you@gateway-host
    ```

## Key handling

**Keys never live in configuration files.** `providers.yaml` and `models.yaml`
name a *source* — a file path or an environment variable — never a value. They
are safe to commit; a leaked config leaks nothing but your topology.

```sh
mkdir -p ~/.secrets && chmod 700 ~/.secrets
printf '%s' 'sk-…' > ~/.secrets/provider.key
chmod 600 ~/.secrets/provider.key
```

Key files are read **per request**, so rotation is a file write with no
restart, no window where the old key is still in use, and no need to interrupt
a session.

**Keys are never logged.** Error messages name the *source* of a key and never
its value:

```
key_file '~/.secrets/zai.key' empty
```

**Passthrough tokens are fingerprinted.** A subscription OAuth bearer is
forwarded upstream but recorded in the ledger only as a SHA-256 digest
(`auth_fp`) — enough to distinguish two sessions, useless for authenticating as
one.

A patch that prints a token, even at debug level, will be rejected. See
[Contributing](../project/contributing.md#security).

## What the ledger contains

No prompts, no completions, no key material.

It does record request shape over time: sizes, models, timing, cost. That is
metadata, and metadata is not nothing — it is a fair record of when you work
and on roughly what scale. It is git-ignored by default. Treat it as you would
a shell history file.

## Trust boundaries

**The gateway token is required in every mode.** A subscription client sends it
in `X-Confluente-Token`, because its `Authorization` header carries the OAuth
bearer. An OAuth bearer alone gets a 401.

**The gateway does not verify OAuth tokens.** It recognizes a subscription
bearer by its `sk-ant-oat01-` prefix, which is public and is used only to route
the request. Upstream Anthropic does the actual verification, and a 401 maps
back to the client.

**Subscription bearers are loopback-only.** Whatever the bind, an OAuth bearer
is forwarded only when the TCP peer is this machine; any other source gets a
403 and an `auth_rejected` incident. A subscription is licensed to one person,
and this keeps a gateway on a wider bind from becoming a shared front for it.
See [Subscriptions](../concepts/subscriptions.md).

**Upstream responses are relayed, not sanitized.** The gateway rewrites model
ids, and buffers and cleans classifier verdicts — nothing else. Model output
reaches Claude Code as the provider sent it, which is the same trust position
you are in when calling that provider directly.

**Provider keys are not isolated from each other.** Any request that routes to
a provider uses that provider's key. There is no per-request scoping. A model
you would rather not have used should be `disabled: true`, not merely
unpopular.

## Reducing exposure

- Give each provider its own key with the narrowest scope its dashboard
  offers; use per-model `key_file` where a provider supports separate keys.
- Set spending limits on the provider side. The gateway estimates cost; it does
  not enforce a budget.
- Set `subscription_quota_limit` to bound how much of a shared subscription
  quota the gateway will spend before falling through to paid models.
- Review the ledger for models you did not expect to see.

## Reporting a vulnerability

Email me@matteopasotti.it. Please do not open a public issue for a
security problem before it is fixed.

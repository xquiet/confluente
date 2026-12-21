# Dashboard

`confluente-dashboard` is a local web view of what the gateway did: requests
served, what each cost, which provider and model handled it, how long it took,
and every operational issue it hit.

It ships as a **separate package** (`confluente-dashboard`) and runs as a
**separate process on its own port**. The gateway does not serve it, does not
depend on it, and behaves identically whether or not it is installed.

## Why it is separate

The gateway's port is the one holding every provider key. Adding static file
serving, a browser session and a cookie to that process would widen the thing
with the keys in it; a second process that only reads files and polls one
endpoint does not. The dashboard holds no provider key, never writes the
ledger, and exposes no endpoint that changes what the gateway does.

## Setup

The dashboard needs **its own token**, separate from the gateway's:

```sh
openssl rand -hex 24 > ~/.secrets/confluente-dashboard.key
chmod 600 ~/.secrets/confluente-dashboard.key
```

Then point `dashboard.yaml` at it — the file sits next to `gateway.yaml` in
the same config directory:

```yaml
token_file: ~/.secrets/confluente-dashboard.key
```

The dashboard refuses to start on a token shorter than 16 characters (an
absent one included), for the same reason the gateway refuses an empty or
default one: every local process can reach a loopback port, so the token is
the whole authentication boundary, and sign-in is an unthrottled yes/no
oracle. It also warns when the token file is readable by anyone but its owner.

!!! warning "Not the gateway token"
    Use a different secret. The browser holds the dashboard token in a cookie,
    which is a weaker place than a shell environment variable — a cookie leak
    must not hand out the credential that spends money.

Then run it:

```sh
systemctl --user enable --now confluente-dashboard
# or, in the foreground:
confluente-dashboard
```

and open <http://127.0.0.1:8788>. Paste the token once; it is exchanged for a
session cookie.

## What it shows

| Panel | Source | Answers |
|---|---|---|
| Status strip | live | Is the gateway up? Pinned to a model? In dry run? |
| Alerts | live | Which providers or models are benched right now; subscription quota reached |
| Stat tiles | files | Requests, spend, p95 latency, incident count over the window |
| Where requests went | files | Which provider handled the traffic |
| How it was billed | files + live | Subscription vs paid API vs local |
| Activity | files | Requests, cost or tokens over time |
| Models | files + live | Per-model requests, cost, p50/p95, and whether it is benched |
| What went wrong | files | Incidents by kind, coloured by severity |
| Recent activity | files | The live tail — requests and incidents interleaved |
| Registry | live | Every model the router may choose, and why one is excluded |

Two sources, and the distinction matters when something is wrong:

- **Files** — `requests.jsonl` and `incidents.jsonl` in `ledger_dir`. This half
  works whether or not the gateway is running, so a dashboard opened *after* a
  crash still shows what led up to it.
- **Live** — the gateway's authenticated [`GET /stats`](../reference/http-api.md),
  polled every `poll_seconds`. Quarantines, subscription quota and the model
  registry exist only inside the running process.

When the gateway is down the status strip says so and the live panels empty;
the history stays.

## Configuration

`dashboard.yaml`, in the same directory as `gateway.yaml`:

| Key | Default | Meaning |
|---|---|---|
| `bind` | `http://127.0.0.1:8788` | Listen address |
| `token_file` | — | File holding the dashboard token; wins over `token:` |
| `token` | `""` | Inline token. Leave empty and use `token_file` |
| `gateway_url` | `""` | Gateway to poll. Empty = the gateway's own `bind:` |
| `gateway_token_file` | `""` | Token for `/stats`. Empty = the gateway's own `token_file` |
| `poll_seconds` | `5` | Seconds between gateway polls |
| `window_days` | `7` | Default replay window |
| `read_only` | `true` | Reserved; the dashboard exposes no mutating endpoint today |

In the usual both-on-this-machine case only `token_file` needs setting: the
gateway's bind and token are read from `gateway.yaml`.

## How live it is

The browser opens one `EventSource` (Server-Sent Events) and is pushed a fresh
snapshot each time the server polls. Every connected tab is fed from that one
poll, so the gateway sees a single caller at a fixed rate no matter how many
tabs are open. A polling fallback runs alongside it, which is also what
notices an expired session — `EventSource` reconnects on its own but cannot
surface a 401.

A hidden tab stops polling and catches up when you return to it.

## Security

The dashboard serves the instance's **entire spend history**, so treat its port
the way you treat the gateway's.

- **Loopback by default.** A non-loopback bind needs TLS in front of it: the
  session cookie travels over plain HTTP otherwise.
- **The token is the whole boundary.** Compared in constant time; an empty
  configured token authenticates nobody.
- **The session cookie is `HttpOnly` and `SameSite=Strict`** — script cannot
  read the token back out, and the browser never attaches it to a request
  another site caused.
- **Content-Security-Policy with no `unsafe-inline`.** The page has no inline
  script and no inline event handlers, and loads nothing from a CDN; Bootstrap
  is bundled in the package.
- **DNS-rebinding guard.** The same `HostGuard` the gateway uses — a loopback
  bind is not an origin boundary on its own.
- **No prompt content anywhere.** The dashboard can only show what the ledger
  records, which is structure and cost, never prompts or completions.
- **Signing out ends open streams.** `DELETE /api/session` clears the cookie
  and bumps a server-side epoch, so an SSE stream opened by another tab stops
  rather than outliving the session — a connection whose headers are already
  on the wire cannot observe a cleared cookie any other way.

Non-browser clients can send the token in `X-Confluente-Dashboard-Token` or as
a bearer instead of a cookie:

```sh
curl -s -H "X-Confluente-Dashboard-Token: $DASH_TOKEN" \
    'http://127.0.0.1:8788/api/overview?days=30' | jq
```

## API

The browser uses these; they are stable enough to script against.

| Endpoint | Returns |
|---|---|
| `GET /api/overview?days=N` | The whole view: report + live state, at one instant |
| `GET /api/report?days=N` | The file-replay half only |
| `GET /api/live` | The gateway-poll half only |
| `GET /api/stream?days=N` | SSE; an `overview` event per poll |
| `POST /api/session` | `{"token": "…"}` → session cookie |
| `DELETE /api/session` | Sign out |
| `GET /healthz` | Liveness; open, like the gateway's |

`/api/overview` is one request on purpose: panels that each fetched their own
slice would disagree with each other during a busy minute.

## Bundled web assets and the SBOM

Bootstrap's **CSS only** is vendored into the package rather than loaded from
a CDN; the JS bundle is deliberately not shipped, since the page drives every
interaction from its own ES modules and would otherwise carry ~80KB of
third-party script it never calls. A vendored copy cannot be patched by a
distro update, so what is bundled and at which version is recorded in a
CycloneDX SBOM that ships with the package:

```sh
jq '.components[] | select(.name=="bootstrap")' \
    /usr/share/doc/confluente/sbom/confluente-dashboard.cdx.json
```

It carries a SHA-256 for each shipped file, so an installed tree can be
verified file by file. Regenerate it from a checkout with `tools/sbom.sh`, and
check it in CI with `tools/sbom.sh --check` — which fails if a vendored asset
was changed without the manifest being updated in the same commit.

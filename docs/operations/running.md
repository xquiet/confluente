# Running

## From a checkout

```sh
./run.sh              # ./config
./run.sh /etc/confluente
```

`run.sh` sets the environment a source-built distro SDK needs, then launches
the gateway in the foreground.

## As a systemd user service

The gateway reads key files from your home directory, so it runs as **you** —
a user unit, not a system one.

```ini
# ~/.config/systemd/user/confluente.service
[Unit]
Description=Confluente LLM gateway
After=network-online.target

[Service]
Type=simple
ExecStart=/usr/bin/confluente /etc/confluente
Restart=on-failure
RestartSec=5

[Install]
WantedBy=default.target
```

```sh
systemctl --user daemon-reload
systemctl --user enable --now confluente
journalctl --user -u confluente -f
```

Under the unit, the gateway writes to the journal natively, with real
priorities and per-request fields: `journalctl --user -u confluente -p warning`
shows only problems, and `CONFLUENTE_MODEL=glm-5.3` filters by model. To send
the log to rsyslog or a JSON file as well, see [Logging](logging.md).

To keep it running when you are not logged in:

```sh
sudo loginctl enable-linger "$USER"
```

The RPM package installs this unit for you.

## Changing configuration

| Change | Requires restart? |
|---|---|
| `.force` pin | No — read per request |
| Key file contents | No — read per request |
| `prices.json` | Yes |
| `gateway.yaml`, `providers.yaml`, `models.yaml` | Yes |

Rotating a key is therefore just rewriting its file.

```sh
systemctl --user restart confluente
```

## Won't start: address already in use

A second instance on the same bind exits immediately with a one-line error;
the instance already holding it keeps serving. Find and stop the holder before
relaunching:

```sh
ss -tlnp | grep 8787      # who holds the port
pkill -f Confluente       # stop it (or: systemctl --user stop confluente)
```

## Health monitoring

```sh
curl -sf http://127.0.0.1:8787/healthz || echo "gateway down"
```

Returns `{"status":"ok"}`. Deliberately no version string: `/healthz` is the
one open endpoint, and there is no reason to fingerprint the build to an
unauthenticated caller.

It does not check upstream reachability — a healthy gateway with an expired
API key still answers `ok`, and fails on the first real request with a 529
naming the key source.

## Is it healthy?

`/healthz` answers "is the process up". For what it has actually been doing,
`GET /stats` is the one authenticated request that answers it:

```sh
curl -s -H "Authorization: Bearer $TOKEN" 'http://127.0.0.1:8787/stats?days=1' | jq '{
  uptime: .uptime_seconds,
  served: .requests.total,
  failovers: .requests.with_failover,
  p95_ms: .latency_ms.p95,
  spend: .cost_usd.actual,
  incidents: .incident_summary.by_kind,
  benched: .quarantine
}'
```

The three things worth looking at first:

- **`quarantine`** non-empty — a provider or model is benched right now, so
  traffic is routing somewhere more expensive than it should be.
- **`incident_summary.by_kind`** — `credit_exhausted` or `no_key` means an
  account needs attention; a large `failover` count means one provider is
  unreliable and everything is paying for it.
- **`cost_usd.actual` against `subscription_rows`** — a rising spend with a
  falling subscription count usually means the subscription quota filter has
  pushed traffic onto paid providers.

Full field reference: [HTTP API](../reference/http-api.md#get-stats).

For the same numbers in a browser, with history that survives a restart, the
[dashboard](dashboard.md) is a packaged web UI over this endpoint and the
ledger files.

## Keeping prices fresh

Prices decay. A weekly refresh matches the default TTL:

```cron
17 4 * * 1 /usr/bin/confluente prices update /etc/confluente >> ~/.local/state/confluente-prices.log 2>&1
```

Read the log occasionally — a redesigned pricing page shows up as "kept
previous", which is safe but means that model is now routing on data that is
quietly aging.

## Watching spend

```sh
jq -s 'map(.cost_actual // .cost_est) | add' config/ledger/requests.jsonl
```

More useful queries are in [Ledger format](../reference/ledger.md#queries).

## Upgrading

1. Stop the service.
2. Update the code or package.
3. Diff your config against the shipped examples — new settings appear there
   first.
4. Start, and check the startup lines for new stale-price warnings.
5. Confirm the version:

    ```sh
    dotnet run --project src/Confluente -- --version
    ```

Configuration is backward-compatible within a minor series: unknown keys are
ignored, and new settings have defaults matching the previous behavior.

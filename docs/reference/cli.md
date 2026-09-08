# Command line

```
confluente [<config-dir>]
confluente prices update [<config-dir>]
confluente force <model|auto> [<config-dir>]
confluente --version
```

From a source checkout, replace `confluente` with
`dotnet run --project src/Confluente --`.

`<config-dir>` defaults to `config`. Relative paths resolve against your
shell's working directory, not `dotnet run`'s — the gateway reads `$PWD` for
exactly this reason, so paths mean what you typed.

## Run the server

```sh
confluente                # ./config
confluente /etc/confluente
```

Startup prints the version, bind address, resolved config directory, and one
warning per stale price:

```
[confluente] 0.4.0 listening on http://127.0.0.1:8787 (config /etc/confluente)
[confluente] price for 'kimi-k3' is stale/unverified — run: dotnet run -- prices update
```

`./run.sh` wraps this with the environment a source-built distro SDK needs.

## `prices update`

Refreshes `prices.json` from the provider pricing pages, with OpenRouter as a
fallback for models carrying an `or_slug`.

```sh
confluente prices update
```

```
  deepseek-v4-flash: 0.22 / 0.66 off-peak, 0.44 / 1.32 peak $/MTok (deepseek)
  glm-5.3: 0.29 / 1.14 $/MTok (promo until 2026-09-09) (zai)
  kimi-k3: not found on platform.kimi.ai/docs/pricing (kept previous)
updated 7 price(s) → /home/you/confluente/config/prices.json
```

A provider whose page cannot be fetched or parsed is reported and skipped;
previous prices are kept. Models no longer in the registry are dropped from the
store. Exit code 1 means the whole update failed, not that individual models
were missed.

Run it periodically — and read what it prints. See
[Pricing](../concepts/pricing.md#staleness).

## `force`

Writes or clears the global pin in `config/.force`.

```sh
confluente force glm-5.3
# pinned to 'glm-5.3' (clear with: force auto)

confluente force auto
# pin cleared — routing restored to two-driver 'auto'
```

The file is read per request, so this takes effect immediately — no restart,
and no need to stop a running session.

A pin naming an unregistered model is not rejected at write time; requests then
fail with 529 and a diagnostic. `force auto` fixes it.

## `--version`

```sh
confluente --version
# confluente 0.4.0
```

`version` and `-V` work too. The version comes from `<Version>` in
`Confluente.csproj` — the single source of truth, also reported by
`/healthz`. Releases are tagged `vX.Y.Z` on `master`.

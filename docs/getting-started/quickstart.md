# Quick start

Two terminals: one runs the gateway, the other runs Claude Code pointed at it.

## 1. Start the gateway

```sh
./run.sh
```

It binds to `http://127.0.0.1:8787` and reads `config/` by default. On startup
it prints its version, the bind address, and a warning for every model whose
price is stale:

```
[confluente] 0.4.0 listening on http://127.0.0.1:8787 (config /home/you/confluente/config)
[confluente] price for 'kimi-k3' is stale/unverified — run: dotnet run -- prices update
```

Confirm it is alive:

```sh
curl -s http://127.0.0.1:8787/healthz
# {"status":"ok","version":"0.4.0"}
```

## 2. Point Claude Code at it

```sh
export ANTHROPIC_BASE_URL=http://127.0.0.1:8787   # no trailing slash
export ANTHROPIC_AUTH_TOKEN=local-only-token      # AUTH_TOKEN, not API_KEY
export ANTHROPIC_MODEL=auto
export ANTHROPIC_SMALL_FAST_MODEL=auto            # background tasks stay cheap
claude
```

!!! danger "`ANTHROPIC_AUTH_TOKEN`, not `ANTHROPIC_API_KEY`"
    Setting `ANTHROPIC_API_KEY` makes Claude Code talk to Anthropic directly
    and bypass the gateway entirely — silently, and at full price.

The token must match `token:` in `config/gateway.yaml`.

If Claude Code does not offer `auto` in its model list:

```sh
export CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1
```

These exports last as long as the shell: every `claude` started from it goes
through the gateway. Do not copy them into `~/.bashrc` or into the `env` block
of Claude Code's `settings.json` unless that is what you want for all sessions.

The [wrappers](wrappers.md) do all of this for you, scoped to a single
`claude` process, and check the gateway is actually running first.

## 3. Watch what it decides

Every request appends one JSON line to `config/ledger/requests.jsonl`:

```sh
tail -f config/ledger/requests.jsonl | jq -c '{model, reason, cost_actual, input_tokens}'
```

```json
{"model":"deepseek-v4-flash","reason":"cheapest","cost_est":0.000198,"input_tokens":892}
```

## Trying it without spending anything

Set `dry_run: true` in `config/gateway.yaml` and the gateway answers with its
routing decision instead of calling any backend. No key is needed:

```sh
curl -s http://127.0.0.1:8787/v1/messages \
  -H 'authorization: Bearer local-only-token' \
  -H 'content-type: application/json' \
  -d '{"model":"auto","max_tokens":100,"messages":[{"role":"user","content":"hi"}]}' | jq -r '.content[0].text'
```

```
dry-run: routed to deepseek-v4-flash (deepseek) — reason cheapest, est $0.000135 (3 prompt tokens)
```

This is the fastest way to see what `auto` would pick for a given request
shape, and to sanity-check a configuration change.

## Forcing a model

Two ways, both bypassing the routing drivers entirely:

=== "Per session"

    Use the `/model` picker inside Claude Code and press `s` (typing
    `/model <id>` also saves it as your default), or set `ANTHROPIC_MODEL` to a
    registry id instead of `auto`.

=== "Globally"

    ```sh
    dotnet run --project src/Confluente -- force glm-5.3
    dotnet run --project src/Confluente -- force auto   # clear the pin
    ```

    This writes `config/.force`, which is read per request — no restart.

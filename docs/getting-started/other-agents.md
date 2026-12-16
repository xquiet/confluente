# Using other coding agents

Step-by-step setup for the clients tested live against the gateway: **opencode**
and **aider**. Other clients (goose, Kilo Code, Zed, …) are in
[Clients other than Claude Code](../project/clients.md).

Both talk the Anthropic Messages API, so they need the same three things:

- a running gateway on `http://127.0.0.1:8787`
- the gateway token as the API key
- model name `auto` (two-driver routing) or any concrete id from `/v1/models`

## 0. Common prerequisites

```sh
# token (once) — same file Claude Code uses
mkdir -p ~/.secrets && openssl rand -hex 24 > ~/.secrets/confluente.key
chmod 600 ~/.secrets/confluente.key

# start the gateway (terminal 1)
./run.sh

# sanity check (terminal 2): expect JSON listing `auto` first
curl -s -H "Authorization: Bearer $(cat ~/.secrets/confluente.key)" \
  http://127.0.0.1:8787/v1/models | head -c 200
```

If the check returns 401, the token differs from the one the gateway loaded;
see [Troubleshooting](../operations/troubleshooting.md).

## opencode

Tested with opencode 1.18.

1. Create or edit `~/.config/opencode/opencode.json` (or a project-level
   `opencode.json`):

    ```json
    {
      "$schema": "https://opencode.ai/config.json",
      "provider": {
        "confluente": {
          "npm": "@ai-sdk/anthropic",
          "name": "Confluente",
          "options": {
            "baseURL": "http://127.0.0.1:8787/v1",
            "apiKey": "{file:~/.secrets/confluente.key}"
          },
          "models": {
            "auto": {}
          }
        }
      }
    }
    ```

2. Run `opencode`, open `/models`, pick **Confluente → auto**.

Notes:

- The `/v1` suffix on `baseURL` is required. opencode appends only
  `/messages`; without `/v1` every request returns 404.
- `{file:…}` keeps the token out of the config. `{env:VAR}` also works.
- To pin a model instead of routing, add it under `models` (for example
  `"deepseek-v4-flash": {}`) and select that entry.

### opencode with a local coder (Colibri)

In a source checkout, `tools/opencode-colibri.sh` runs opencode with the
planner on the gateway's `auto` model and an `implementer` subagent on
[Colibri](../reference/configuration.md#local-models-colibri):

```sh
tools/opencode-colibri.sh --register   # once: adds the preset to ./config
tools/opencode-colibri.sh              # planner + local coder
tools/opencode-colibri.sh --local      # everything on Colibri
```

- It passes its settings in `OPENCODE_CONFIG_CONTENT`. Your opencode files stay
  as they are, and your permission rules still apply.
- A missing model is downloaded only with `--pull` or
  `CONFLUENTE_COLIBRI_PULL=1`. Otherwise `COLI_UI_HF_GEOMETRY=0` and
  `HF_HUB_OFFLINE=1` are set; if your Colibri package uses another variable,
  name it in `COLIBRI_HF_VAR`.
- `--check` prints the installed Colibri, the model and what is running.
- If opencode hangs at the start, add `--pure` to run it without its plugins.

## aider

Tested with aider 0.86.2.

1. Install on **Python 3.12** — `aider-chat` does not build on 3.13 (old
   `numpy` pin):

    ```sh
    uv tool install --python 3.12 aider-chat
    ```

2. Export the endpoint and token (add to your shell profile or a wrapper):

    ```sh
    export ANTHROPIC_API_KEY="$(cat ~/.secrets/confluente.key)"
    export ANTHROPIC_API_BASE="http://127.0.0.1:8787"
    ```

3. Run in your repository:

    ```sh
    aider --model anthropic/auto --no-show-model-warnings
    ```

Notes:

- No `/v1` on `ANTHROPIC_API_BASE`: litellm adds `/v1/messages` itself.
  `ANTHROPIC_API_BASE` is a litellm variable, not documented by aider.
- `--no-show-model-warnings` silences the unknown-model notice for `auto`.
- To make it permanent, put `model: anthropic/auto` and
  `show-model-warnings: false` in `~/.aider.conf.yml`.
- aider has no live context-window data for `auto`; the model cap is the
  gateway's routed model, so very large repo maps may be trimmed upstream.

## Confirming it reached the gateway

Each request prints one line in the gateway terminal:

```
[confluente] 08:51:39 [4df9abfc] auto -> ollama/ollama-coder [...] (anthropic) | cheapest | in=666 out=27 $0.00 | 12.2s
```

No line means the client is not using the gateway (wrong base URL or
environment not exported in that shell).

## What does not apply

Subscription mode (`X-Confluente-Token`, OAuth bearer) and the auto-mode
classifier guard are Claude Code features. Other agents use the static
token only.

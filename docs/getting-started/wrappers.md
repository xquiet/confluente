# Claude Code wrappers

Two ways to launch Claude Code already pointed at the gateway:

- **`confluente-claude`** — a standalone command shipped by the RPM. Nothing to
  source, nothing leaks into your shell.
- **`tools/ccgw.sh`** — shell functions for a checkout of this repository,
  sourced from `~/.bashrc`.

Both read the bind address and token from the gateway's own `gateway.yaml`, so
no secret is duplicated, and both refuse to launch if the gateway is not
answering.

## The packaged launcher

`confluente-claude` (see `confluente-claude(1)`) runs as a child process: the
`ANTHROPIC_*` and `CLAUDE_CODE_*` variables it sets die with it, leaving the
calling shell untouched.

```sh
confluente-claude                  # auto — two-driver routing
confluente-claude qwen3.8-max      # pin a model
confluente-claude -s --continue    # subscription session, resume last
```

The first argument that does not begin with `-` is the model id; everything
else is passed to `claude` untouched. Inside a session, `/model <id>` switches
model without restarting.

When the gateway is not answering, the launcher offers to bring one up: it
starts the `confluente.service` user unit if systemd provides it, otherwise it
starts a temporary gateway itself and stops it again when the session ends.

## The repo wrappers

Source it from your `~/.bashrc`:

```sh
source "$HOME/Workspace/experiments/confluente/tools/ccgw.sh"
```

Run the script directly (rather than sourcing it) to print the list of
wrappers.

## The functions

| Command | Model | Notes |
|---|---|---|
| `ccgw` | `auto` | Two-driver routing — the cheapest capable model per request |
| `ccdeepflash` | `deepseek-flash` | DeepSeek entry tier; cheap off-peak, vision |
| `ccdeeppro` | `deepseek-v4-pro` | DeepSeek flagship; `tool-use:reliable` |
| `ccglm` | `glm-5.3` | Z.ai flagship |
| `ccglmflash` | `glm-5.3-flash` | Z.ai flash tier |
| `cckimi` | `kimi-k3` | Kimi flagship |
| `ccqwenflash` | `qwen3.7-flash` | Cheap flat leg — the peak-hours stand-in for DeepSeek |
| `ccqwenmax` | `qwen3.8-max` | Qwen flagship; expensive, for extreme jobs |
| `ccollama` | `ollama-local` | Local Ollama model — pin-only, see [Configuration](../reference/configuration.md#local-models-ollama) |
| `ccclaude` / `ccsub` | `auto` | Claude Pro/Max subscription session |

Adding one is a single line:

```sh
ccglm47() { _ccgw glm-4.7 "$@"; }
```

`ccollama` is a no-op until you register a local model: uncomment the
`ollama` provider and a model entry in `config/providers.yaml`/`models.yaml`
(they ship commented out — see
[Local models (Ollama)](../reference/configuration.md#local-models-ollama)),
then restart the gateway. It never appears under `ccgw`'s `auto` routing —
that's `auto_eligible: false` in the model entry, not a gap in the wrapper.

Every provider is reached through the gateway this way — a `ccdeepflash`,
`ccdeeppro` or `ccqwenflash` written before the script existed (talking to the
provider's `/anthropic` endpoint directly) is shadowed by the sourced
functions and can be removed from `~/.bashrc`.

Inside a session, `/model <id>` switches model without restarting.

## What they set, and why

Beyond `ANTHROPIC_BASE_URL` and `ANTHROPIC_AUTH_TOKEN`, each wrapper exports:

`CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1`
:   Makes Claude Code call `/v1/models`, so `auto` and the registry ids appear
    in its model list.

`CLAUDE_CODE_DISABLE_UNKNOWN_MODEL_WINDOW_ENFORCEMENT=1`
:   `auto` and `glm-*` are unknown names to Claude Code, which would otherwise
    enforce its 200k-token assumption. The gateway's `/v1/models` reports each
    model's real `context_window`; this lets the client use it.

`ANTHROPIC_SMALL_FAST_MODEL=auto`
:   Background tasks route through the same two drivers instead of pinning a
    model, so they stay cheap.

`CLAUDE_CODE_EFFORT_LEVEL=max`
:   A client-side setting, unrelated to routing.

`CLAUDE_CODE_AUTO_MODE_SERVER=0`
:   Auto mode's server-side safety checks can run only on an Anthropic
    upstream, and a static session never reaches one. This setting stops
    Claude Code asking for them and suppresses the "this session isn't
    eligible" notice. Auto mode keeps working with its own classifier
    requests. The subscription wrapper unsets it
    ([classifier billing](https://code.claude.com/docs/en/auto-mode-classifier-billing)).

## The subscription wrapper

`ccclaude` is different in one important way: it **unsets**
`ANTHROPIC_AUTH_TOKEN` and `ANTHROPIC_API_KEY`, letting Claude Code
authenticate with its own OAuth token from `~/.claude/.credentials.json`. The
gateway accepts that bearer (auth mode `subscription` or `both`) and forwards
it to the `anthropic` provider, which bills against your Claude Pro/Max
subscription rather than an API key.

Prerequisite:

```sh
claude setup-token
```

It also pins the model-family variables to `auto`:

```sh
export ANTHROPIC_DEFAULT_OPUS_MODEL="auto"
export ANTHROPIC_DEFAULT_SONNET_MODEL="auto"
export ANTHROPIC_DEFAULT_HAIKU_MODEL="auto"
```

With `auto` everywhere, the router decides per request — preferring the
subscription, which has zero marginal cost, until quota or a 429 says
otherwise. See [Subscriptions](../concepts/subscriptions.md).

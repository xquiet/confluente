# Client wrappers

Ways to launch a coding agent already pointed at the gateway:

- **`confluente-claude`** — Claude Code; a standalone command shipped by the
  RPM. Nothing to source, nothing leaks into your shell.
- **`confluente-copilot`** — the GitHub Copilot CLI, same pattern.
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

## The Copilot launcher

`confluente-copilot` (see `confluente-copilot(1)`) does the same for the
GitHub Copilot CLI (the npm package `@github/copilot` — not the deprecated
`gh copilot` extension). Copilot speaks the Anthropic Messages API natively
for custom providers, so no translation is involved: the launcher writes a
temporary providers file holding the gateway address and token, points
`COPILOT_PROVIDERS_CONFIG` at it, and removes it when the session ends. Your
own `~/.copilot/providers.json` is never touched.

```sh
confluente-copilot                 # auto — two-driver routing
confluente-copilot kimi-k3        # pin a model
confluente-copilot -p "explain"   # one prompt, auto routing
```

A GitHub account with a Copilot plan is still required to start the CLI; the
gateway only replaces which backend serves the model.

## Adding keys

`confluente-key` (see `confluente-key(1)`) is the quickest way to add the
provider keys the gateway routes with:

```sh
confluente-key list      # what is configured, what is missing
confluente-key kimi      # paste the key — input hidden, 0600 file
confluente-key token     # generate the gateway token
```

The key lands in the `key_file` path the provider's own configuration names;
`providers.yaml` is never edited and the key is never a command-line
argument. Key files are re-read per request, so a new key works immediately;
the gateway token is read at startup, so `token` tells you to restart.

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
| `ccollama` | `ollama-coder` | Local Ollama model, code-specialized — see [Configuration](../reference/configuration.md#local-models-ollama) |
| `ccollamaqwen3` | `ollama-qwen3` | Local Ollama model, general instruct |
| `ccclaude` / `ccsub` | `auto` | Claude Pro/Max subscription session |

Adding one is a single line:

```sh
ccglm47() { _ccgw glm-4.7 "$@"; }
```

`ccollama`/`ccollamaqwen3` need Ollama running with the model tags that
`config/models.yaml` names in `upstream` (see
[Local models (Ollama)](../reference/configuration.md#local-models-ollama)). If
you change an entry, restart the gateway. Whether the model also appears under `ccgw`'s
`auto` routing depends on the entry's `auto_eligible` flag, not the wrapper —
`false` keeps a `$0`-priced model pin-only; `true`
lets it compete for `auto` too.

Every provider is reached through the gateway this way — a `ccdeepflash`,
`ccdeeppro` or `ccqwenflash` written before the script existed (talking to the
provider's `/anthropic` endpoint directly) is shadowed by the sourced
functions and can be removed from `~/.bashrc`.

To change model, start the wrapper for that model. Inside a running session,
open the `/model` picker and press `s`, which switches for that session only.

!!! warning "Typing `/model <id>` saves the id as Claude Code's default"
    Claude Code writes a typed `/model <id>` (and Enter in the picker) into
    its own `~/.claude/settings.json` as the default for new sessions. After
    `/model glm-5.3` in a gateway session, a plain `claude` asks Anthropic for
    `glm-5.3`. `/effort <level>` is saved the same way. No launch option
    turns this off; `--settings`, `--model` and `--setting-sources` were
    tested and all still save. The wrappers cannot prevent it, so they report
    it: on exit they print a notice when the saved default model changed
    during the session. They never revert it or write that file.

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

`CLAUDE_CODE_AUTO_MODE_SERVER=0`
:   Auto mode's server-side safety checks can run only on an Anthropic
    upstream, and a static session never reaches one. This setting stops
    Claude Code asking for them and suppresses the "this session isn't
    eligible" notice. Auto mode keeps working with its own classifier
    requests. The subscription wrapper unsets it
    ([classifier billing](https://code.claude.com/docs/en/auto-mode-classifier-billing)).

## What they leave alone

The wrappers change how one `claude` process reaches its models and nothing
else about Claude Code:

- They never read or write `~/.claude/settings.json`, `~/.claude.json` or the
  credentials file. The only access is one read of the saved `model` value
  before and after the session, for the notice described above.
- They set no client preference. Effort level, permission mode, hooks,
  plugins and MCP servers are whatever your Claude Code settings say.
- Nothing is installed into shell start-up files or `/etc/profile.d`.
- The gateway itself never touches Claude Code's files.

For the length of the session the variables above do take precedence over the
matching settings: `ANTHROPIC_MODEL` over the saved `model`, and in the
subscription wrapper the `ANTHROPIC_DEFAULT_*_MODEL` variables over the
`opus`, `sonnet` and `haiku` aliases. That is what routing through the gateway
means, and it ends with the process.

Avoid making the gateway variables permanent. Exporting them in `~/.bashrc`,
or putting them in the `env` block of Claude Code's `settings.json`, points
every `claude` you start at the gateway, including the ones you meant to run
against Anthropic directly.

Each wrapper runs in a subshell, so these variables reach only the `claude` it
launches. A plain `claude` typed afterwards in the same shell talks to
Anthropic directly. A shell that still holds them from an older copy of
`ccgw.sh` is cleaned with `ccoff`.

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

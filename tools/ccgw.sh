#!/usr/bin/env bash
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
# Confluente — Claude Code gateway wrappers (see README "Claude Code wrappers").
#
# Source this from ~/.bashrc (packaged installs ship a standalone launcher,
# /usr/bin/confluente-claude, instead):
#   source "$HOME/Workspace/experiments/confluente/tools/ccgw.sh"
#
# Each wrapper points Claude Code at the local gateway. bind/token are read
# from the gateway's own config/gateway.yaml, so no secret is duplicated
# here; model ids come from config/models.yaml; "auto" = two-driver routing
# (cheapest capable model per request). Model choice is orthogonal to key
# config — the gateway resolves the ~/.secrets key files itself.
#
# Run the script directly (not sourced) to print usage.
#
# The launching wrappers run their body in a subshell — `name() ( ... )` —
# so the ANTHROPIC_* exports reach only that claude process. Exporting into
# the interactive shell left a plain `claude` afterwards still pointed at the
# gateway instead of the subscription. `ccoff` cleans a shell that was
# polluted before this change.
#
# The wrappers set only what routing through the gateway needs. They do not
# set client preferences: CLAUDE_CODE_EFFORT_LEVEL=max was exported here
# until 2026-11-27 and silently overrode the effort level saved in Claude
# Code's own settings for every gateway session.

# Repo root = the directory next to this script, resolved through symlinks
# so the wrappers work from any CWD and wherever the repo is cloned.
_CCGW_ROOT="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
_CCGW_CFG="$_CCGW_ROOT/config/gateway.yaml"

# The gateway token, resolved exactly as the gateway resolves it: token_file
# (a file holding the bare token, `~` expanded) wins over an inline token:.
# The secret lives outside this tracked config — see gateway.yaml.
_ccgw_token() {
    local file tok
    file="$(sed -n 's/^token_file:[[:space:]]*//p' "$_CCGW_CFG" | head -n1 | tr -d '\r\n"')"
    if [[ -n "$file" ]]; then
        file="${file/#\~/$HOME}"
        [[ -r "$file" ]] || { echo "token_file not readable: $file" >&2; return 1; }
        tok="$(tr -d '\r\n' < "$file")"
    else
        tok="$(sed -n 's/^token:[[:space:]]*//p' "$_CCGW_CFG" | head -n1 | tr -d '\r\n"')"
    fi
    [[ -n "$tok" ]] || { echo "empty gateway token" >&2; return 1; }
    printf '%s' "$tok"
}

# Claude Code's saved default model, read-only. `/model <id>` typed inside a
# session writes that id into Claude Code's own settings.json as the default
# for new sessions, and no launch option prevents it (--settings, --model and
# --setting-sources were all tried, 2026-11-27). After a gateway session that
# can leave a registry id such as glm-5.3 as the default, which a plain
# `claude` then sends to Anthropic. The wrappers never write that file; they
# compare the value before and after and say so when it moved.
_ccgw_saved_model() {
    local f="${CLAUDE_CONFIG_DIR:-$HOME/.claude}/settings.json"
    [[ -r "$f" ]] || return 0
    tr -d '\n' < "$f" | grep -o '"model"[[:space:]]*:[[:space:]]*"[^"]*"' | head -n1 |
        sed 's/.*:[[:space:]]*"\(.*\)"/\1/'
}

_ccgw_warn_saved() {
    local before="$1" after
    after="$(_ccgw_saved_model)"
    [[ "$after" == "$before" ]] && return 0
    {
        echo
        echo "confluente: this session changed Claude Code's saved default model:"
        echo "  ${before:-(none)} -> ${after:-(none)}"
        echo "  File: ${CLAUDE_CONFIG_DIR:-$HOME/.claude}/settings.json (key \"model\"). Nothing was reverted."
        echo "  A plain 'claude' now starts on that model. If it is a gateway id, run"
        echo "  'claude' and pick a Claude model with /model, or edit the key back."
        echo "  To switch without saving: start the wrapper for that model, or open"
        echo "  the /model picker and press 's' (this session only)."
    } >&2
}

_ccgw() (
    local model="$1"; shift
    local base token

    base="$(sed -n 's/^bind:[[:space:]]*//p' "$_CCGW_CFG" | head -n1 | tr -d '\r')"
    base="${base%/}"
    token="$(_ccgw_token)" || return 1

    [[ -n "$base" ]] || {
        echo "Cannot read bind from: $_CCGW_CFG"
        return 1
    }
    curl -fsS --max-time 1 "$base/healthz" >/dev/null 2>&1 || {
        echo "Gateway not running at $base — start: cd $_CCGW_ROOT && ./run.sh"
        return 1
    }

    export ANTHROPIC_BASE_URL="$base"
    export ANTHROPIC_AUTH_TOKEN="$token"
    # static mode: the token is the bearer, so the side header is redundant —
    # drop any left over from a subscription wrapper in the same shell.
    unset ANTHROPIC_CUSTOM_HEADERS
    # Auto-mode server checks need an Anthropic upstream to run them, and a
    # static session never reaches one (the gateway holds no Anthropic key).
    # Asking anyway only earns the "this session isn't eligible" notice, so
    # tell Claude Code up front — the documented setting for gateways that
    # can't provide the checks (code.claude.com/docs/en/auto-mode-classifier-billing).
    # Auto mode keeps working on its own classifier requests, which the
    # gateway routes like any other.
    export CLAUDE_CODE_AUTO_MODE_SERVER=0

    export ANTHROPIC_MODEL="$model"
    export ANTHROPIC_SMALL_FAST_MODEL="auto"
    export CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1
    # "auto"/glm-* are unknown names to Claude Code — don't let the client
    # enforce its 200k assumption; the gateway's /v1/models carries the real
    # context_window per model.
    export CLAUDE_CODE_DISABLE_UNKNOWN_MODEL_WINDOW_ENFORCEMENT=1

    local saved status
    saved="$(_ccgw_saved_model)"
    command claude "$@"
    status=$?
    _ccgw_warn_saved "$saved"
    return "$status"
)

ccgw()       { _ccgw auto "$@"; }          # two-driver routing (cheapest capable)
ccdeepflash() { _ccgw deepseek-flash "$@"; }  # DeepSeek entry tier (cheap off-peak)
ccdeeppro()  { _ccgw deepseek-v4-pro "$@"; }  # DeepSeek flagship (tool-use:reliable)
ccglm()      { _ccgw glm-5.3 "$@"; }       # Z.ai flagship
ccglmflash() { _ccgw glm-5.3-flash "$@"; } # Z.ai flash (promo until 2026-09-09)
cckimi()     { _ccgw kimi-k3 "$@"; }       # Kimi flagship
ccqwenflash() { _ccgw qwen3.7-flash "$@"; } # cheap flat leg (deepseek peak-hours stand-in)
ccqwenmax()  { _ccgw qwen3.8-max "$@"; }   # Qwen flagship (expensive — extreme jobs)
# Local Ollama models — keep these ids in sync with whatever you registered
# in config/models.yaml (each is a pin either way, so this still works even
# when auto_eligible: true lets one compete for `auto` too).
ccollama()   { _ccgw ollama-coder "$@"; }  # qwen2.5-coder:7b — code-specialized
ccollamaqwen3() { _ccgw ollama-qwen3 "$@"; } # qwen3:8b — general instruct, thinking

# Subscription wrapper: Claude Code
# authenticates with its own ~/.claude/.credentials.json OAuth token
# (run `claude setup-token` once), which the gateway forwards to the anthropic
# passthrough leg. That bearer identifies the subscription but does NOT
# authenticate to the gateway — its sk-ant-oat01- prefix is public — so the
# gateway token travels alongside it in X-Confluente-Token. No
# ANTHROPIC_AUTH_TOKEN here (it would displace the OAuth bearer), and any
# inherited one is neutralized.
ccclaude() (
    local base token
    base="$(sed -n 's/^bind:[[:space:]]*//p' "$_CCGW_CFG" | head -n1 | tr -d '\r')"
    base="${base%/}"
    token="$(_ccgw_token)" || return 1
    [[ -n "$base" ]] || { echo "Cannot read bind from: $_CCGW_CFG"; return 1; }
    curl -fsS --max-time 1 "$base/healthz" >/dev/null 2>&1 || {
        echo "Gateway not running at $base — start: cd $_CCGW_ROOT && ./run.sh"
        return 1
    }

    export ANTHROPIC_BASE_URL="$base"
    unset ANTHROPIC_AUTH_TOKEN ANTHROPIC_API_KEY
    export ANTHROPIC_CUSTOM_HEADERS="X-Confluente-Token: $token"
    # A subscription session does reach Anthropic, which runs the auto-mode
    # checks server-side; drop any opt-out left by a static wrapper.
    unset CLAUDE_CODE_AUTO_MODE_SERVER

    export ANTHROPIC_MODEL="auto"
    export ANTHROPIC_SMALL_FAST_MODEL="auto"
    # "auto" everywhere: two-driver routing decides per request — the
    # subscription (zero marginal cost) until quota/429 says otherwise.
    export ANTHROPIC_DEFAULT_OPUS_MODEL="auto"
    export ANTHROPIC_DEFAULT_SONNET_MODEL="auto"
    export ANTHROPIC_DEFAULT_HAIKU_MODEL="auto"
    export CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1
    export CLAUDE_CODE_DISABLE_UNKNOWN_MODEL_WINDOW_ENFORCEMENT=1

    local saved status
    saved="$(_ccgw_saved_model)"
    command claude "$@"
    status=$?
    _ccgw_warn_saved "$saved"
    return "$status"
)
ccsub() { ccclaude "$@"; }  # alias

# Drop every variable the wrappers set, so a plain `claude` goes straight to
# the subscription again.
ccoff() {
    unset ANTHROPIC_BASE_URL ANTHROPIC_AUTH_TOKEN ANTHROPIC_CUSTOM_HEADERS \
        ANTHROPIC_MODEL ANTHROPIC_SMALL_FAST_MODEL \
        ANTHROPIC_DEFAULT_OPUS_MODEL ANTHROPIC_DEFAULT_SONNET_MODEL ANTHROPIC_DEFAULT_HAIKU_MODEL \
        CLAUDE_CODE_AUTO_MODE_SERVER CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY \
        CLAUDE_CODE_DISABLE_UNKNOWN_MODEL_WINDOW_ENFORCEMENT
}

# Add more models with one line, e.g.:
#   ccglm47() { _ccgw glm-4.7 "$@"; }

if [[ "${BASH_SOURCE[0]}" == "${0}" ]]; then
    echo "Confluente Claude Code wrappers — source this script from ~/.bashrc:"
    echo "  source $HOME/Workspace/experiments/confluente/tools/ccgw.sh"
    echo
    echo "  ccgw        two-driver routing ('auto' — cheapest capable model)"
    echo "  ccdeepflash deepseek-flash  ccdeeppro   deepseek-v4-pro"
    echo "  ccglm       glm-5.3         ccglmflash  glm-5.3-flash"
    echo "  cckimi      kimi-k3         ccqwenmax   qwen3.8-max"
    echo "  ccqwenflash qwen3.7-flash"
    echo "  ccollama    local Ollama model, code-specialized (qwen2.5-coder:7b)"
    echo "  ccollamaqwen3  local Ollama model, general instruct (qwen3:8b)"
    echo "  ccclaude    Claude subscription (needs: claude setup-token)  alias: ccsub"
    echo "  ccoff       clear gateway variables left in this shell"
    echo
    echo "  in-session model switch: /model picker, then 's' (this session only)."
    echo "  Typing /model <id> saves that id as Claude Code's default."
fi

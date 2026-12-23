#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# confluente-claude — launch Claude Code against the local Confluente gateway.
#
# Usage:
#   confluente-claude [model] [claude-argument...]
#   confluente-claude -s [claude-argument...]     subscription mode
#
# The first argument that does not begin with '-' is taken as the model id
# (default: auto, the gateway's two-driver routing). Everything else is
# passed to claude untouched. Inside a session, switch model from the /model
# picker with 's' (this session only): typing /model <id> also saves that id
# as Claude Code's default for every later session, gateway or not.
#
# The script runs as a child process, so the ANTHROPIC_* and CLAUDE_CODE_*
# variables it sets die with it: the calling shell stays clean. If the
# gateway is not running, the script offers to start the confluente user
# service; when no systemd unit is available it starts a temporary gateway
# itself and stops it again when the session ends.
#
# Bind address and token are read from the gateway's own configuration, so
# no secret is duplicated here.
#
# This program is free software: you can redistribute it and/or modify it
# under the terms of the GNU Affero General Public License as published by
# the Free Software Foundation, either version 3 of the License, or (at
# your option) any later version.
#
# This program is distributed in the hope that it will be useful, but
# WITHOUT ANY WARRANTY; without even the implied warranty of
# MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU Affero
# General Public License for more details.
#
# You should have received a copy of the GNU Affero General Public License
# along with this program. If not, see <https://www.gnu.org/licenses/>. The
# full text also ships with this package (confluente's LICENSE file).

set -u

PROG=confluente-claude
GWEXEC=/usr/bin/confluente
GWUNIT=/usr/lib/systemd/user/confluente.service

CC_CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"
CC_GWCFG="$CC_CONFIG_DIR/gateway.yaml"
CC_BIND=
CC_TOKEN=
CC_GWPID=
CC_GWLOG=

die() {
    printf '%s: %s\n' "$PROG" "$*" >&2
    exit 1
}

usage() {
    cat <<EOF
$PROG — launch Claude Code against the local Confluente gateway

Usage:
  $PROG [model] [claude-argument...]
  $PROG -s [claude-argument...]

  model            model id to request (default: auto — the gateway's
                   two-driver routing). In-session: the /model picker,
                   then 's' (this session only). Typing /model <id> saves
                   that id as Claude Code's default.
  -s, --subscription
                   subscription session: claude authenticates with its own
                   OAuth token (run \`claude setup-token\` once); the gateway
                   forwards it to the Anthropic provider. The gateway token
                   travels in X-Confluente-Token instead of the bearer.
                   Any model argument pins that model instead.

Examples:
  $PROG                          auto routing
  $PROG qwen3.8-max              pin a model
  $PROG -s --continue            subscription, resume the last session

The gateway is read from \$CONFLUENTE_CONFIG/gateway.yaml, else
\$XDG_CONFIG_HOME/confluente/gateway.yaml (default ~/.config/confluente),
falling back to /etc/confluente/gateway.yaml.
EOF
    exit 0
}

cc_cleanup() {
    status=$?
    if [ -n "$CC_GWPID" ]; then
        # The gateway runs in its own session/process group: kill the whole
        # group so nothing it spawned is left behind.
        kill -- "-$CC_GWPID" 2>/dev/null
        wait "$CC_GWPID" 2>/dev/null
    fi
    if [ -n "$CC_GWLOG" ]; then
        rm -f "$CC_GWLOG"
    fi
    exit "$status"
}
trap cc_cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Claude Code's saved default model, read-only. `/model <id>` typed inside a
# session writes that id into Claude Code's own settings.json as the default
# for new sessions, and no launch option prevents it (--settings, --model and
# --setting-sources were all tried, 2026-11-27). After a gateway session that
# can leave a registry id such as glm-5.3 as the default, which a plain
# `claude` then sends to Anthropic. This script never writes that file; it
# compares the value before and after and says so when it moved.
cc_saved_model() {
    cc_f="${CLAUDE_CONFIG_DIR:-$HOME/.claude}/settings.json"
    [ -r "$cc_f" ] || return 0
    tr -d '\n' < "$cc_f" | grep -o '"model"[[:space:]]*:[[:space:]]*"[^"]*"' | head -n1 |
        sed 's/.*:[[:space:]]*"\(.*\)"/\1/'
}

cc_warn_saved() {
    cc_after="$(cc_saved_model)"
    [ "$cc_after" = "$1" ] && return 0
    cat >&2 <<EOF

$PROG: this session changed Claude Code's saved default model:
  ${1:-(none)} -> ${cc_after:-(none)}
  File: ${CLAUDE_CONFIG_DIR:-$HOME/.claude}/settings.json (key "model"). Nothing was reverted.
  A plain 'claude' now starts on that model. If it is a gateway id, run
  'claude' and pick a Claude model with /model, or edit the key back.
  To switch without saving: run '$PROG <model>', or open the /model
  picker and press 's' (this session only).
EOF
}

cc_healthy() {
    curl -fsS --max-time 1 "$CC_BIND/healthz" >/dev/null 2>&1
}

# Soft warning when a local model server (a provider the gateway reports with
# "local": true-style auth: none entries) is not answering. Reads the gateway's
# /stats local_upstreams list; a gateway built before that key simply prints
# nothing. Never blocks the launch: organized mode degrades to cloud models,
# it does not stop working.
cc_warn_local() {
    cc_stats="$(curl -fsS --max-time 3 -H "Authorization: Bearer $CC_TOKEN" \
        -H "X-Confluente-Token: $CC_TOKEN" "$CC_BIND/stats?days=1" 2>/dev/null)" || return 0
    printf '%s' "$cc_stats" | tr -d ' \n' | grep -o '"provider":"[^"]*","api_base":"[^"]*","reachable":false' |
        sed 's/"provider":"\([^"]*\)","api_base":"\([^"]*\)".*/\1 \2/' |
        while read -r cc_p cc_b; do
            printf '%s: warning: local model server %s (%s) is not answering — its models route nowhere\n' \
                "$PROG" "$cc_p" "$cc_b" >&2
        done

    # Both local servers up at once: on a small GPU they fight over its
    # memory and both crawl. Offer to stop one — via its user unit when
    # one is active, otherwise with a printed hint; never kill a process this
    # script does not manage. Non-interactive sessions only get the warning.
    cc_up="$(printf '%s' "$cc_stats" | tr -d ' \n' |
        grep -o '"provider":"[^"]*","api_base":"[^"]*","reachable":true' |
        sed 's/"provider":"\([^"]*\)".*/\1/')"
    if printf '%s\n' "$cc_up" | grep -qx colibri && printf '%s\n' "$cc_up" | grep -qx ollama; then
        printf '%s: warning: colibri and ollama are both running — they compete for the GPU and both slow down\n' "$PROG" >&2
        if [ -t 0 ]; then
            printf 'Keep which one? [c]olibri / [o]llama / [RET] both, continue anyway: ' >&2
            read -r cc_keep
            case $cc_keep in
                c|C) cc_stop_local ollama 'ollama-coder.service ollama.service' 'systemctl --user stop ollama (or stop the ollama process)' ;;
                o|O) cc_stop_local colibri 'colibri-qwen3-coder.service colibri-bonsai2.service' "pkill -f 'coli serve'" ;;
            esac
        fi
    fi
    return 0
}

# Stop the OTHER local server after the choice above: by its user unit when
# one of the named units is active, else print the manual hint and go on.
cc_stop_local() {
    if command -v systemctl >/dev/null 2>&1; then
        for cc_u in $2; do
            if systemctl --user is-active --quiet "$cc_u" 2>/dev/null; then
                printf '%s: stopping %s\n' "$PROG" "$cc_u" >&2
                systemctl --user stop "$cc_u" && return 0
            fi
        done
    fi
    printf '%s: no user unit for %s is active — stop it yourself: %s\n' "$PROG" "$1" "$3" >&2
    return 0
}

while [ $# -gt 0 ]; do
    case $1 in
        -h|--help)          usage ;;
        -s|--subscription)  CC_SUB=1 ;;
        --)                 shift; break ;;
        -*)                 break ;;                # claude arguments from here on
        *)  if [ "${CC_MODEL_SET:-0}" -eq 0 ]; then
                CC_MODEL=$1
                CC_MODEL_SET=1
            else
                break                              # claude arguments from here on
            fi ;;
    esac
    shift
done
CC_MODEL="${CC_MODEL:-auto}"
CC_SUB="${CC_SUB:-0}"

command -v claude >/dev/null 2>&1 ||
    die "claude (Claude Code) not found in PATH"

command -v curl >/dev/null 2>&1 ||
    die "curl not found in PATH"

[ -f "$CC_GWCFG" ] || CC_GWCFG=/etc/confluente/gateway.yaml
[ -f "$CC_GWCFG" ] ||
    die "gateway configuration not found (looked in $CC_CONFIG_DIR and /etc/confluente)"

CC_BIND="$(sed -n 's/^bind:[[:space:]]*//p' "$CC_GWCFG" | head -n1 | tr -d '\r')"
CC_BIND="${CC_BIND%/}"
[ -n "$CC_BIND" ] || die "cannot read bind from: $CC_GWCFG"

# Both modes need the token: static sends it as the bearer, subscription in
# X-Confluente-Token alongside the OAuth bearer. Resolved as the gateway
# resolves it — token_file (a file holding the bare token) wins over an inline
# token:, so the secret stays out of the tracked/packaged config.
CC_TOKENFILE="$(sed -n 's/^token_file:[[:space:]]*//p' "$CC_GWCFG" | head -n1 | tr -d '\r"')"
if [ -n "$CC_TOKENFILE" ]; then
    case "$CC_TOKENFILE" in
        "~/"*) CC_TOKENFILE="$HOME/${CC_TOKENFILE#\~/}" ;;
    esac
    [ -r "$CC_TOKENFILE" ] || die "token_file not readable: $CC_TOKENFILE"
    CC_TOKEN="$(tr -d '\r\n' < "$CC_TOKENFILE")"
else
    CC_TOKEN="$(sed -n 's/^token:[[:space:]]*//p' "$CC_GWCFG" | head -n1 | tr -d '\r"')"
fi
[ -n "$CC_TOKEN" ] || die "cannot read gateway token from: $CC_GWCFG"

# Gateway already answering? Otherwise offer to bring one up.
if ! cc_healthy; then
    if [ -t 0 ] && command -v systemctl >/dev/null 2>&1 && [ -f "$GWUNIT" ]; then
        printf 'Confluente gateway not running at %s. Start the confluente user service? [y/N] ' "$CC_BIND"
        read -r CC_ANSWER
        case $CC_ANSWER in
            y|Y|yes|YES|Yes) ;;
            *) die "aborted — start the gateway with: systemctl --user start confluente" ;;
        esac
        systemctl --user start confluente.service ||
            die "failed to start confluente.service"
    elif [ -t 0 ]; then
        [ -x "$GWEXEC" ] ||
            die "gateway not running at $CC_BIND and no $GWEXEC to start it with"
        printf 'Confluente gateway not running at %s. Start a temporary gateway for this session? [y/N] ' "$CC_BIND"
        read -r CC_ANSWER
        case $CC_ANSWER in
            y|Y|yes|YES|Yes) ;;
            *) die "aborted — start the gateway with: $GWEXEC" ;;
        esac
        CC_GWLOG="$(mktemp "${TMPDIR:-/tmp}/confluente-gateway.XXXXXX")" ||
            die "cannot create a temporary log file"
        # setsid: own process group, so the EXIT trap can stop the gateway
        # and anything it spawned.
        setsid "$GWEXEC" >"$CC_GWLOG" 2>&1 &
        CC_GWPID=$!
    else
        die "gateway not running at $CC_BIND — start it with: systemctl --user start confluente, or run: $GWEXEC"
    fi

    # Wait for /healthz (up to ~30s); bail out early if a gateway we
    # spawned itself exited.
    CC_TRIES=0
    until cc_healthy; do
        if [ -n "$CC_GWPID" ] && ! kill -0 "$CC_GWPID" 2>/dev/null; then
            printf '%s: gateway exited during startup:\n' "$PROG" >&2
            tail -n 20 "$CC_GWLOG" >&2
            exit 1
        fi
        CC_TRIES=$((CC_TRIES + 1))
        [ "$CC_TRIES" -lt 60 ] || die "gateway did not come up at $CC_BIND within 30s"
        sleep 0.5
    done
fi

export ANTHROPIC_BASE_URL="$CC_BIND"

cc_warn_local

if [ "$CC_SUB" -eq 1 ]; then
    # Subscription mode: claude authenticates upstream with its own OAuth
    # token, so any inherited static credential is neutralized. That bearer
    # does not authenticate to the gateway (its sk-ant-oat01- prefix is
    # public), so the gateway token rides alongside it in X-Confluente-Token.
    unset ANTHROPIC_AUTH_TOKEN ANTHROPIC_API_KEY
    export ANTHROPIC_CUSTOM_HEADERS="X-Confluente-Token: $CC_TOKEN"
    # Anthropic runs the auto-mode checks server-side here; honor no
    # inherited opt-out.
    unset CLAUDE_CODE_AUTO_MODE_SERVER
    export ANTHROPIC_MODEL="$CC_MODEL"
    export ANTHROPIC_SMALL_FAST_MODEL=auto
    export ANTHROPIC_DEFAULT_OPUS_MODEL=auto
    export ANTHROPIC_DEFAULT_SONNET_MODEL=auto
    export ANTHROPIC_DEFAULT_HAIKU_MODEL=auto
else
    export ANTHROPIC_AUTH_TOKEN="$CC_TOKEN"
    # static mode: the token IS the bearer, so the side header is redundant.
    unset ANTHROPIC_CUSTOM_HEADERS
    export ANTHROPIC_MODEL="$CC_MODEL"
    export ANTHROPIC_SMALL_FAST_MODEL=auto
    # Auto-mode server checks need an Anthropic upstream to run them, and a
    # static session never reaches one (the gateway holds no Anthropic key).
    # Asking anyway only earns the "this session isn't eligible" notice, so
    # tell Claude Code up front — the documented setting for gateways that
    # can't provide the checks (code.claude.com/docs/en/auto-mode-classifier-billing).
    # Auto mode keeps working on its own classifier requests, which the
    # gateway routes like any other.
    export CLAUDE_CODE_AUTO_MODE_SERVER=0
fi

# "auto" and registry ids are unknown names to Claude Code — don't let the
# client enforce its 200k assumption; the gateway's /v1/models carries the
# real context_window per model.
export CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1
export CLAUDE_CODE_DISABLE_UNKNOWN_MODEL_WINDOW_ENFORCEMENT=1
# Nothing else: only what routing through the gateway needs. Client
# preferences (effort level and the like) stay whatever Claude Code's own
# settings say — CLAUDE_CODE_EFFORT_LEVEL=max was exported here until
# 2026-11-27 and overrode the saved effort level in every gateway session.

# Not exec: the EXIT trap must survive to stop a gateway we started here.
CC_SAVED_MODEL="$(cc_saved_model)"
claude "$@"
CC_STATUS=$?
cc_warn_saved "$CC_SAVED_MODEL"
exit "$CC_STATUS"
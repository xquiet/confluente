#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# confluente-copilot — launch the GitHub Copilot CLI against the local
# Confluente gateway.
#
# Usage:
#   confluente-copilot [model] [copilot-argument...]
#
# The first argument that does not begin with '-' is taken as the model id
# (default: auto, the gateway's two-driver routing). Everything else is
# passed to copilot untouched.
#
# The Copilot CLI (npm package @github/copilot — not the deprecated
# `gh copilot` extension) speaks the Anthropic Messages API natively for
# custom providers: a providers.json entry with type "anthropic" and the
# gateway root as baseUrl (the CLI appends /v1/messages itself, so no /v1
# suffix here). Rather than editing the user's ~/.copilot/providers.json,
# the script writes a temporary providers file holding the gateway address
# and token and points COPILOT_PROVIDERS_CONFIG at it: the user's own
# Copilot configuration is never touched and the token never lands in a
# file that outlives the session. Config shape per the GitHub reference
# (docs.github.com/en/copilot/reference/copilot-cli-reference/
# cli-config-dir-reference, read 2026-12-30); `copilot help providers`
# prints the same reference locally.
#
# Bind address and token are read from the gateway's own configuration, so
# no secret is duplicated here. If the gateway is not running, the script
# offers to start the confluente user service; when no systemd unit is
# available it starts a temporary gateway itself and stops it again when
# the session ends.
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

PROG=confluente-copilot
GWEXEC=/usr/bin/confluente
GWUNIT=/usr/lib/systemd/user/confluente.service

CC_CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"
CC_GWCFG="$CC_CONFIG_DIR/gateway.yaml"
CC_BIND=
CC_TOKEN=
CC_GWPID=
CC_GWLOG=
CC_PROVIDERS=

die() {
    printf '%s: %s\n' "$PROG" "$*" >&2
    exit 1
}

usage() {
    cat <<EOF
$PROG — launch the GitHub Copilot CLI against the local Confluente gateway

Usage:
  $PROG [model] [copilot-argument...]

  model            model id to request (default: auto — the gateway's
                   two-driver routing). Any id from the gateway's registry
                   pins that model instead.

Examples:
  $PROG                          auto routing
  $PROG kimi-k3                  pin a model
  $PROG -p "explain this error"  one prompt, auto routing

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
    if [ -n "$CC_PROVIDERS" ]; then
        # The providers file carries the gateway token — it dies with the
        # session.
        rm -f "$CC_PROVIDERS"
    fi
    exit "$status"
}
trap cc_cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

cc_healthy() {
    curl -fsS --max-time 1 "$CC_BIND/healthz" >/dev/null 2>&1
}

while [ $# -gt 0 ]; do
    case $1 in
        -h|--help)          usage ;;
        --)                 shift; break ;;
        -*)                 break ;;                # copilot arguments from here on
        *)  if [ "${CC_MODEL_SET:-0}" -eq 0 ]; then
                CC_MODEL=$1
                CC_MODEL_SET=1
            else
                break                              # copilot arguments from here on
            fi ;;
    esac
    shift
done
CC_MODEL="${CC_MODEL:-auto}"

command -v copilot >/dev/null 2>&1 ||
    die "copilot (GitHub Copilot CLI) not found in PATH — install it with: npm install -g @github/copilot"

command -v curl >/dev/null 2>&1 ||
    die "curl not found in PATH"

[ -f "$CC_GWCFG" ] || CC_GWCFG=/etc/confluente/gateway.yaml
[ -f "$CC_GWCFG" ] ||
    die "gateway configuration not found (looked in $CC_CONFIG_DIR and /etc/confluente)"

CC_BIND="$(sed -n 's/^bind:[[:space:]]*//p' "$CC_GWCFG" | head -n1 | tr -d '\r')"
CC_BIND="${CC_BIND%/}"
[ -n "$CC_BIND" ] || die "cannot read bind from: $CC_GWCFG"

# Resolved as the gateway resolves it — token_file (a file holding the bare
# token) wins over an inline token:, so the secret stays out of the
# tracked/packaged config.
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

# Temporary providers file, 0600 via umask. baseUrl is the gateway root:
# the anthropic provider type appends /v1/messages itself. maxPromptTokens
# is Copilot's compaction threshold, not a hard cap — 128k is the smallest
# context among the gateway's registered cloud models, so compaction always
# fires before any model's real window does.
CC_UMASK="$(umask)"
umask 077
CC_PROVIDERS="$(mktemp "${TMPDIR:-/tmp}/confluente-copilot.XXXXXX")" ||
    die "cannot create a temporary providers file"
umask "$CC_UMASK"
cat > "$CC_PROVIDERS" <<EOF
{
  "providers": [
    {
      "name": "confluente",
      "type": "anthropic",
      "baseUrl": "$CC_BIND",
      "apiKey": "$CC_TOKEN"
    }
  ],
  "models": [
    {
      "id": "$CC_MODEL",
      "provider": "confluente",
      "maxPromptTokens": 128000,
      "capabilities": {
        "supports": { "toolCalls": true, "streaming": true, "vision": true }
      }
    }
  ]
}
EOF
export COPILOT_PROVIDERS_CONFIG="$CC_PROVIDERS"

# Not exec: the EXIT trap must remove the providers file (it holds the
# token) and stop a gateway we started here.
copilot --model "confluente/$CC_MODEL" "$@"

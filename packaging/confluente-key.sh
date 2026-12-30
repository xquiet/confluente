#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# confluente-key — add or update a provider API key, or generate the gateway
# token, for the local Confluente gateway.
#
# Usage:
#   confluente-key list                 providers and key status
#   confluente-key <provider>           paste the key (hidden), or pipe it in
#   confluente-key <provider> <file>    copy the key from a file
#   confluente-key token                generate the gateway token
#
# The key is written to the key_file path the provider's own configuration
# names, so nothing is duplicated and providers.yaml itself is never edited.
# The gateway re-reads key files on every request: a new provider key takes
# effect immediately, no restart. The gateway token is read at startup, so
# `token` says to restart.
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

PROG=confluente-key
SKEL=/etc/confluente
CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"

die() {
    printf '%s: %s\n' "$PROG" "$*" >&2
    exit 1
}

usage() {
    cat <<EOF
$PROG — add or update API keys for the local Confluente gateway

Usage:
  $PROG list                 providers and key status
  $PROG <provider>           paste the key (input hidden), or pipe it on stdin
  $PROG <provider> <file>    copy the key from a file
  $PROG token                generate the gateway token

Keys land in the key_file path named by the provider's configuration
(\$CONFLUENTE_CONFIG/providers.yaml, default ~/.config/confluente), mode
0600. Provider keys are re-read per request — no restart needed. The
gateway token is read at startup: after \`$PROG token\`, restart the
gateway.
EOF
    exit 0
}

expand_tilde() {
    case $1 in
        "~/"*) printf '%s/%s' "$HOME" "${1#\~/}" ;;
        *)     printf '%s' "$1" ;;
    esac
}

# Seed the user config from the packaged skeleton, exactly as /usr/bin/
# confluente does on first run, so the helper works before the gateway has
# ever started.
if [ ! -f "$CONFIG_DIR/gateway.yaml" ] && [ -d "$SKEL" ]; then
    mkdir -p "$CONFIG_DIR"
    cp -n "$SKEL"/gateway.yaml "$SKEL"/providers.yaml "$SKEL"/models.yaml "$CONFIG_DIR"/
    chmod 700 "$CONFIG_DIR"
    printf '%s: seeded %s from %s\n' "$PROG" "$CONFIG_DIR" "$SKEL" >&2
fi

PROVCFG="$CONFIG_DIR/providers.yaml"
[ -f "$PROVCFG" ] || PROVCFG=$SKEL/providers.yaml
[ -f "$PROVCFG" ] || die "providers.yaml not found (looked in $CONFIG_DIR and $SKEL)"
GWCFG="$CONFIG_DIR/gateway.yaml"
[ -f "$GWCFG" ] || GWCFG=$SKEL/gateway.yaml

# The provider's indented block: from "name:" at column 0 to the next line
# starting at column 0. Column-0 comment lines end a block too, which is
# fine — in the shipped providers.yaml they only appear between blocks.
prov_block() {
    awk -v p="$1:" '
        /^[^ \t]/ { f = ($1 == p) ; next }
        f
    ' "$PROVCFG"
}

prov_names() {
    sed -n 's/^\([A-Za-z0-9_-][A-Za-z0-9_-]*\):.*/\1/p' "$PROVCFG"
}

# One scalar from the provider block; trailing comments and quotes stripped.
prov_get() {
    prov_block "$1" |
        sed -n "s/^[[:space:]][[:space:]]*$2:[[:space:]]*//p" | head -n1 |
        sed 's/[[:space:]]*#.*//' | tr -d '"\r'
}

# Per-model key_file entries win over the provider's — say so.
warn_model_keyfiles() {
    [ -f "$CONFIG_DIR/models.yaml" ] || return 0
    awk -v p="$1" '
        function flush() {
            if (id != "" && prov == p && kf != "")
                printf "  note: model %s carries its own key_file (%s) — that file wins for it\n", id, kf
            id = ""; prov = ""; kf = ""
        }
        /^- id:/                  { flush(); id = $3 }
        /^[ \t]+provider:/        { prov = $2 }
        /^[ \t]+key_file:/        { kf = $2 }
        END                       { flush() }
    ' "$CONFIG_DIR/models.yaml"
}

cmd_list() {
    for p in $(prov_names); do
        auth="$(prov_get "$p" auth)"
        kf="$(prov_get "$p" key_file)"
        ke="$(prov_get "$p" key_env)"
        if [ "$auth" = "none" ]; then
            st="no key needed (auth: none)"
        elif [ "$auth" = "passthrough" ] && [ -z "$kf" ]; then
            st="client OAuth passthrough${ke:+ (fallback: \$$ke)}"
        elif [ -n "$kf" ]; then
            f="$(expand_tilde "$kf")"
            if [ -s "$f" ]; then
                st="key set ($kf)"
            else
                st="KEY MISSING — run: $PROG $p"
            fi
        elif [ -n "$ke" ]; then
            if [ -n "$(printenv "$ke" 2>/dev/null)" ]; then
                st="key from \$$ke (set)"
            else
                st="key from \$$ke (unset) — add a key_file: to manage it here"
            fi
        else
            st="no key source configured"
        fi
        printf '  %-12s %s\n' "$p" "$st"
    done
}

cmd_token() {
    tf="$(sed -n 's/^token_file:[[:space:]]*//p' "$GWCFG" | head -n1 | sed 's/[[:space:]]*#.*//' | tr -d '"\r')"
    [ -n "$tf" ] ||
        die "no token_file in $GWCFG — add one (token_file: ~/.secrets/confluente.key) and rerun"
    tf="$(expand_tilde "$tf")"
    if [ -s "$tf" ]; then
        [ -t 0 ] || die "gateway token already exists at $tf — remove it first to regenerate"
        printf 'Gateway token already exists at %s. Overwrite? [y/N] ' "$tf"
        read -r a
        case $a in y|Y|yes|YES|Yes) ;; *) die "aborted" ;; esac
    fi
    umask 077
    mkdir -p "$(dirname "$tf")"
    if command -v openssl >/dev/null 2>&1; then
        openssl rand -hex 24 > "$tf" || die "openssl rand failed"
    else
        od -vN24 -An -tx1 /dev/urandom | tr -d ' \n' > "$tf" || die "cannot read /dev/urandom"
    fi
    chmod 600 "$tf"
    printf '%s: gateway token written to %s (0600)\n' "$PROG" "$tf"
    printf 'The token is read at startup — restart a running gateway: systemctl --user restart confluente\n'
}

cmd_provider() {
    p=$1
    src="${2:-}"
    prov_names | grep -qx "$p" ||
        die "unknown provider '$p' — known: $(prov_names | tr '\n' ' ')(see $PROVCFG)"
    auth="$(prov_get "$p" auth)"
    [ "$auth" = "none" ] && die "provider '$p' uses auth: none — there is no key to set"
    kf="$(prov_get "$p" key_file)"
    if [ -z "$kf" ]; then
        ke="$(prov_get "$p" key_env)"
        die "provider '$p' names no key_file in $PROVCFG — it reads \$${ke:-?} from the gateway's environment. Add a line to its block (key_file: ~/.secrets/$p.key) and rerun"
    fi
    kf="$(expand_tilde "$kf")"

    if [ -n "$src" ]; then
        [ -r "$src" ] || die "cannot read key from: $src"
        key="$(tr -d '[:space:]' < "$src")"
    elif [ -t 0 ]; then
        printf 'Paste the %s API key (input hidden): ' "$p"
        stty -echo 2>/dev/null
        trap 'stty echo 2>/dev/null' INT
        read -r key
        stty echo 2>/dev/null
        trap 'exit 130' INT
        printf '\n'
    else
        key="$(tr -d '[:space:]')"
    fi
    [ -n "$key" ] || die "empty key"

    umask 077
    mkdir -p "$(dirname "$kf")"
    printf '%s\n' "$key" > "$kf"
    chmod 600 "$kf"
    printf '%s: key for %s written to %s (0600)\n' "$PROG" "$p" "$kf"
    printf 'Key files are re-read on every request — no restart needed.\n'
    warn_model_keyfiles "$p"
}

[ $# -ge 1 ] || usage

case $1 in
    -h|--help) usage ;;
    list)      cmd_list ;;
    token)     cmd_token ;;
    -*)        die "unknown option: $1 (try --help)" ;;
    *)         cmd_provider "$1" "${2:-}" ;;
esac

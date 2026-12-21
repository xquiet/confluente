#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Launcher for the packaged Confluente dashboard.
#
# Reads the same per-user config directory the gateway uses: gateway.yaml for
# the ledger path, dashboard.yaml for its own bind and token. It writes
# nothing but the seeded dashboard.yaml on first run, and never touches the
# ledger — the dashboard is a reader.

set -eu

SKEL=/etc/confluente
LIBDIR=/usr/lib/confluente
CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"

case "${1:-}" in
    --version|-V|version)
        exec dotnet "$LIBDIR/Confluente.Dashboard.dll" "$@"
        ;;
    -h|--help)
        cat <<EOF
Usage: confluente-dashboard [<config-dir>]
       confluente-dashboard --version

A read-only web view of the gateway: what it served, what it cost, which
provider handled it, and what went wrong. Binds to 127.0.0.1:8788 by default.

Config directory defaults to \$CONFLUENTE_CONFIG, else
\${XDG_CONFIG_HOME:-\$HOME/.config}/confluente — the same directory the
gateway uses. Settings live in dashboard.yaml there.

The dashboard needs its own token, separate from the gateway's:
  openssl rand -hex 24 > ~/.secrets/confluente-dashboard.key
  chmod 600 ~/.secrets/confluente-dashboard.key
then point token_file at it in dashboard.yaml.

Documentation: /usr/share/doc/confluente/
EOF
        exit 0
        ;;
esac

# An explicit directory argument wins and is used as-is.
if [ $# -gt 0 ]; then
    exec dotnet "$LIBDIR/Confluente.Dashboard.dll" "$@"
fi

# The gateway's own launcher seeds gateway.yaml; this only adds the dashboard's
# file, so the dashboard can be started first on a fresh install without
# leaving a half-seeded directory behind.
if [ ! -f "$CONFIG_DIR/dashboard.yaml" ] && [ -f "$SKEL/dashboard.yaml" ]; then
    mkdir -p "$CONFIG_DIR"
    cp -n "$SKEL/dashboard.yaml" "$CONFIG_DIR"/
    chmod 700 "$CONFIG_DIR"
    echo "confluente-dashboard: seeded $CONFIG_DIR/dashboard.yaml — set token_file before use" >&2
fi

exec dotnet "$LIBDIR/Confluente.Dashboard.dll" "$CONFIG_DIR"

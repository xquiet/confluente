#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Launcher for the packaged Confluente gateway.
#
# The gateway writes to its config directory — the request ledger, the
# .force pin — and reads key files from the user's home, so it runs as a
# normal user against a per-user config directory rather than /etc.
# /etc/confluente holds the packaged defaults; they are copied on first run
# and never overwritten afterwards, so a package upgrade cannot clobber a
# tuned configuration.

set -eu

SKEL=/etc/confluente
LIBDIR=/usr/lib/confluente
CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"

case "${1:-}" in
    prices|force|--version|-V|version)
        # Subcommands take their own optional config-dir argument; pass
        # everything through and let the gateway's own parsing handle it.
        exec dotnet "$LIBDIR/Confluente.dll" "$@"
        ;;
    -h|--help)
        cat <<EOF
Usage: confluente [<config-dir>]
       confluente prices update [<config-dir>]
       confluente force <model|auto> [<config-dir>]
       confluente --version

Config directory defaults to \$CONFLUENTE_CONFIG, else
\${XDG_CONFIG_HOME:-\$HOME/.config}/confluente, seeded from $SKEL on first run.

Documentation: /usr/share/doc/confluente/
EOF
        exit 0
        ;;
esac

# An explicit directory argument wins and is used as-is.
if [ $# -gt 0 ]; then
    exec dotnet "$LIBDIR/Confluente.dll" "$@"
fi

# Keyed on gateway.yaml, not on the directory: the systemd unit creates the
# directory empty before this script runs.
if [ ! -f "$CONFIG_DIR/gateway.yaml" ]; then
    mkdir -p "$CONFIG_DIR"
    cp -n "$SKEL"/gateway.yaml "$SKEL"/providers.yaml "$SKEL"/models.yaml "$CONFIG_DIR"/
    chmod 700 "$CONFIG_DIR"
    echo "confluente: seeded $CONFIG_DIR from $SKEL — add your API keys before use" >&2
fi

exec dotnet "$LIBDIR/Confluente.dll" "$CONFIG_DIR"

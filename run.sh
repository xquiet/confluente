#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
# Start the Confluente gateway, or the dashboard with --dashboard.
# Optional arg: config directory (default ./config).
cd "$(dirname "$0")"
# SDKs built from source by a distribution may have no working CA trust store
# for NuGet signature verification — needed for restore, harmless for run.
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false

PROJECT=src/Confluente
case "${1:-}" in
    --dashboard|-d)
        # The dashboard reads the same config directory: gateway.yaml for the
        # ledger path, dashboard.yaml for its own bind and token.
        PROJECT=src/Confluente.Dashboard
        shift
        ;;
esac

# Absolute path: `dotnet run` launches the app with CWD = project dir,
# so a relative config path would silently miss the real config/.
exec dotnet run --project "$PROJECT" -- "$(pwd)/${1:-config}"

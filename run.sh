#!/bin/sh
# Start the Confluente gateway. Optional arg: config directory (default ./config).
cd "$(dirname "$0")"
# SDKs built from source by a distribution may have no working CA trust store
# for NuGet signature verification — needed for restore, harmless for run.
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false
# Absolute path: `dotnet run` launches the app with CWD = project dir,
# so a relative config path would silently miss the real config/.
exec dotnet run --project src/Confluente -- "$(pwd)/${1:-config}"

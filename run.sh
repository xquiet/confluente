#!/bin/sh
# Start the Confluente gateway. Optional arg: config directory (default ./config).
cd "$(dirname "$0")"
# Source-built distro SDK: NuGet signature verification has no working CA
# trust store — needed for restore, harmless for run.
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false
# Absolute path: `dotnet run` launches the app with CWD = project dir,
# so a relative config path would silently miss the real config/.
exec dotnet run --project src/Confluente -- "$(pwd)/${1:-config}"

#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Builds a CycloneDX SBOM for a project in this repo.
#
# Two sources are merged, because neither is complete on its own:
#
#   1. The NuGet graph, from the CycloneDX dotnet tool. It knows the managed
#      dependencies and nothing else.
#   2. The vendored web assets, from each wwwroot/vendor/*/VENDOR.json. The
#      dashboard ships Bootstrap as files in the package, so no package
#      manager knows about it — and a vendored, unversioned copy of a web
#      framework is exactly the component an SBOM consumer most needs to see.
#
# Usage:
#   tools/sbom.sh [project]        write sbom/<name>.cdx.json  (default: all)
#   tools/sbom.sh --check          regenerate and fail if the committed SBOM
#                                  is out of date (for CI and pre-release)
#
# The CycloneDX tool is a dotnet global tool:
#   dotnet tool install --global CycloneDX

set -eu

ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/sbom"
CHECK=0

# A source-built distro SDK has no CA trust store for NuGet signatures.
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false
export DOTNET_CLI_TELEMETRY_OPTOUT=1
PATH="$PATH:$HOME/.dotnet/tools"
export PATH

case "${1:-}" in
    --check) CHECK=1; shift ;;
    -h|--help)
        sed -n '5,25p' "$0" | sed 's/^# \{0,1\}//'
        exit 0
        ;;
esac

if ! command -v dotnet-CycloneDX >/dev/null 2>&1; then
    echo "sbom: dotnet-CycloneDX not found. Install it with:" >&2
    echo "  dotnet tool install --global CycloneDX" >&2
    exit 1
fi

PROJECTS="${1:-Confluente Confluente.Dashboard}"
mkdir -p "$OUT"
STAGE=$(mktemp -d)
trap 'rm -rf "$STAGE"' EXIT INT TERM

status=0

for name in $PROJECTS; do
    proj="$ROOT/src/$name/$name.csproj"
    [ -f "$proj" ] || { echo "sbom: no such project: $proj" >&2; exit 1; }

    # Version from the csproj, which is the single source of truth for it.
    version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$proj" | head -1)
    [ -n "$version" ] || version=0.0.0

    slug=$(echo "$name" | tr '[:upper:]' '[:lower:]' | tr '.' '-')

    # -rs walks project references so the gateway assembly appears in the
    # dashboard's SBOM; -ipr lists those references as components rather than
    # silently flattening them away.
    dotnet-CycloneDX "$proj" \
        -o "$STAGE" -fn "$slug.raw.json" -F Json \
        -rs -ipr -t \
        --set-name "$slug" --set-version "$version" \
        >/dev/null 2>&1 || {
            echo "sbom: CycloneDX failed for $name" >&2
            exit 1
        }

    python3 "$ROOT/tools/sbom_merge.py" \
        --bom "$STAGE/$slug.raw.json" \
        --project-dir "$ROOT/src/$name" \
        --name "$slug" \
        --version "$version" \
        --out "$STAGE/$slug.cdx.json"

    target="$OUT/$slug.cdx.json"
    if [ "$CHECK" -eq 1 ]; then
        if [ ! -f "$target" ]; then
            echo "sbom: $target is missing — run tools/sbom.sh" >&2
            status=1
        elif ! diff -q "$target" "$STAGE/$slug.cdx.json" >/dev/null 2>&1; then
            echo "sbom: $target is out of date — run tools/sbom.sh" >&2
            diff -u "$target" "$STAGE/$slug.cdx.json" | head -40 >&2
            status=1
        else
            echo "sbom: $slug up to date"
        fi
    else
        cp "$STAGE/$slug.cdx.json" "$target"
        echo "sbom: wrote $target"
    fi
done

exit "$status"

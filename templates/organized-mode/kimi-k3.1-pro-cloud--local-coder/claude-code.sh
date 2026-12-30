#!/usr/bin/env bash
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Organized mode in Claude Code:
#   organizer   kimi-k3.1-pro, from the Kimi API (paid per token, 1M context)
#   coder       whichever local coder preset is running — Colibri first,
#               then Ollama (templates/local-coders/)
#
# Written for the packaged install (confluente RPM): it launches through
# confluente-claude, so it also works with no repository checkout. From a
# checkout it works the same as long as confluente-claude is in PATH.
# Arguments go to claude unchanged.

set -u

CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"
ORGANIZER=kimi-k3.1-pro

command -v jq >/dev/null || { echo "jq not found in PATH" >&2; exit 1; }
command -v confluente-claude >/dev/null || {
    echo "confluente-claude not found in PATH — install the confluente RPM" >&2; exit 1; }

# Templates ship with the package documentation; a checkout works too.
for d in /usr/share/doc/confluente/templates/local-coders \
         "$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../.." 2>/dev/null && pwd)/local-coders"; do
    [ -d "$d" ] && TPL="$d" && break
done
[ -n "${TPL:-}" ] || { echo "local-coders templates not found" >&2; exit 1; }

# Pick the coder: the first local preset whose runtime answers AND whose model
# is registered in the user's models.yaml. Colibri first (stronger coder),
# Ollama as fallback.
CODER=
if curl -fsS --max-time 2 http://127.0.0.1:8000/v1/models >/dev/null 2>&1; then
    for p in colibri-qwen3-coder-30b-a3b-q3kxl-32k colibri-bonsai2-9b-ternary-q2-32k; do
        grep -q "^- id: $p[[:space:]]*\$" "$CONFIG_DIR/models.yaml" 2>/dev/null && CODER=$p && break
    done
fi
if [ -z "$CODER" ] && curl -fsS --max-time 2 http://127.0.0.1:11434/api/tags >/dev/null 2>&1; then
    p=ollama-qwen2.5-coder-7b-q4km-8k
    grep -q "^- id: $p[[:space:]]*\$" "$CONFIG_DIR/models.yaml" 2>/dev/null && CODER=$p
fi
[ -n "$CODER" ] || {
    cat >&2 <<EOF
No local coder is available. Either no local server answered (Colibri on
:8000, Ollama on :11434) or its preset model is not in
$CONFIG_DIR/models.yaml.
Set one up first: see $TPL/README.md — each preset directory has the
models.yaml entry to append and the service or Modelfile to install.
EOF
    exit 1
}

AGENT="$TPL/$CODER/implementer.md"
[ -r "$AGENT" ] || { echo "implementer agent not found: $AGENT" >&2; exit 1; }

# The preset's agent file, as the JSON that `claude --agents` takes. The
# prompt is everything after the second `---`.
agents="$(awk '/^---$/ { n++; next } n >= 2' "$AGENT" | jq -Rs --arg model "$CODER" '{
    implementer: {
        description: "Writes code from an explicit instruction. Use for every file edit.",
        tools: ["Write", "Bash"],
        model: $model,
        prompt: .
    }
}')"

echo "organized mode: organizer $ORGANIZER, coder $CODER" >&2
exec confluente-claude "$ORGANIZER" --agents "$agents" \
    --append-system-prompt "Plan and review the work yourself. Delegate every file edit to the implementer agent, one small explicit step at a time, and check the result." \
    "$@"
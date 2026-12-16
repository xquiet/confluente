#!/usr/bin/env bash
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Organized mode in Claude Code:
#   organizer   GLM-5.3-Flash, from the Z.ai API (paid per token)
#   coder       Qwen3-Coder-30B-A3B UD-Q3_K_XL, local, served by Colibri
#
# Needs the coder preset installed, and the gateway and Colibri running; see
# templates/local-coders/README.md. Arguments go to claude unchanged.
# The agent is passed on the command line, so nothing is written to the project.

ORGANIZER=glm-5.3-flash
CODER=colibri-qwen3-coder-30b-a3b-q3kxl-32k

ROOT="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../../.." && pwd)"
AGENT="$ROOT/templates/local-coders/$CODER/implementer.md"

command -v jq >/dev/null || { echo "jq not found in PATH" >&2; exit 1; }
curl -fsS --max-time 3 http://127.0.0.1:8000/v1/models >/dev/null 2>&1 || {
    echo "Colibri is not running; start it with:" >&2
    echo "  sh $ROOT/templates/local-coders/$CODER/serve.sh" >&2
    echo "Without it the coding requests would go to a cloud model." >&2
    exit 1
}
grep -q "^- id: $CODER[[:space:]]*\$" "$ROOT/config/models.yaml" || {
    echo "$CODER is not in config/models.yaml; run:" >&2
    echo "  $ROOT/tools/opencode-colibri.sh --register" >&2
    exit 1
}

# The preset's agent file, as the JSON that `claude --agents` takes. The prompt
# is everything after the second `---`.
agents="$(awk '/^---$/ { n++; next } n >= 2' "$AGENT" | jq -Rs --arg model "$CODER" '{
    implementer: {
        description: "Writes code from an explicit instruction. Use for every file edit.",
        tools: ["Write", "Bash"],
        model: $model,
        prompt: .
    }
}')"

# shellcheck source=/dev/null
source "$ROOT/tools/ccgw.sh"
_ccgw "$ORGANIZER" --agents "$agents" \
    --append-system-prompt "Plan and review the work yourself. Delegate every file edit to the implementer agent, one small explicit step at a time, and check the result." \
    "$@"

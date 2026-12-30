#!/usr/bin/env bash
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Organized mode in the GitHub Copilot CLI:
#   organizer   kimi-k3.1-pro, from the Kimi API (paid per token, 1M context)
#   coder       whichever local coder preset is running — Colibri first,
#               then Ollama (templates/local-coders/)
#
# Copilot speaks the Anthropic Messages API natively for custom providers,
# so both models are served by the local Confluente gateway: a temporary
# providers file (gateway address + token, 0600, removed on exit) registers
# the pair, and a custom agent file gives Copilot an implementer pinned to
# the local model. The agent file carries no secret, so it is written once
# to ~/.copilot/agents/ and left there; the token never outlives the session.
# Arguments go to copilot unchanged.

set -u

CONFIG_DIR="${CONFLUENTE_CONFIG:-${XDG_CONFIG_HOME:-$HOME/.config}/confluente}"
GWCFG="$CONFIG_DIR/gateway.yaml"
[ -f "$GWCFG" ] || GWCFG=/etc/confluente/gateway.yaml
ORGANIZER=kimi-k3.1-pro
PROVIDERS=

die() { printf 'copilot.sh: %s\n' "$*" >&2; exit 1; }

cleanup() {
    status=$?
    [ -n "$PROVIDERS" ] && rm -f "$PROVIDERS"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

command -v copilot >/dev/null ||
    die "copilot (GitHub Copilot CLI) not found — install it with: npm install -g @github/copilot"
command -v curl >/dev/null || die "curl not found in PATH"
[ -f "$GWCFG" ] || die "gateway configuration not found (looked in $CONFIG_DIR and /etc/confluente)"

BIND="$(sed -n 's/^bind:[[:space:]]*//p' "$GWCFG" | head -n1 | tr -d '\r')"
BIND="${BIND%/}"
[ -n "$BIND" ] || die "cannot read bind from: $GWCFG"

TOKENFILE="$(sed -n 's/^token_file:[[:space:]]*//p' "$GWCFG" | head -n1 | tr -d '\r"')"
if [ -n "$TOKENFILE" ]; then
    case "$TOKENFILE" in "~/"*) TOKENFILE="$HOME/${TOKENFILE#\~/}" ;; esac
    [ -r "$TOKENFILE" ] || die "token_file not readable: $TOKENFILE"
    TOKEN="$(tr -d '\r\n' < "$TOKENFILE")"
else
    TOKEN="$(sed -n 's/^token:[[:space:]]*//p' "$GWCFG" | head -n1 | tr -d '\r"')"
fi
[ -n "$TOKEN" ] || die "cannot read gateway token from: $GWCFG"

curl -fsS --max-time 2 "$BIND/healthz" >/dev/null 2>&1 ||
    die "gateway not running at $BIND — start it: systemctl --user start confluente"

# Pick the coder: the first local preset whose runtime answers AND whose
# model is registered. Colibri first (stronger coder), Ollama as fallback.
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
[ -n "$CODER" ] ||
    die "no local coder available (Colibri :8000 / Ollama :11434 not answering, or preset not in $CONFIG_DIR/models.yaml) — see templates/local-coders/README.md"

# Both models through the gateway, status only in the file but the token is
# a secret: 0600, removed on exit. baseUrl is the gateway root (the
# anthropic type appends /v1/messages itself).
OLDUMASK="$(umask)"
umask 077
PROVIDERS="$(mktemp "${TMPDIR:-/tmp}/confluente-copilot-organized.XXXXXX")" ||
    die "cannot create a temporary providers file"
umask "$OLDUMASK"
cat > "$PROVIDERS" <<EOF
{
  "providers": [
    { "name": "confluente", "type": "anthropic",
      "baseUrl": "$BIND", "apiKey": "$TOKEN" }
  ],
  "models": [
    { "id": "$ORGANIZER", "provider": "confluente",
      "maxPromptTokens": 128000,
      "capabilities": { "supports": { "toolCalls": true, "streaming": true, "vision": true } } },
    { "id": "$CODER", "provider": "confluente",
      "maxPromptTokens": 24000,
      "capabilities": { "supports": { "toolCalls": true, "streaming": true } } }
  ]
}
EOF
export COPILOT_PROVIDERS_CONFIG="$PROVIDERS"

# Both roles as Copilot custom agents: the implementer pinned to the local
# model, and the organizer carrying the delegation discipline plus the
# organizer model pin (the CLI has an --agent flag but no system-prompt
# flag, so the instruction lives in the agent file). No secret in either,
# so they persist in ~/.copilot/agents/ and are rewritten each start (the
# coder id can change between sessions).
AGENTS_DIR="${COPILOT_HOME:-$HOME/.copilot}/agents"
mkdir -p "$AGENTS_DIR"
cat > "$AGENTS_DIR/confluente-implementer.agent.md" <<EOF
---
name: confluente-implementer
description: Writes code from an explicit instruction. Use for every file edit.
model: confluente/$CODER
tools: ["edit", "execute", "read"]
---
You are the implementer. You receive one explicit instruction: a file, the
exact change, and a check to run. Make exactly that change, run the check,
and report the diff and the check's output. Do not plan, do not refactor
beyond the instruction, do not touch other files.
EOF
cat > "$AGENTS_DIR/confluente-organizer.agent.md" <<EOF
---
name: confluente-organizer
description: Plans and reviews; delegates every file edit to the implementer.
model: confluente/$ORGANIZER
---
Plan and review the work yourself. Delegate every file edit — creating,
changing or deleting file content — to the confluente-implementer agent,
one small explicit step at a time: name the file, the exact change, and the
check to run. Review each result before the next step.
EOF

echo "organized mode: organizer $ORGANIZER, coder $CODER" >&2
copilot --agent confluente-organizer "$@"
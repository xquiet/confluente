#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# opencode-colibri.sh: run opencode through Confluente, with Colibri writing
# the code. Run it with --help for usage.
#
# It starts Colibri and the gateway if they are not running, and on exit stops
# only what it started. opencode is configured through OPENCODE_CONFIG_CONTENT,
# so ~/.config/opencode is never written.

set -u

PROG=opencode-colibri
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/.." && pwd)"
CFG="${CONFLUENTE_CONFIG:-$ROOT/config}"
CODER="${CONFLUENTE_CODER:-qwen3-coder}"
PLANNER="${CONFLUENTE_PLANNER:-auto}"
PULL="${CONFLUENTE_COLIBRI_PULL:-0}"
# The opt-in variable a packaged Colibri uses for its Hugging Face traffic.
# Set another name if your package uses one.
HF_VAR="${COLIBRI_HF_VAR:-COLI_UI_HF_GEOMETRY}"
PORT=8000                                             # as in providers.yaml
PIDS=
LOGS=

die() { printf '%s: %s\n' "$PROG" "$*" >&2; exit 1; }
say() { printf '%s: %s\n' "$PROG" "$*" >&2; }

usage() {
    cat <<USAGE
Usage: tools/opencode-colibri.sh [option] [opencode argument...]

  (no option)   the planner model works in the main session and delegates code
                to the "implementer" subagent, which runs on Colibri
  --local       Colibri does everything; the session asks for no cloud model
  --coder NAME  qwen3-coder (default): Qwen3-Coder 30B-A3B, 3-bit, 13.8 GB
                bonsai-9b: Ternary-Bonsai-2 9B, 2.6 GB, faster and smaller
  --pull        allow the model download from Hugging Face if it is missing
  --register    add the Colibri preset to the gateway config, then exit
  --check       show what is installed and running, then exit

Environment:
  CONFLUENTE_PLANNER=kimi-k3    planner model (default: auto)
  CONFLUENTE_CODER=bonsai-9b    same as --coder
  CONFLUENTE_COLIBRI_PULL=1     same as --pull
  CONFLUENTE_CONFIG=DIR         gateway config directory (default: ./config)
  MODEL_DIR=DIR                 Colibri model directory
  COLIBRI_HF_VAR=NAME           variable with which your Colibri package allows
                                Hugging Face traffic (default: $HF_VAR)

No model is downloaded unless you ask with --pull. If opencode hangs at the
start, one of its plugins may be the cause; try adding --pure.
USAGE
}

cleanup() {
    status=$?
    trap - EXIT
    for p in $PIDS; do kill -- "-$p" 2>/dev/null || kill "$p" 2>/dev/null; done
    if [ "$status" -eq 0 ]; then for l in $LOGS; do rm -f "$l"; done; fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

yaml() { sed -n "s/^$1:[[:space:]]*//p" "$CFG/gateway.yaml" | head -n1 | tr -d '\r"'; }
gw_up() { curl -fsS --max-time 2 "$BASE/healthz" >/dev/null 2>&1; }
coli_models() { curl -fsS --max-time 3 "http://127.0.0.1:$PORT/v1/models" 2>/dev/null; }
registered() { grep -q "^- id: $MODEL[[:space:]]*\$" "$CFG/models.yaml" 2>/dev/null; }

# Where the installed Colibri comes from. The vendor tag is what the package
# says about itself; it does not prove which repository it was installed from.
coli_origin() {
    bin="$(readlink -f "$(command -v coli)")"
    if command -v rpm >/dev/null 2>&1 &&
        o="$(rpm -qf --qf '%{NAME}-%{VERSION}-%{RELEASE}, rpm, vendor %{VENDOR}\n' "$bin" 2>/dev/null)"; then
        printf '%s\n' "$o" | head -n1
    elif command -v dpkg >/dev/null 2>&1 && o="$(dpkg -S "$bin" 2>/dev/null)"; then
        printf 'deb package %s\n' "${o%%:*}"
    elif command -v pacman >/dev/null 2>&1 && o="$(pacman -Qo "$bin" 2>/dev/null)"; then
        printf '%s\n' "$o"
    else
        printf 'not from a system package (%s)\n' "$bin"
    fi
}

# Does this build keep Hugging Face traffic off unless $HF_VAR is set? Look at
# the installed code, which works for any distribution and any release.
coli_hf_gated() {
    bin="$(readlink -f "$(command -v coli)")"
    for d in "$(dirname "$bin")" /usr/libexec/colibri /usr/lib/colibri \
        /usr/share/colibri /usr/local/libexec/colibri; do
        [ -f "$d/ui/models.py" ] && { grep -q "$HF_VAR" "$d/ui/models.py"; return; }
    done
    return 1
}

# start NAME COMMAND...: run in its own process group, logging to a file.
start() {
    name=$1; shift
    log="$(mktemp "${TMPDIR:-/tmp}/$PROG-$name.XXXXXX")" || die "cannot create a log file"
    LOGS="$LOGS $log"
    # macOS has no setsid; there only the direct child is stopped on exit.
    if command -v setsid >/dev/null 2>&1; then
        setsid "$@" >"$log" 2>&1 </dev/null &
    else
        "$@" >"$log" 2>&1 </dev/null &
    fi
    LAST=$!
    PIDS="$PIDS $LAST"
    say "starting $name (log: $log)"
}

# wait_for SECONDS CHECK: wait until CHECK succeeds or the last process dies.
wait_for() {
    n=$1
    until "$2" >/dev/null 2>&1; do
        kill -0 "$LAST" 2>/dev/null || { tail -n 15 "$log" >&2; die "$name stopped during startup"; }
        n=$((n - 1))
        [ "$n" -gt 0 ] || { tail -n 15 "$log" >&2; die "$name did not answer in time"; }
        sleep 1
    done
}

LOCAL=0
ACTION=run
while [ $# -gt 0 ]; do
    case $1 in
        --local)    LOCAL=1 ;;
        --coder)    [ $# -gt 1 ] || die "--coder needs a name"; CODER=$2; shift ;;
        --pull)     PULL=1 ;;
        --register) ACTION=register ;;
        --check)    ACTION=check ;;
        -h|--help)  usage; exit 0 ;;
        --)         shift; break ;;
        *)          break ;;
    esac
    shift
done

case $CODER in
    qwen3-coder) MODEL=colibri-qwen3-coder-30b-a3b-q3kxl-32k CATALOG=qwen3-coder-q3 ;;
    bonsai-9b)   MODEL=colibri-bonsai2-9b-ternary-q2-32k CATALOG=bonsai-9b ;;
    *)           die "unknown coder: $CODER (qwen3-coder or bonsai-9b)" ;;
esac
TPL="$ROOT/templates/local-coders/$MODEL"
MODEL_DIR="${MODEL_DIR:-$HOME/colibri-models/$CATALOG}"
SERVED="$(sed -n 's/^  upstream:[[:space:]]*\([^[:space:]]*\).*/\1/p' "$TPL/models.yaml")"

[ -f "$CFG/gateway.yaml" ] || die "no gateway.yaml in $CFG (set CONFLUENTE_CONFIG)"
CFG="$(cd "$CFG" && pwd)"
BASE="$(yaml bind)"; BASE="${BASE%/}"
[ -n "$BASE" ] || die "cannot read bind from $CFG/gateway.yaml"

if [ "$ACTION" = register ]; then
    if grep -q '^colibri:' "$CFG/providers.yaml"; then
        say "providers.yaml already has a colibri provider"
    else
        cat "$TPL/providers.yaml" >> "$CFG/providers.yaml" || die "cannot write $CFG/providers.yaml"
        say "added the colibri provider to $CFG/providers.yaml"
    fi
    if registered; then
        say "models.yaml already has $MODEL"
    else
        cat "$TPL/models.yaml" >> "$CFG/models.yaml" || die "cannot write $CFG/models.yaml"
        say "added $MODEL to $CFG/models.yaml"
    fi
    if gw_up; then say "restart the gateway to load it"; fi
    exit 0
fi

command -v coli >/dev/null 2>&1 || die "coli (Colibri) not found in PATH"

if [ "$ACTION" = check ]; then
    echo "colibri:     $(coli_origin)"
    if coli_hf_gated; then
        echo "hugging face: off unless $HF_VAR=1"
    else
        echo "hugging face: this build has no $HF_VAR switch; 'coli ui' and 'coli web'"
        echo "             may contact it at startup. This script uses neither."
    fi
    if [ -d "$MODEL_DIR" ]; then echo "weights:     $MODEL_DIR"; else echo "weights:     missing ($MODEL_DIR)"; fi
    if registered; then echo "registered:  $MODEL"; else echo "registered:  no (run --register)"; fi
    if gw_up; then echo "gateway:     running at $BASE"; else echo "gateway:     stopped"; fi
    if coli_models >/dev/null; then echo "server:      running on port $PORT"; else echo "server:      stopped"; fi
    if command -v opencode >/dev/null 2>&1; then echo "opencode:    $(opencode --version)"; else echo "opencode:    not found"; fi
    exit 0
fi

command -v opencode >/dev/null 2>&1 || die "opencode not found in PATH"
registered || die "$MODEL is not in $CFG/models.yaml; run: $0 --coder $CODER --register"

# Hugging Face stays off by default, also for builds that would allow it.
if [ "$PULL" = 1 ]; then
    export "$HF_VAR=1"
else
    export "$HF_VAR=0" HF_HUB_OFFLINE=1
fi

if [ ! -d "$MODEL_DIR" ]; then
    [ "$PULL" = 1 ] || die "model not found: $MODEL_DIR
  Download it from Hugging Face with: $0 --coder $CODER --pull"
    coli setup --model "$CATALOG" --dir "$(dirname "$MODEL_DIR")" --no-start || die "download failed"
    [ -d "$MODEL_DIR" ] || die "coli setup finished but $MODEL_DIR does not exist"
fi

if ! coli_models >/dev/null; then
    start colibri env MODEL_DIR="$MODEL_DIR" PORT="$PORT" sh "$TPL/serve.sh"
    wait_for 180 coli_models
fi

# One Colibri process serves one model and answers 404 for any other.
coli_models | grep -q "\"$SERVED\"" ||
    die "the Colibri on port $PORT serves another model, not $SERVED; stop it first"

TOKEN_FILE="$(yaml token_file)"
case "$TOKEN_FILE" in "~/"*) TOKEN_FILE="$HOME/${TOKEN_FILE#\~/}" ;; esac
if [ -n "$TOKEN_FILE" ]; then
    case "$TOKEN_FILE" in /*) ;; *) TOKEN_FILE="$CFG/$TOKEN_FILE" ;; esac
    [ -r "$TOKEN_FILE" ] || die "token_file not readable: $TOKEN_FILE"
    KEY="{file:$TOKEN_FILE}"
else
    CONFLUENTE_TOKEN="$(yaml token)"
    [ -n "$CONFLUENTE_TOKEN" ] || die "no token in $CFG/gateway.yaml"
    export CONFLUENTE_TOKEN
    KEY="{env:CONFLUENTE_TOKEN}"
fi

if ! gw_up; then
    start gateway env DOTNET_NUGET_SIGNATURE_VERIFICATION=false \
        dotnet run --project "$ROOT/src/Confluente" -- "$CFG"
    wait_for 120 gw_up
fi

if [ "$LOCAL" = 1 ]; then
    MAIN=$MODEL SMALL=$MODEL
    DEFAULT='"default_agent": "implementer",'
else
    MAIN=$PLANNER SMALL=auto DEFAULT=
fi

# `limit` makes opencode compact before Colibri's window is full: a streaming
# prompt that is too long fails without failover. Turning tools off keeps the
# prompt short. List only tools to turn off: `"bash": true` would become an
# "allow everything" rule that overrides the user's own opencode permissions.
OPENCODE_CONFIG_CONTENT=$(cat <<JSON
{
  "model": "confluente/$MAIN",
  "small_model": "confluente/$SMALL",
  $DEFAULT
  "provider": {
    "confluente": {
      "npm": "@ai-sdk/anthropic",
      "name": "Confluente",
      "options": { "baseURL": "$BASE/v1", "apiKey": "$KEY" },
      "models": {
        "$SMALL": {},
        "$MAIN": {},
        "$MODEL": { "limit": { "context": 32768, "output": 4096 } }
      }
    }
  },
  "agent": {
    "implementer": {
      "mode": "all",
      "description": "Writes code from an explicit instruction. Use for every file edit.",
      "model": "confluente/$MODEL",
      "tools": { "glob": false, "grep": false, "list": false, "task": false, "skill": false, "todowrite": false, "todoread": false, "webfetch": false, "websearch": false, "codesearch": false, "lsp": false },
      "prompt": "You change files by calling tools. Every reply is one tool call until the work is done. Never describe steps and never print code in a reply.\n- New file: call write with the full content.\n- Existing file: call read first. Then call write with the complete new content, keeping everything you were not asked to change.\n- Run the check the instruction names with bash. If it fails, fix the code and run it again.\n- When everything is done, list the files you changed in one line.\nDo only what the instruction asks. Do not plan or redesign."
    }
  }
}
JSON
)
export OPENCODE_CONFIG_CONTENT

# Not exec: the EXIT trap must survive to stop what was started here.
opencode "$@"

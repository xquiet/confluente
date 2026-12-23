#!/bin/sh
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# Serves Ternary-Bonsai-2-9B (Q2_0, ternary) with Colibri on 127.0.0.1:8000.
# Download the weights once (2.6 GB):
#   coli setup --model bonsai-9b --no-start
#
# Override any value from the environment, for example: RAM_GB=6 ./serve.sh

MODEL_DIR="${MODEL_DIR:-$HOME/colibri-models/bonsai-9b}"
CTX="${CTX:-32768}"         # keep `context` in models.yaml at or below this
RAM_GB="${RAM_GB:-8}"
PORT="${PORT:-8000}"

[ -d "$MODEL_DIR" ] || {
    echo "Model not found: $MODEL_DIR" >&2
    echo "Run: coli setup --model bonsai-9b --no-start" >&2
    exit 1
}

# COLI_VULKAN=1 turns the GPU on; without it a short request takes minutes.
# Parallel agents queue up and a deep queue outwaits a short timeout: colibri
# then answers 429 and the gateway benches the model. Keep the full 300 s.
COLI_VULKAN="${COLI_VULKAN:-1}" exec coli serve --model "$MODEL_DIR" \
    --ctx "$CTX" --ram "$RAM_GB" --port "$PORT" --queue-timeout "${QUEUE_TIMEOUT:-300}"

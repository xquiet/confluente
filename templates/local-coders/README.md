<!--
SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
SPDX-License-Identifier: AGPL-3.0-or-later
-->

# Local coder presets

Ready-made setups for the implementer in
[organized mode](../../README.md#organized-mode). Each directory registers one
local model and provides the Claude Code agent that uses it.

The preset name is also the model id, so it shows up in the ledger and in the
agent file. It reads `<runtime>-<model>-<size>-<quantization>-<context>`:

| Part | `colibri-qwen3-coder-30b-a3b-q3kxl-32k` |
|---|---|
| runtime | `colibri`: served by Colibri (`ollama`: served by Ollama) |
| model | `qwen3-coder`: Qwen3-Coder |
| size | `30b-a3b`: 30 billion parameters, 3 billion active per token |
| quantization | `q3kxl`: UD-Q3_K_XL, 3-bit (`q4km`: Q4_K_M, 4-bit) |
| context | `32k`: 32768 tokens |

## Which one

Measured on a laptop with a Core i7-1280P, 32 GB of RAM and an RTX 3060
Laptop GPU with 6 GB, otherwise idle, on 2026-12-16:

| | `ollama-qwen2.5-coder-7b-q4km-8k` | `colibri-qwen3-coder-30b-a3b-q3kxl-32k` |
|---|---|---|
| Download | 4.7 GB | 13.8 GB |
| Memory in use | fits the 6 GB GPU | 5.3 GB GPU and about 18 GB RAM |
| Generation speed | about 40 tokens/s | 6 to 18 tokens/s, slowest at the start |
| Editing a file in steps (read, write, test) | skips ahead: in 3 of 4 runs it wrote the file before seeing its content | correct in 3 of 3 runs |
| Best for | new, small files | changes to existing code |

The editing runs were replayed through the gateway's API with canned tool
results, using these agent prompts. A full Claude Code session with exactly
these agent files has not been run yet.

Run one of the two at a time: both want the whole GPU.

## Install

Run these from this directory. `CFG` is the gateway's config directory:
`../../config` in a source checkout, `~/.config/confluente` for the package.
Append each file only once; a second `colibri:` block makes the config invalid.

### `ollama-qwen2.5-coder-7b-q4km-8k`

```sh
CFG=../../config
P=ollama-qwen2.5-coder-7b-q4km-8k
ollama pull qwen2.5-coder:7b
ollama create qwen2.5-coder:7b-8k -f $P/Modelfile
cat $P/models.yaml >> $CFG/models.yaml
```

To fit the whole 8k window on a 6 GB GPU, start the Ollama server with
`OLLAMA_FLASH_ATTENTION=1` and `OLLAMA_KV_CACHE_TYPE=q8_0`.

### `colibri-qwen3-coder-30b-a3b-q3kxl-32k`

```sh
CFG=../../config
P=colibri-qwen3-coder-30b-a3b-q3kxl-32k
coli setup --model qwen3-coder-q3 --no-start   # downloads to ~/colibri-models
cat $P/providers.yaml >> $CFG/providers.yaml
cat $P/models.yaml >> $CFG/models.yaml
sh $P/serve.sh                                 # leave it running
```

`serve.sh` reads `MODEL_DIR`, `CTX`, `RAM_GB` and `PORT` from the environment.
If you lower `CTX`, lower `context` in `models.yaml` too.

### Then, for either one

Restart the gateway and copy the agent into the project you work on:

```sh
mkdir -p /path/to/project/.claude/agents
cp $P/implementer.md /path/to/project/.claude/agents/
```

## Make your own

Copy a directory, rename it after the new model, and change the `id`,
`upstream` and `context` in `models.yaml` and the `model` in `implementer.md`.
Keep `auto_eligible: false`, or the `$0` price can win ordinary `auto` requests.
Grant only `tool-use:basic` until you have tested the model with more tools.

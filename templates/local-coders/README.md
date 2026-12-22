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
Laptop GPU with 6 GB, otherwise idle, on 2026-12-16. "Edit test" is reading a
file, changing it and running a check, in separate steps.

| Preset | Model | Download | Memory in use | Speed | Edit test |
|---|---|---|---|---|---|
| `colibri-bonsai2-9b-ternary-q2-32k` | Ternary-Bonsai-2 9B, about 2-bit | 2.6 GB | 2.4 GB GPU | about 30 tokens/s | 3 of 3 |
| `colibri-qwen3-coder-30b-a3b-q3kxl-32k` | Qwen3-Coder 30B-A3B, 3-bit | 13.8 GB | 5.3 GB GPU, about 18 GB RAM | 6 to 18 tokens/s, slowest at the start | 3 of 3 |
| `ollama-qwen2.5-coder-7b-q4km-8k` | Qwen2.5-Coder 7B, 4-bit | 4.7 GB | fits the 6 GB GPU | about 40 tokens/s | 1 of 4 in order; 3 of 4 wrote the file before seeing it |

Start with Bonsai: it is the smallest, and leaves room on the GPU. The edit
test is simple, so it does not show which model writes better code on hard
tasks; Qwen3-Coder is the larger model and made for coding. Use the Ollama
preset for new, small files.

The edit tests were replayed through the gateway's API with canned tool
results, using these agent prompts. A full Claude Code session with exactly
these agent files has not been run yet. opencode with Bonsai has, through
[`tools/opencode-colibri.sh`](../../tools/opencode-colibri.sh).

Run one preset at a time. Colibri serves one model per process, always on the
same port here, and Ollama wants the GPU for itself.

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

### `colibri-bonsai2-9b-ternary-q2-32k`

As above, with another name and download:

```sh
CFG=../../config
P=colibri-bonsai2-9b-ternary-q2-32k
coli setup --model bonsai-9b --no-start
cat $P/providers.yaml >> $CFG/providers.yaml   # skip if already done for Qwen3
cat $P/models.yaml >> $CFG/models.yaml
sh $P/serve.sh
```

### Then, for any of them

Restart the gateway and copy the agent into the project you work on:

```sh
mkdir -p /path/to/project/.claude/agents
cp $P/implementer.md /path/to/project/.claude/agents/
```

## Start at login (systemd user units)

Each preset ships a user unit template (`*.service`) that runs its server and
orders it before the gateway. Copy, enable, done:

```sh
mkdir -p ~/.config/systemd/user
cp $P/*.service ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user enable --now <unit>    # colibri-qwen3-coder, colibri-bonsai2 or ollama-coder
```

The ExecStart paths point at the scripts the RPM installs under
`/usr/share/doc/confluente/templates`; from a source checkout, edit the path.
Enable at most one unit at a time: one Colibri process serves one model, and
Ollama wants the GPU to itself. The gateway never depends on these units — a
missing local server only shows up as the launch warning and the dashboard
chip, while routing degrades to the cloud models.

## Make your own

Copy a directory, rename it after the new model, and change the `id`,
`upstream` and `context` in `models.yaml` and the `model` in `implementer.md`.
Keep `auto_eligible: false`, or the `$0` price can win ordinary `auto` requests.
Grant only `tool-use:basic` until you have tested the model with more tools.

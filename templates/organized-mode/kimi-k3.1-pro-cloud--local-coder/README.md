<!--
SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
SPDX-License-Identifier: AGPL-3.0-or-later
-->

# Kimi k3.1-pro organizer, local coder

Organized mode with **kimi-k3.1-pro** (Kimi API, 1M-token context) planning
and reviewing, and a **local model** writing the code — Colibri if it is
running, otherwise Ollama. Planning quality is paid per token; the mechanical
edits cost nothing.

## Setup, once

1. Install the `confluente` RPM and add the Kimi key:

   ```sh
   confluente-key token     # gateway token, first run only
   confluente-key kimi      # paste the key you were given
   ```

2. Pick a local coder preset from
   [`../../local-coders/`](../../local-coders/README.md) and follow its
   directory: append its `models.yaml` entry to
   `~/.config/confluente/models.yaml`, install its service or Modelfile,
   start it. On 6 GB of GPU the Ollama qwen2.5-coder preset is the safe
   default; with more, the Colibri Qwen3-Coder preset writes better code.

3. Restart the gateway so it sees the new model:

   ```sh
   systemctl --user restart confluente
   ```

## Run

```sh
./claude-code.sh                 # a Claude Code session, organized
./claude-code.sh --continue      # resume the last one
./copilot.sh                     # the same pair in the GitHub Copilot CLI
```

The script picks the coder (Colibri first, Ollama fallback), refuses to start
with neither available, and prints which pair it chose. The ledger
(`confluente-dashboard`, or `~/.config/confluente/ledger/requests.jsonl`)
shows every request split by model, so the organizer/coder cost split is
visible per session.

`copilot.sh` needs the Copilot CLI (`npm install -g @github/copilot`) and a
GitHub account with a Copilot plan. It registers both models through the
gateway in a temporary providers file (removed on exit) and writes two
custom agents under `~/.copilot/agents/` — `confluente-organizer`, which the
session starts on, and `confluente-implementer`, pinned to the local coder.
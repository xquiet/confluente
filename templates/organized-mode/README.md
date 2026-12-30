<!--
SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
SPDX-License-Identifier: AGPL-3.0-or-later
-->

# Organizer and coder pairs

The [local coder presets](../local-coders/README.md) set up only the model that
writes the code. The organizer, the model that plans and reviews, is the one
your session runs on. A directory here fixes both and is named
`<organizer>--<coder>`.

| Organizer | Coder | Start with |
|---|---|---|
| Claude, on your subscription | any preset | `ccclaude --model claude-opus-5`, with the preset's `implementer.md` in the project |
| GLM-5.3-Flash, Z.ai API | Qwen3-Coder 30B-A3B on Colibri | `glm-5.3-flash-cloud--colibri-qwen3-coder-30b-a3b-q3kxl-32k/claude-code.sh` |
| kimi-k3.1-pro, Kimi API | Colibri if running, else Ollama | `kimi-k3.1-pro-cloud--local-coder/claude-code.sh` |
| the same, in opencode | the same | `CONFLUENTE_PLANNER=glm-5.3-flash tools/opencode-colibri.sh` |

GLM-5.3-Flash runs in the cloud here and is billed by Z.ai. Colibri can serve it
locally, but not on a laptop: it has 321 billion parameters, the smallest GGUF
is about 92 GB, and Colibri's own documentation reports about 20 seconds per
token on a machine with 25 GB of RAM.

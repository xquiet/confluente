<p align="center">
  <img src="docs/assets/confluente_logo_transparent.png"
       alt="Confluente" width="380">
</p>

# Confluente

Local gateway between coding agents and a set of LLM APIs. It is built first
for **Claude Code** and also works with **opencode**, **aider** and other agents
that accept a custom Anthropic base URL
([full list](#other-coding-agents)). It switches on exactly two drivers: **API costs** and **model capabilities** — nothing else.
Providers: DeepSeek, Z.ai (GLM), Kimi, Qwen, Anthropic through your own Claude
subscription, and local models served by Ollama or Colibri.
Spec: [`spec.md`](spec.md).

Documentation: **<https://confluente.it/>** (also in [`docs/`](docs/)).

The agent does everything else (agent loop, tools, context management); the
gateway only emulates the Anthropic Messages API and routes. One session can
also split its work between a strong model that plans and a local model that
writes the code: see [Organized mode](#organized-mode).

## Requirements

- Linux, macOS or Windows, with the .NET 10 SDK (`dotnet build` must work).
  Development and testing happen on Linux. The shell scripts need Bash: on
  Windows use WSL, or run the gateway with `dotnet` as shown below.
- API keys — never in config files, never logged. Two sources:

  - `key_file:` — a text file holding the bare key, conventionally under
    `~/.secrets/` (e.g. `~/.secrets/deepseek.key`).
    Configurable per model in `models.yaml` or per provider in
    `providers.yaml`.
  - `key_env:` — environment variable fallback: `DEEPSEEK_API_KEY`,
    `ZAI_API_KEY`, `KIMI_API_KEY`, `DASHSCOPE_API_KEY` (Qwen).

  Precedence: model `key_file` → provider `key_file` → provider `key_env`.
  Files are read per request (rewrite the file to rotate, no restart); a
  configured file that is missing or empty returns 529 naming the file.

## Quick start

```sh
# terminal 1 — mint a gateway token, then start (localhost only, default config/)
mkdir -p ~/.secrets && openssl rand -hex 24 > ~/.secrets/confluente.key
chmod 600 ~/.secrets/confluente.key     # path comes from token_file: in gateway.yaml
./run.sh
```

Without Bash, start it with `dotnet` and the absolute path of the config
directory, for example in PowerShell:

```powershell
dotnet run --project src/Confluente -- "$PWD\config"
```

```sh
# terminal 2 — point Claude Code at it
export ANTHROPIC_BASE_URL=http://127.0.0.1:8787   # no trailing slash
export ANTHROPIC_AUTH_TOKEN=$(cat ~/.secrets/confluente.key)   # AUTH_TOKEN, not API_KEY
export ANTHROPIC_MODEL=auto
export ANTHROPIC_SMALL_FAST_MODEL=auto            # background tasks stay cheap
claude
```

If Claude Code doesn't see `auto` in the model list, add
`export CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY=1`.

The gateway refuses to start until a real token is in place — empty or the
shipped `local-only-token` placeholder are both rejected. The loopback bind
keeps other machines out, but every process on this one can reach the gateway,
so the token is the whole authentication boundary.

Like provider keys, the token belongs in a file rather than in
`config/gateway.yaml`, which is tracked in git and installs as
`/etc/confluente/gateway.yaml`. `token_file:` (default
`~/.secrets/confluente.key`) wins over an inline `token:`.

**Subscription sessions** send their `claude setup-token` OAuth bearer in
`Authorization` (the gateway forwards it to the Anthropic passthrough leg), so
the gateway token travels in a second header instead:

```sh
export ANTHROPIC_CUSTOM_HEADERS="X-Confluente-Token: <token from gateway.yaml>"
unset ANTHROPIC_AUTH_TOKEN                        # would displace the OAuth bearer
```

The `sk-ant-oat01-` prefix identifies a bearer as OAuth; it is published
documentation and never authenticates one. The wrappers below set both
arrangements correctly.

Ready-made wrappers do all of the above for you — see
[Claude Code wrappers](#claude-code-wrappers). The RPM ships a standalone
launcher, `confluente-claude`; a source checkout provides the shell functions
below.

## Claude Code wrappers

**Packaged install:** `confluente-claude [model] [args…]` — a self-contained
launcher that checks for the `claude` CLI, starts the gateway if it is not
answering (user unit, else a temporary instance it stops on exit), sets the
routing environment and runs Claude Code; nothing leaks into your shell.
`confluente-claude -s` starts a subscription session. See
`confluente-claude(1)`.

**Source checkout:** Bash functions that point Claude Code at the gateway:
[`tools/ccgw.sh`](tools/ccgw.sh). Install by sourcing from `~/.bashrc` (the
script versions with the repo, docs and all):

```sh
source "$HOME/Workspace/experiments/confluente/tools/ccgw.sh"   # add this line to ~/.bashrc
```

| Function | `ANTHROPIC_MODEL` | Purpose |
|---|---|---|
| `ccgw` | `auto` | two-driver routing — cheapest capable model per request |
| `ccdeepflash` | `deepseek-flash` | DeepSeek entry tier pinned (cheap off-peak) |
| `ccdeeppro` | `deepseek-v4-pro` | DeepSeek flagship pinned (`tool-use:reliable`) |
| `ccglm` | `glm-5.3` | Z.ai flagship pinned |
| `ccglmflash` | `glm-5.3-flash` | Z.ai flash pinned (promo until 2026-09-09) |
| `cckimi` | `kimi-k3` | Kimi flagship pinned |
| `ccqwenflash` | `qwen3.7-flash` | cheap flat leg — stand-in during DeepSeek peak hours |
| `ccqwenmax` | `qwen3.8-max` | Qwen flagship pinned (expensive — extreme jobs only) |
| `ccollama` | `ollama-coder` | Local Ollama model pinned, code-specialized — see below |
| `ccollamaqwen3` | `ollama-qwen3` | Local Ollama model pinned, general instruct — see below |

What they do: read `bind`/`token` from `config/gateway.yaml` (no secret is
copied into the shell config), fail fast with a start hint if `/healthz`
doesn't answer, then export the gateway env contract (`ANTHROPIC_MODEL`,
`ANTHROPIC_SMALL_FAST_MODEL=auto`, model discovery, unknown-model window
enforcement disabled — the gateway's `/v1/models` advertises the real
`context_window` per model) and launch `claude "$@"`. Switching models never
touches key config.

The wrappers do not alter Claude Code's own settings: the variables live only
in the `claude` process they start, no client preference (effort, permissions)
is set, and `~/.claude` is never written. One thing is outside their control:
typing `/model <id>` in a session makes Claude Code save that id as its
default for all later sessions. Switch with the `/model` picker and `s` (this
session only), or start the wrapper for the model you want; the wrappers print
a notice on exit if the saved default changed.

Add a model with one line: `ccglm47() { _ccgw glm-4.7 "$@"; }`. Every provider
goes through the gateway — a `ccdeepflash`/`ccdeeppro`/`ccqwenflash` left over
in `~/.bashrc` from before it existed is shadowed by the sourced script, and
can be deleted.

**Local models (Ollama):** `config/models.yaml` registers two, both
`auto_eligible: true`: `ollama-coder` (`qwen2.5-coder:7b`, code-specialized)
and `ollama-qwen3` (`qwen3:8b`, general instruct). Their `upstream` tags are
built locally with an 8192-token context, the size measured on a 6 GB GPU;
create the same tags or put your own model there, then restart the gateway.
Set `auto_eligible: false` to reach a model only by name (`ccollama`,
`/model <id>`, `force`, or an agent file), so that its `$0` price never wins
an `auto` request. See
[Configuration](docs/reference/configuration.md#local-models-ollama).

**Local models (Colibri):** [Colibri](https://github.com/JustVugg/colibri)
runs larger Mixture-of-Experts models on CPU and GPU together. Its provider
and model entries ship commented out. See
[Configuration](docs/reference/configuration.md#local-models-colibri).

## Organized mode

A strong model plans, designs and reviews; a local model writes the code. The
split is declared in the client: the main session runs on one model, and a
Claude Code subagent names another. The gateway routes each request to the
model it names and never judges how hard a prompt is. The steps below are for
Claude Code; for opencode there is a script at the end of step 3.

**1. Register a local coder.** The gateway must know the local model: where it
is served (a provider in `config/providers.yaml`) and what it can do (an entry
in `config/models.yaml`). [`templates/local-coders/`](templates/local-coders/)
has presets, tested on a laptop with 32 GB of RAM and a 6 GB GPU:

| Preset | Model | Quantization | Context | Needs | Speed |
|---|---|---|---|---|---|
| `colibri-bonsai2-9b-ternary-q2-32k` | Ternary-Bonsai-2 9B | Q2_0 (ternary) | 32k | 2.4 GB of GPU memory | about 30 tok/s |
| `ollama-qwen2.5-coder-7b-q4km-8k` | Qwen2.5-Coder 7B | Q4_K_M (4-bit) | 8k | 6 GB GPU | about 40 tok/s |
| `colibri-qwen3-coder-30b-a3b-q3kxl-32k` | Qwen3-Coder 30B-A3B | UD-Q3_K_XL (3-bit) | 32k | 6 GB GPU, about 18 GB RAM | 6–18 tok/s |

Take a Colibri preset to change existing code: Bonsai is small and fast,
Qwen3-Coder is larger and made for coding. Use the Ollama one for new, small
files, because the 7B model often rewrites a file before reading it.

With Colibri (for Bonsai, change the directory and use `--model bonsai-9b`):

```sh
P=templates/local-coders/colibri-qwen3-coder-30b-a3b-q3kxl-32k
coli setup --model qwen3-coder-q3 --no-start   # once: downloads 13.8 GB
cat $P/providers.yaml >> config/providers.yaml # once
cat $P/models.yaml    >> config/models.yaml    # once
sh $P/serve.sh                                 # leave it running
```

With Ollama (its provider is already in `config/providers.yaml`):

```sh
P=templates/local-coders/ollama-qwen2.5-coder-7b-q4km-8k
ollama pull qwen2.5-coder:7b
ollama create qwen2.5-coder:7b-8k -f $P/Modelfile   # adds the 8k window
cat $P/models.yaml >> config/models.yaml            # once
```

Restart the gateway: the startup log and `/v1/models` now list the preset name
as a model id. With the RPM, the config directory is `~/.config/confluente`
and the templates are in `/usr/share/doc/confluente/templates`.

`ollama-coder`, which ships registered, is the same Ollama model under a short
name; it needs the same `ollama create` step. `colibri-coder`, commented out in
`config/models.yaml`, is the same Colibri model.

**2. Add the implementer agent** (a Claude Code subagent file) to the project you work on. Each preset has
one that already names its model:

```sh
mkdir -p /path/to/project/.claude/agents
cp $P/implementer.md /path/to/project/.claude/agents/
```

**3. Start the session on the planner**:

```sh
ccclaude --model claude-opus-5   # Claude subscription
cckimi                           # or Kimi K3
ccdeeppro                        # or DeepSeek Pro
```

Then ask it to plan the work and delegate the edits to `implementer`.
[`templates/organized-mode/`](templates/organized-mode/) has a ready pair with
GLM-5.3-Flash (Z.ai API) as the planner and Qwen3-Coder on Colibri.

**With opencode**, one script does all of this. It starts Colibri and the
gateway if needed, stops what it started, and does not touch your opencode
configuration:

```sh
tools/opencode-colibri.sh --coder bonsai-9b --register   # once
tools/opencode-colibri.sh --coder bonsai-9b              # cloud planner, local coder
tools/opencode-colibri.sh --coder bonsai-9b --local      # local only
alias occolibri="$PWD/tools/opencode-colibri.sh"         # optional
```

Without `--coder` it uses Qwen3-Coder. It never downloads a model unless you
add `--pull`, and keeps Colibri's own Hugging Face traffic switched off;
`--check` shows where your Colibri comes from and whether it has that switch.

What to expect:

- **Keep the agent small.** Leave it at one or two tools and a short prompt.
  The local models are verified only with simple tool schemas.
- **Failover can cost money.** If the local model is stopped or busy, the
  gateway sends the request to the next capable model, which may be a paid
  one. The ledger records it as `forced-failover`.
- **Local is slow.** Before these presets, a small plan-and-implement task
  with Colibri took about five minutes on a busy machine. Run Colibri or
  Ollama, not both: each wants the whole GPU.

**Status:** the setup above works today. Role names (`confluente-plan`,
`confluente-impl`), each backed by a pool of models, are a draft and not
implemented yet: [`spec-organized-mode.md`](spec-organized-mode.md).

## Other coding agents

Confluente serves the Anthropic Messages API, so any agent that accepts a
custom Anthropic base URL can use it with the gateway token as API key and
`auto` as the model. No gateway change needed.

| Agent | Status | Setting |
|---|---|---|
| opencode | verified live | `options.baseURL` = `http://127.0.0.1:8787/v1` |
| aider | verified live | `ANTHROPIC_API_BASE=http://127.0.0.1:8787`, `--model anthropic/auto` |
| goose | per docs | `ANTHROPIC_HOST=http://127.0.0.1:8787` |
| Kilo Code | per docs | `options.baseURL` in `kilo.json` (global config) |
| Zed | per docs | `language_models.anthropic_compatible.<name>.api_url` |

```sh
# aider example (aider-chat needs Python 3.12: uv tool install --python 3.12 aider-chat)
export ANTHROPIC_API_KEY="$(cat ~/.secrets/confluente.key)"
export ANTHROPIC_API_BASE=http://127.0.0.1:8787
aider --model anthropic/auto --no-show-model-warnings
```

Step-by-step setup for the two tested agents:
[`docs/getting-started/other-agents.md`](docs/getting-started/other-agents.md).
Full snippets, plus crush, qwen-code, Cline and Continue, and the OpenAI-only
clients (codex, gemini-cli) that would need a new front:
[`docs/project/clients.md`](docs/project/clients.md).

## Auto mode classifier

Claude Code's "auto" permission mode judges Bash safety with a classifier
request — an ordinary `/v1/messages` call carrying `query_source: "auto_mode"`
(third-party model sessions route it to the same gateway as the conversation).
The gateway supports these requests natively:

- **detection** — `query_source: "auto_mode"` marks the request as a classifier
  call (ledger entries get `"classifier": true`);
- **routing floor** — unpinned classifier requests must land on the reliable
  tool-use tier even though they carry no tools, so a cheap speed-tier model
  can't mangle the verdict format; a concrete `/model` pin is still honored;
- **verdict sanitizer** — the client parses exactly one `<severity>N</severity>`
  or `<block>yes|no</block>` text tag and fails closed on anything else
  ("Auto mode could not evaluate this action"). The gateway buffers the
  backend response and re-emits a single clean verdict extracted from it
  (fail-closed deny if unparseable), instead of relaying backend text
  verbatim — which fails on missing spaces, double tags, or `max_tokens`
  stops. On Z.ai's always-thinking models, thinking is capped
  (`enabled` + 1024 budget) so the verdict lands in visible text.

No client-side workaround needed; all permission modes work through the
gateway.

**Server-side checks** ([classifier billing](https://code.claude.com/docs/en/auto-mode-classifier-billing)):
Claude Code 2.1.278+ asks the server to run these checks inside the session's
own requests (the `safeguards` request field, answered in `safeguard_results`),
and doesn't bill them. Only Anthropic can run them. On the anthropic leg the
gateway forwards `safeguards` and relays `safeguard_results` unchanged. DeepSeek,
Z.ai, Kimi and Qwen can't run them. The static wrappers and `confluente-claude`
therefore export `CLAUDE_CODE_AUTO_MODE_SERVER=0`, which stops Claude Code
asking and suppresses the "this session isn't eligible" notice. Subscription
sessions (`ccclaude`, `confluente-claude -s`) leave it unset, because their
requests can reach Anthropic.

Upstream 400s reach the client as 400s carrying the upstream's `error.message`
(scrubbed). Claude Code recovers from some rejections, such as thinking
signatures or a rejected `thinking` field, by matching that wording. A generic
529 hid it and was retried ten times.

## Forcing a model

| Lever | How | Scope |
|---|---|---|
| `/model` picker in Claude Code, `s` to apply | `export ANTHROPIC_MODEL=auto`, then pick `glm-5.3-flash` and press `s` | session (typed `/model <id>` also saves it as Claude Code's default) |
| `dotnet run --project src/Confluente -- force glm-5.3-flash` | writes `.force` in config dir | global |
| `dotnet run --project src/Confluente -- force auto` | clears the pin | — |
| `default_model: glm-5.3-flash` in `gateway.yaml` | non-`auto` value acts as a pin | global |

Forcing bypasses both drivers by design.

## Routing (the two drivers)

1. **Capability filter** — derived from request structure only: tools →
   `tool-use:basic`; ≥3 tools or nested/`anyOf` schemas → `tool-use:reliable`
   (implies basic); `thinking` param → `thinking`; image blocks → `vision`;
   context must fit. Models are filtered by `caps:` in `models.yaml`.
2. **Cost ranking** — cheapest remaining candidate wins:
   `cost_in × est_prompt_tokens + cost_out × max_tokens`.

Route reason, token counts, cost estimate and latency land in
`config/ledger/*.jsonl` (or `ledger_dir:` in gateway.yaml).

## Logging

The operational log (startup, one line per request, failovers, upstream
errors) can go to any mix of `console`, a plain-text `file`, the systemd
journal (native, with `CONFLUENTE_*` fields per request), syslog
(`unix:/dev/log`, UDP, TCP or TLS to a remote rsyslog) and JSON lines, each
with its own level:

```yaml
# gateway.yaml
logging:
  sinks:
    - type: journald
    - type: syslog
      target: tls://logs.example.lan:6514
      ca_file: /etc/pki/rsyslog/ca.pem
      incidents: true          # also ship every incidents.jsonl row
```

Without a `logging:` block the gateway writes to the journal when systemd
started it and to the console otherwise; `sinks: [{type: file}]` forces file
mode. Anything a sink cannot deliver (journal socket missing, syslog
unreachable, queue full) goes to a fallback text file, `confluente.log` in the
ledger directory, with a notice when the sink fails and when it recovers.
Logging never blocks a request. See
[`docs/operations/logging.md`](docs/operations/logging.md).

## Dashboard

`confluente-dashboard` is an optional, separately packaged web view of what the
gateway did: requests served, cost per provider and model, p50/p95 latency,
and every incident — upstream errors, failovers, quarantines, credit
exhaustion. It runs as its own process on its own port, so the port holding
your provider keys keeps serving nothing but the API.

```sh
openssl rand -hex 24 > ~/.secrets/confluente-dashboard.key
chmod 600 ~/.secrets/confluente-dashboard.key
# point token_file at it in config/dashboard.yaml, then:
dotnet run --project src/Confluente.Dashboard -- "$PWD/config"
```

Then open <http://127.0.0.1:8788>. History comes from the ledger files on disk
(so it survives a gateway restart, and is readable while the gateway is down);
live state — which providers and models are benched right now, subscription
quota, the model registry — is polled from the gateway's authenticated
`GET /stats`. Updates stream over SSE.

Bootstrap 5.3 is bundled rather than loaded from a CDN, the page runs under a
CSP with no inline script, and a CycloneDX SBOM of the bundled components is
generated by `tools/sbom.sh` and ships with the package. The dashboard holds
no provider key, writes nothing to the ledger, and exposes no endpoint that
changes the gateway's behaviour.

The same numbers without a browser:

```sh
curl -s -H "Authorization: Bearer $TOKEN" 'http://127.0.0.1:8787/stats?days=7' | jq
```

See [`docs/operations/dashboard.md`](docs/operations/dashboard.md).

## Prices

`config/models.yaml` prices are seeds (off-peak values + peak windows). Fetch
the authoritative matrices:

```sh
dotnet run --project src/Confluente -- prices update
```

- Source: the provider pricing pages —
  `api-docs.deepseek.com/quick_start/pricing`,
  `docs.z.ai/guides/overview/pricing`,
  `platform.kimi.ai/docs/pricing/chat-*`,
  `www.qwencloud.com/models/<id>` (marketplace) — with the OpenRouter public
  API as fallback for any model still missing.
- Time-of-day aware: DeepSeek models carry peak windows (01–04 & 06–10 UTC,
  weekdays; off-peak = half rate). The router scores candidates at the current
  UTC time and records `price_tier` (`flat|peak|off-peak`) in the ledger.
- Stored in `config/prices.json`; stale (> `price_ttl_days`, default 7),
  never-fetched, or promo-expired (`promo_until` passed, e.g.
  glm-5.3-flash) prices trigger a startup warning.
- Pin values manually in `config/prices.overrides.yaml` (wins over everything,
  never flagged stale).

## Dry-run

Set `dry_run: true` in `gateway.yaml`: requests get the routing decision as
the reply (model, reason, cost estimate), no backend call, no key needed.
Useful with curl to check what `auto` picks.

## Version

The release version lives in `src/Confluente/Confluente.csproj` (`<Version>`)
— the single source of truth; releases are tagged `vX.Y.Z` on master.

```sh
dotnet run --project src/Confluente -- --version   # → confluente 0.2.0
```

Printed at startup and by `--version`.

## Config

| File | Purpose |
|---|---|
| `config/gateway.yaml` | bind, auth token, default model, ledger dir, dry-run, TTL |
| `config/providers.yaml` | api_base, wire (openai / anthropic), key_file / key_env |
| `config/models.yaml` | models: caps, context, prices (seeds), or_slug, key_file |
| `config/prices.json` | fetched price store (generated) |
| `config/prices.overrides.yaml` | manual price pins (optional) |
| `config/.force` | global model pin (written by `force`) |

## SBOM

A CycloneDX software bill of materials is generated for both projects,
covering the NuGet graph and the vendored web assets no package manager knows
about:

```sh
dotnet tool install --global CycloneDX     # once
tools/sbom.sh                              # writes sbom/*.cdx.json
tools/sbom.sh --check                      # CI: fails if out of date
```

`--check` also fails when a vendored asset changed without
`wwwroot/vendor/*/VENDOR.json` being updated in the same commit, so a bundled
component cannot silently drift from what the SBOM claims.

## Tests

The repo root has no `.sln`, so give each test project explicitly:

```sh
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false
dotnet test tests/Confluente.Tests             # gateway
dotnet test tests/Confluente.Dashboard.Tests   # dashboard
```

Golden fixtures translate canned DeepSeek streams to exact Anthropic event
sequences; router, price-store, metrics-replay and dashboard-auth behavior are
unit-tested.

## Build notes (source-built SDKs)

The .NET SDKs that some Linux distributions build from source need two
settings, both already in place; they are harmless elsewhere.
`run.sh` sets `DOTNET_NUGET_SIGNATURE_VERIFICATION=false` (such an SDK has no
working CA trust store for NuGet signatures; versions are pinned, HTTPS
integrity remains) and `<UseAppHost>false</UseAppHost>` in the csproj skips
the apphost pack whose distro RID the SDK cannot resolve. See spec §9.6.

## Documentation

Full documentation — architecture, routing model, configuration reference,
wire compatibility, operations — is built with MkDocs from `docs/`:

```sh
pip install -r docs/requirements.txt
mkdocs serve                 # preview at http://127.0.0.1:8000
mkdocs build --strict        # build to site/; fails on a broken internal link
```

Publishing is manual — copy `site/` to the web root:

```sh
mkdocs build --strict
rsync -a --delete site/ user@host:/var/www/confluente/
```

Set `site_url` in `mkdocs.yml` and `docs/CNAME` to the real domain first.

## AI disclosure

Confluente is developed with AI assistance. A portion of the code, tests and
documentation was written with Anthropic's Claude, working through Claude
Code under the maintainer's direction.

The maintainer sets the design (see [`spec.md`](spec.md)), reviews every
change before it is committed, and is responsible for what ships.

Contributions written with AI tools are welcome under the same rules as any
other: you must understand the change, have tested it, and be able to certify
the DCO sign-off described in [`CONTRIBUTING.md`](CONTRIBUTING.md).

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md). Contributions are accepted under the
AGPL with a relicensing grant, so the project keeps the option of a commercial
license later — the reasoning is in [`LICENSING.md`](LICENSING.md).

## License

Copyright © 2026 Matteo Pasotti.

Confluente is free software under the **GNU Affero General Public License
version 3 or later** (`AGPL-3.0-or-later`) — see [`LICENSE`](LICENSE).

It is network-server software, so AGPL §13 applies: if you modify Confluente
and let others reach it over a network, you must offer them the corresponding
source of your modified version. Running an unmodified copy locally carries no
obligation beyond keeping the notices.

A commercial license may be offered alongside the AGPL in the future for users
who cannot accept copyleft terms; see [`LICENSING.md`](LICENSING.md). Nothing
in that plan reduces the AGPL rights granted here.

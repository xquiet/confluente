# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

Confluente is a local ASP.NET Core (.NET 10) gateway that emulates the Anthropic Messages API for Claude Code and routes each request to a backend LLM (DeepSeek, Z.ai/GLM, Kimi, Qwen, optional Ollama, and Anthropic itself via subscription passthrough). `spec.md` is the design spec; `docs/` is the user documentation (MkDocs).

`src/Confluente.Dashboard/` is a **separate, separately packaged** read-only web UI over the gateway's ledger and its `/stats` endpoint. It must stay optional: the gateway never depends on it, and nothing may move into the gateway process to serve it.

**Hard invariants, from CONTRIBUTING.md:**
- Routing uses exactly two drivers: **capabilities**, then **cost**. Do not add a third driver (latency, load balancing, content heuristics) unless `spec.md` changes first.
- Capability derivation reads request **structure** only: tool count, schema shape, `thinking`, image blocks. It never inspects prompt content. Session affinity keys on a *hash* of the credential, system prompt and first message, and reads nothing inside it.
- Never log key material. Provider keys and passthrough bearers reach the ledger only as SHA-256 fingerprints. Errors name the key's *source* (file path or env var), never its value.
- Default bind is `127.0.0.1`. The gateway token is the whole auth boundary, so a change that makes a non-loopback bind easier must explain the auth model behind it.

## Commands

An SDK built from source by a Linux distribution needs `DOTNET_NUGET_SIGNATURE_VERIFICATION=false` for restore. NuGet has no working CA trust store for signatures there, and `run.sh` sets the variable. The repo root has no `.sln`, so give the project path.

```sh
dotnet build src/Confluente
dotnet test tests/Confluente.Tests
dotnet build src/Confluente.Dashboard
dotnet test tests/Confluente.Dashboard.Tests

./run.sh [config-dir]                                    # run the gateway (default ./config)
dotnet run --project src/Confluente -- prices update     # refresh config/prices.json from provider pages
dotnet run --project src/Confluente -- force <model|auto> # write/clear config/.force global pin

./run.sh --dashboard [config-dir]                        # run the dashboard (default ./config)
tools/sbom.sh [project]                                  # regenerate sbom/*.cdx.json
tools/sbom.sh --check                                    # CI gate: fails if an SBOM is stale

mkdocs build --strict                                    # docs; fails on broken internal links
python3 tools/mock-upstream.py <port> [fixture.sse] [--anthropic] [--429-once]  # keyless smoke-test upstream
```

Run one test or one class with a filter:

```sh
dotnet test tests/Confluente.Tests --filter "FullyQualifiedName~RouterTests"
dotnet test tests/Confluente.Tests --filter "FullyQualifiedName~PercentileOfAnEmptySampleIsNullNotZero"
```

xUnit here exposes no `Name=` trait, so `--filter "Name=<method>"` matches
nothing and exits "passed" with zero tests run — use `FullyQualifiedName~`
(substring) or a full `DisplayName=`.

Pass an **absolute** config dir to `dotnet run`. It launches the app with CWD set to the project directory, so a relative path silently misses the real `config/`. `run.sh` handles this.

Set `dry_run: true` in `config/gateway.yaml` to make requests return the routing decision with no backend call and no key. Use it to check what `auto` picks with curl.

## Architecture

Everything lives in one process under `src/Confluente/`. `Program.cs` holds the CLI subcommands, the HTTP endpoints (`/v1/messages`, `/v1/messages/count_tokens`, `/v1/models`, `/healthz`, `/stats`), orchestration and error mapping. A request goes through these steps:

1. **Dispatch on `provider.wire`:**
   - `anthropic`: `Providers/AnthropicNativeClient.cs` relays the request near-verbatim. It fixes the upstream's strict spots (tool_choice shape, client-synthesized thinking blocks), rewrites the model id, and passes unknown fields through `JsonExtensionData`. It also harvests `anthropic-ratelimit-unified-*` utilization headers for `QuotaTracker`.
   - `openai`: `Translator.ToChat` converts Anthropic to Chat Completions. `Providers/OpenAiCompatClient.cs` calls upstream, and `StreamRelay` (in `Translator.cs`) rebuilds Anthropic's indexed content-block SSE from OpenAI's flat deltas. This is the lossy direction. The system prompt becomes a leading message, a text+tool_use turn splits in two, and tool_result blocks become `tool`-role messages.
   - Wire DTOs live in `Wire/Anthropic.cs` and `Wire/OpenAi.cs`.
2. **Classifier requests** (`ClassifierGuard.cs`). `query_source: "auto_mode"` marks Claude Code's permission-classifier calls. When unpinned they get a `tool-use:reliable` floor. The response is buffered and re-emitted as exactly one clean `<severity>`/`<block>` verdict, with a fail-closed deny if none can be parsed.
3. **Failure handling.** A non-400 upstream error gives the provider a strike and re-routes exactly once with that provider excluded. A 400 is terminal and reaches the client with the upstream message scrubbed (`SecretScrub.cs`). Repeated failures quarantine the provider. A 429 on the anthropic leg quarantines the *model*. When no model is usable, or a key is missing, the client gets a 529 with a diagnostic and never a silent fallback.

**Dashboard** (`src/Confluente.Dashboard/`). Own process, own port (8788), own token, own `dashboard.yaml`. Two data halves: `Reading/ReportStore.cs` replays the ledger/incident files (reusing the gateway's `ReplayWindow`, never a copy of the walk), and `Reading/GatewayProbe.cs` polls `/stats` on a timer for live state the files cannot carry (quarantines, quota, registry). `/api/overview` returns both at one instant; the browser gets it over SSE. The frontend is HTML5 + vendored Bootstrap 5.3 + vanilla ES modules under `wwwroot/` — no build step, no CDN, no inline script (the CSP has no `unsafe-inline`), every label inserted with `textContent`. Charts are hand-drawn SVG in `js/charts.js` against CSS custom properties; the categorical palette's slot order is a colourblind-safety mechanism, so assign from slot 1 upward and never cycle past 8.

**Config** (`Config.cs`, YAML via YamlDotNet): `gateway.yaml` (bind, token_file, default_model, affinity, quota limits, dry_run), `providers.yaml` (api_base, wire, auth, key_file/key_env), `models.yaml` (caps, context, seed prices, quality, subscription, or_slug, auto_eligible). Keys resolve in order model `key_file` → provider `key_file` → provider `key_env` and are re-read per request. On `api_base`, the anthropic leg appends `/v1/messages`, so its base carries any `/anthropic` path. The openai leg appends `/v1/chat/completions`, so its base must **not** include `/v1`.

**Prices** (`PriceStore.cs`, `PriceUpdater.cs`, `Pricing.cs`). `models.yaml` prices are only seeds. `prices update` scrapes the provider pricing pages, falling back to OpenRouter when a model has an `or_slug`. `prices.overrides.yaml` wins over everything. DeepSeek has peak and off-peak windows. A new provider's fetcher has to be wired into the `fetchers` array in `Program.cs`.

Most new providers are config-only: one block in `providers.yaml` plus model entries in `models.yaml`.

## Conventions

- **Vendored web assets.** `wwwroot/vendor/<name>/VENDOR.json` declares each one (version, licence, upstream URL, archive SHA-256). Replacing an asset means updating that manifest and re-running `tools/sbom.sh` in the same commit — `tools/sbom.sh --check` fails otherwise, and the file hashes ship in the package.
- **Tests.** Every wire-format change needs a test. Every routing change needs a `RouterTests` case pinning the decision, because a routing regression costs money without failing anything. The SSE fixtures in `tests/Confluente.Tests/Fixtures/` are recorded upstream traffic: regenerate them instead of hand-editing.
- **Comments.** Comments that explain an upstream quirk found live are load-bearing; do not compress them away. Examples: `WhenWritingNull` on optionals, the `stream` field's nullability (classifier calls omit it and expect JSON, not SSE), the `query_source` strip.
- **Docs.** Public types and members need XML `///` docs. CS1591 warns on any that are missing.
- **SPDX header.** New files start with:
  `// SPDX-FileCopyrightText: <year> <name> <email>` / `// SPDX-License-Identifier: AGPL-3.0-or-later`.
- **Commits.** Use `type: short imperative summary`, where type is one of `feat|fix|build|config|docs|test|refactor`.
- **Version.** `<Version>` in `src/Confluente/Confluente.csproj` is the single source of truth for the gateway, and for the RPM (`confluente.spec` must be bumped to match). The dashboard carries its own `<Version>` in its csproj and moves independently; the spec does not force `%{version}` onto it. Releases are tagged `vX.Y.Z` on master.
  `confluente.spec` is **local-only**: gitignored, never committed or pushed (history was rewritten to drop it). It lives at the repo root on this machine, with a backup in `~/confluente-local-only/`.
- **Observability.** `/stats` and the dashboard are the surfaces for "how is it doing". `Metrics.cs` holds the process counters plus `ReplayWindow`, the bounded ledger/incident replay both the endpoint and the dashboard use — never write a second copy of that walk. Counters hang off `Ledger.OnAppend` rather than a call at each write site, so a new write path cannot go uncounted. `plans/observability.md` records the design decisions and what shipped.
- **Packaging.** `confluente.spec` (RPM, local-only — see Version above) and the files in `packaging/` cover it; `packaging/README.md` has the build steps. Bumping YamlDotNet means updating the csproj `PackageReference`, the spec's `%global yamldotnet_ver` and the vendored `.nupkg` together.
- **Docs to update.** A user-visible behavior change usually needs edits to `docs/` (reference and concepts pages) and often to `README.md`.

## Organized mode: delegate edits

This project runs in organized mode (`spec-organized-mode.md`): the session model plans and reviews, a local model writes the code. Delegate every file edit — creating, changing or deleting file content — to the `implementer` agent (`.claude/agents/implementer.md`); do not edit files directly with your own tools. Give it one file per instruction, the exact change, and the check to run. Review its diff afterwards. Exceptions, where editing directly is fine: this file and other `.claude/` configuration, fixes the implementer got wrong twice, and conflict resolution mid-rebase.

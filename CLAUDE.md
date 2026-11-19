# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

Confluente is a local ASP.NET Core (.NET 10) gateway that emulates the Anthropic Messages API for Claude Code and routes each request to a backend LLM (DeepSeek, Z.ai/GLM, Kimi, Qwen, optional Ollama, and Anthropic itself via subscription passthrough). `spec.md` is the design spec; `docs/` is the user documentation (MkDocs).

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
dotnet test tests/Confluente.Tests --filter "FullyQualifiedName~RouterTests"          # one class
dotnet test tests/Confluente.Tests --filter "FullyQualifiedName~RouterTests.SomeFact"  # one test

./run.sh [config-dir]                                    # run the gateway (default ./config)
dotnet run --project src/Confluente -- prices update     # refresh config/prices.json from provider pages
dotnet run --project src/Confluente -- force <model|auto> # write/clear config/.force global pin
dotnet run --project src/Confluente -- --version

mkdocs build --strict                                    # docs; fails on broken internal links
python3 tools/mock-upstream.py <port> [fixture.sse] [--anthropic] [--429-once]  # keyless smoke-test upstream
```

Pass an **absolute** config dir to `dotnet run`. It launches the app with CWD set to the project directory, so a relative path silently misses the real `config/`. `run.sh` handles this.

Set `dry_run: true` in `config/gateway.yaml` to make requests return the routing decision with no backend call and no key. Use it to check what `auto` picks with curl.

## Architecture

Everything lives in one process under `src/Confluente/`. `Program.cs` holds the CLI subcommands, the HTTP endpoints (`/v1/messages`, `/v1/messages/count_tokens`, `/v1/models`, `/healthz`), orchestration and error mapping. A request goes through these steps:

1. **Auth** (`Auth.cs`, `HostGuard.cs`). The `auth` mode in `gateway.yaml` is `static`, `subscription` or `both` (the default). Every mode requires the gateway token. In `static`, the token arrives as the bearer (`Authorization` or `x-api-key`). In `subscription`, the bearer must be an OAuth token (`sk-ant-oat01-…`, recognized by prefix only and forwarded upstream), and the gateway token arrives in `X-Confluente-Token`.
2. **Route** (`Router.cs`). `Capabilities.Derive` maps request structure to tags. Tools → `tool-use:basic`. ≥3 tools or nested/`anyOf` schemas → `tool-use:reliable`. `thinking` → `thinking`. Images → `vision`. The context window must fit. Models whose `caps:` in `models.yaml` lack a tag are filtered out, as are models removed by `Quarantine`, `FailureTracker` or the subscription quota filter. The cheapest survivor wins, scored at the current UTC price tier and divided by the model's `quality` weight. Ties go first to a non-subscription model, then to the larger context. With affinity on, `SessionTracker` prices a warm model's cached prefix at its cache-hit rate. A forced route (request model, `.force`, non-`auto` `default_model`) bypasses all of this.
3. **Dispatch on `provider.wire`:**
   - `anthropic`: `Providers/AnthropicNativeClient.cs` relays the request near-verbatim. It fixes the upstream's strict spots (tool_choice shape, client-synthesized thinking blocks), rewrites the model id, and passes unknown fields through `JsonExtensionData`. It also harvests `anthropic-ratelimit-unified-*` utilization headers for `QuotaTracker`.
   - `openai`: `Translator.ToChat` converts Anthropic to Chat Completions. `Providers/OpenAiCompatClient.cs` calls upstream, and `StreamRelay` (in `Translator.cs`) rebuilds Anthropic's indexed content-block SSE from OpenAI's flat deltas. This is the lossy direction. The system prompt becomes a leading message, a text+tool_use turn splits in two, and tool_result blocks become `tool`-role messages.
   - Wire DTOs live in `Wire/Anthropic.cs` and `Wire/OpenAi.cs`.
4. **Classifier requests** (`ClassifierGuard.cs`). `query_source: "auto_mode"` marks Claude Code's permission-classifier calls. When unpinned they get a `tool-use:reliable` floor. The response is buffered and re-emitted as exactly one clean `<severity>`/`<block>` verdict, with a fail-closed deny if none can be parsed.
5. **Failure handling.** A non-400 upstream error gives the provider a strike and re-routes exactly once with that provider excluded. A 400 is terminal and reaches the client with the upstream message scrubbed (`SecretScrub.cs`). Repeated failures quarantine the provider. A 429 on the anthropic leg quarantines the *model*. When no model is usable, or a key is missing, the client gets a 529 with a diagnostic and never a silent fallback.
6. **Logging** (`Logging/`). Server-side output goes through `Microsoft.Extensions.Logging` to in-house sinks (`ConsoleSink`, `FileSink`, `JournaldSink`, `SyslogSink`, `JsonSink`), configured by `logging:` in `gateway.yaml`. There are no NuGet dependencies: journald and syslog are written on the wire protocols. With no config the gateway auto-selects journald under systemd and console otherwise. `LogRecord.From` scrubs every message and string field. The socket sinks send through a bounded `BackgroundQueue` that never blocks a request. Anything a sink can't deliver (send error, full queue, still queued at shutdown) goes through `LogSink.Divert` to the fallback `FileSink` (`<ledger_dir>/confluente.log` by default), with degraded and recovered notices. `LogRecord.From` reuses one record per log call across sinks, so `FileSink.EmitDiverted` can de-duplicate it when several sinks fail. The gateway's own events use `log.Info/Warn/...` with `(name, value)` fields, which reach the structured sinks. Categories: `Confluente` (gateway), `Confluente.Requests`, `Confluente.Incidents` (opt-in per sink). The CLI subcommands still print to the console directly.
7. **Ledger** (`Ledger.cs`). Each request appends one JSON line to `config/ledger/requests.jsonl`, rolled over daily, covering route reason, tokens, cache tokens, cost estimate and actual, price tier, and quota headers. `QuotaTracker` replays it on startup. `Incidents.cs` writes operational issues to `incidents.jsonl`.

**Config** (`Config.cs`, YAML via YamlDotNet): `gateway.yaml` (bind, token_file, default_model, affinity, quota limits, dry_run), `providers.yaml` (api_base, wire, auth, key_file/key_env), `models.yaml` (caps, context, seed prices, quality, subscription, or_slug, auto_eligible). Keys resolve in order model `key_file` → provider `key_file` → provider `key_env` and are re-read per request. On `api_base`, the anthropic leg appends `/v1/messages`, so its base carries any `/anthropic` path. The openai leg appends `/v1/chat/completions`, so its base must **not** include `/v1`.

**Prices** (`PriceStore.cs`, `PriceUpdater.cs`, `Pricing.cs`). `models.yaml` prices are only seeds. `prices update` scrapes the provider pricing pages, falling back to OpenRouter when a model has an `or_slug`. `prices.overrides.yaml` wins over everything. DeepSeek has peak and off-peak windows. A new provider's fetcher has to be wired into the `fetchers` array in `Program.cs`.

Most new providers are config-only: one block in `providers.yaml` plus model entries in `models.yaml`.

## Conventions

- **Tests.** Every wire-format change needs a test. Every routing change needs a `RouterTests` case pinning the decision, because a routing regression costs money without failing anything. The SSE fixtures in `tests/Confluente.Tests/Fixtures/` are recorded upstream traffic: regenerate them instead of hand-editing.
- **Comments.** Comments that explain an upstream quirk found live are load-bearing; do not compress them away. Examples: `WhenWritingNull` on optionals, the `stream` field's nullability (classifier calls omit it and expect JSON, not SSE), the `query_source` strip.
- **Docs.** Public types and members need XML `///` docs. CS1591 warns on any that are missing.
- **SPDX header.** New files start with:
  `// SPDX-FileCopyrightText: <year> <name> <email>` / `// SPDX-License-Identifier: AGPL-3.0-or-later`.
- **Commits.** Use `type: short imperative summary`, where type is one of `feat|fix|build|config|docs|test|refactor`.
- **Version.** The single source of truth is `<Version>` in `src/Confluente/Confluente.csproj`. Releases are tagged `vX.Y.Z` on master.
- **Packaging.** `confluente.spec` (RPM) and the files in `packaging/` cover it; `packaging/README.md` has the build steps. Bumping YamlDotNet means updating the csproj `PackageReference`, the spec's `%global yamldotnet_ver` and the vendored `.nupkg` together.
- **Docs to update.** A user-visible behavior change usually needs edits to `docs/` (reference and concepts pages) and often to `README.md`.

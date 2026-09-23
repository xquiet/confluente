# Clients other than Claude Code

Confluente emulates the Anthropic Messages API, so any client that can be
pointed at a custom Anthropic-compatible base URL can use it today. This page
is the compatibility matrix for the FOSS coding-agent clients worth
considering, and states exactly what gateway modifications (if any) each one
requires.

Facts checked against each project's documentation and source on **2026-09-23**.
Claims that could not be verified are marked *(unverified)*.

## How the gateway looks to a client

| Surface | Shape |
|---|---|
| `POST /v1/messages` | Anthropic Messages API (SSE streaming + JSON) |
| `POST /v1/messages/count_tokens` | Anthropic token estimate |
| `GET /v1/models` | Anthropic-shaped model list, `auto` first |
| `GET /healthz` | open liveness probe |

Auth: every client sends the gateway token as `Authorization: Bearer <token>`
(or `x-api-key: <token>`) — static mode. Subscription mode (OAuth bearer +
`X-Confluente-Token`) is Claude Code-specific and irrelevant to other clients.

Nothing outside the Anthropic wire exists: no `/v1/chat/completions`, no
`/v1/responses`. That single fact is the whole compatibility story — clients
split on which wire they speak.

## Matrix

| Client | License | Language | Anthropic wire | Custom base URL | Zero gateway change |
|---|---|---|---|---|---|
| opencode | MIT | TypeScript | yes (`@ai-sdk/anthropic`) | `options.baseURL` | **yes** |
| crush | FSL-1.1-MIT¹ | Go | yes (`--type anthropic`) | `--base-url` | **yes** |
| goose | Apache-2.0 | Rust | yes | `ANTHROPIC_HOST` | **yes** |
| qwen-code | Apache-2.0 | TypeScript | yes | `ANTHROPIC_BASE_URL` | **yes** |
| Cline | Apache-2.0 | TypeScript | yes | `baseURL` (UI toggle) | **yes** |
| Continue | Apache-2.0 | TypeScript | yes | `apiBase` | **yes** |
| aider | Apache-2.0 | Python | no | `OPENAI_API_BASE` | no — needs `chat/completions` front |
| codex | Apache-2.0 | Rust | no (`wire_api = "responses"` only²) | `base_url` | no — needs `responses` front |
| gemini-cli | Apache-2.0 | TypeScript | no | OpenAI-compat *(unverified env names)* | no — needs `chat/completions` front |
| OpenHands / Agent Canvas | MIT | TypeScript + Python SDK | no | `base_url` (config / SDK `LLM()`) | no³ |

¹ Functional Source License 1.1 — source-available, converts to MIT after two
years. Not OSI-approved today; listed for completeness.

² Verified in `codex-rs/model-provider-info/src/lib.rs`: `enum WireApi` has
one variant, `Responses`. The config sample for Ollama/LM Studio also sets
`wire_api = "responses"` — modern Ollama serves a responses-compatible
endpoint. Codex has no Anthropic and no chat-completions wire.

³ OpenHands has one zero-change path anyway: Agent Canvas can drive external
CLIs (Claude Code, Codex, Gemini) — pointing it at the packaged
`confluente-claude` wrapper uses the gateway with no gateway modification.

Excluded: **Roo-Code** (archived on GitHub, 2026-05). **claude-code-router**
is not a client; it sits in front of Claude Code and is covered in
[`comparison.md`](comparison.md).

## Tier A — works today (configuration only)

All six need the same three things: Anthropic wire, a custom base URL, and the
gateway token as the API key. `auto` is a valid model id everywhere; clients
that let you type a model name freely (`auto`) get two-driver routing, any
concrete id (`deepseek-v4-flash`, …) pins.

### opencode

`opencode.json` (project or `~/.config/opencode/`):

```json
{
  "$schema": "https://opencode.ai/config.json",
  "provider": {
    "confluente": {
      "npm": "@ai-sdk/anthropic",
      "name": "Confluente",
      "options": {
        "baseURL": "http://127.0.0.1:8787/v1",
        "apiKey": "{file:~/.secrets/confluente.key}"
      },
      "models": {
        "auto": {}
      }
    }
  }
}
```

Select it with `/models` in the TUI. `{file:…}` keeps the token out of the
config file; a plain string or `{env:VAR}` also works. The `/v1` suffix on
`baseURL` is load-bearing: opencode's AI SDK joins only `/messages` onto the
base URL, and the gateway serves `/v1/messages` (verified live 2026-09-23 —
without `/v1` every request 404s).

### crush

```sh
crush provider add confluente \
  --type anthropic \
  --base-url "http://127.0.0.1:8787" \
  --api-key "$(cat ~/.secrets/confluente.key)"
```

### goose

```sh
export ANTHROPIC_API_KEY="$(cat ~/.secrets/confluente.key)"
export ANTHROPIC_HOST="http://127.0.0.1:8787"
goose session        # pick the Anthropic provider, model `auto`
```

### qwen-code

Same environment variables Claude Code uses — no config file at all:

```sh
export ANTHROPIC_BASE_URL="http://127.0.0.1:8787"
export ANTHROPIC_API_KEY="$(cat ~/.secrets/confluente.key)"
export ANTHROPIC_MODEL="auto"
qwen
```

`/auth` inside a session can also configure it interactively.

### Cline (VS Code)

Provider: **Anthropic** → paste the gateway token as the API key → tick
**Use custom base URL** → `http://127.0.0.1:8787` → model `auto`.

### Continue (VS Code / JetBrains / CLI)

`config.yaml`:

```yaml
models:
  - name: confluente-auto
    provider: anthropic
    model: auto
    apiKey: <gateway token>
    apiBase: http://127.0.0.1:8787/
```

The trailing slash on `apiBase` matters — Continue joins `messages` onto it.

## Tier B — needs one gateway modification

One new front unlocks the OpenAI-compat clients. The outbound side of the
problem is already solved (`Translator.cs` converts Anthropic Messages ⇄
OpenAI Chat Completions for the OpenAI-compat provider legs; the DTOs for both
wires live in `Wire/`); what is missing is the *inbound* surface.

### `POST /v1/chat/completions` — small-to-medium

Inbound OpenAI Chat request → reverse-translate to `AnthropicRequest` → same
router, classifier guard stays inert (non-Claude clients never send
`query_source`), → map the routed response back to OpenAI-style chunks for
streaming and OpenAI JSON for non-streaming. Unlocks **aider, gemini-cli,
OpenHands standard config**, and every OpenAI-compat tool.

```sh
# aider, once the front exists
export OPENAI_API_BASE="http://127.0.0.1:8787/v1"
export OPENAI_API_KEY="$(cat ~/.secrets/confluente.key)"
aider --model openai/auto
```

Auth needs no work: OpenAI clients present the same `Authorization: Bearer`
token, which `Auth.Check` already accepts.

### `POST /v1/responses` — large

Only codex needs it, and it is a different animal: the Responses API has its
own item/turn event contract, codex streams `response.created` /
`response.output_item.added` / `response.completed` events, and its token
usage fields differ from Messages. Not a translation of the existing
Translator — a third wire. Only worth it if codex becomes a daily driver.

### Not needed, ever

- **Model discovery**: every surveyed client accepts a hand-typed model id;
  none requires `/v1/models` to function (codex polls an OpenAI-shaped list —
  the Anthropic-shaped one already served would need a companion, part of the
  responses work).
- **Classifier guard / `query_source`**: Claude Code-only, inert for others.
- **Subscription mode**: Claude Code-only, keep static tokens for the rest.

## Recommendation

Enable Tier A now — it is documentation and six short config snippets, no code.
If exactly one OpenAI-compat client matters, the `chat/completions` front is
the next increment and the only one with a broad payoff; hold off on
`/v1/responses` until codex specifically is requested.

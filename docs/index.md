<p align="center">
  <img src="assets/confluente_logo_transparent.png"
       alt="Confluente" width="380">
</p>

# Confluente

Confluente is a local gateway that sits between a coding agent and a set of
LLM APIs. It is built first for **Claude Code**, and
[opencode, aider and others](getting-started/other-agents.md) work with it too. It speaks the Anthropic Messages API to the client, and routes each
request to whichever backend can serve it — switching on exactly two drivers:

<div class="grid cards" markdown>

-   **API cost**

    Every candidate model is priced for *this* request at the rate in force
    right now: peak, off-peak or flat, adjusted by a per-model quality weight.
    The cheapest wins.

-   **Model capabilities**

    Derived from the request's *structure* — how many tools, how complex their
    schemas, whether it asks for thinking or carries images. Never from what
    the prompt says.

</div>

Nothing else influences the decision. No latency heuristics, no load balancing,
no content inspection.

The agent keeps doing everything it already does — the agent loop, the tools,
context management. Confluente only emulates the Anthropic Messages API and
decides where each request goes.

## Why

Claude Code is excellent at driving a model. It is not, however, cheap to run
against a frontier model for every single request — and a great many of those
requests are small, structural, and perfectly well served by a model costing a
fiftieth as much.

Confluente makes that substitution automatic and, critically, *legible*: every
request is written to a ledger with the model chosen, why, and what it cost.

## What it is not

- **Not a proxy that improves models.** It never rewrites prompts, injects
  system text, or retries for quality.
- **Not a load balancer.** Failover exists only for an upstream 429.
- **Not multi-tenant.** It binds to loopback and assumes one trusted user.

## Supported backends

| Provider | Wire | Notes |
|---|---|---|
| DeepSeek | OpenAI-compat | Peak/off-peak pricing; the cheap default off-peak |
| Z.ai (GLM) | Anthropic-native | `always_on` thinking policy |
| Kimi (Moonshot) | Anthropic-native | `requires_on` thinking policy |
| Qwen (DashScope) | Anthropic-native | Flat pricing |
| OpenRouter | OpenAI-compat | Prices from its public catalogue |
| Anthropic | Anthropic-native | Pay-as-you-go, or Claude Pro/Max subscription passthrough |

## Where to go next

- **[Installation](getting-started/installation.md)** — build it and get it running.
- **[Quick start](getting-started/quickstart.md)** — point Claude Code at it.
- **[Routing](concepts/routing.md)** — how the two drivers actually decide.
- **[Configuration](reference/configuration.md)** — every setting, in one place.

## License

Confluente is free software under the **GNU Affero General Public License
version 3 or later**. It is network-server software, so AGPL §13 applies to
modified copies you let other people reach. See
[Licensing](project/licensing.md) — including the reasoning behind keeping a
commercial-licensing option open for the future.

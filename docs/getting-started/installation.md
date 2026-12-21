# Installation

## Requirements

- **Linux, macOS or Windows.** Development and testing happen on Linux. The
  shell scripts need Bash; on Windows use WSL, or start the gateway with
  `dotnet run`.
- **.NET 10 SDK.** `dotnet build` must work.
- **A coding agent**: Claude Code, or [another one](other-agents.md).
- **API keys** for whichever providers you enable.

## Build from source

From a checkout of the repository:

```sh
dotnet build
```

Run the test suite to confirm the build is sound:

```sh
DOTNET_NUGET_SIGNATURE_VERIFICATION=false dotnet test
```

## Install from RPM

On RPM-based distributions, build the package from `confluente.spec` in the
repository root (`packaging/README.md` has the steps) and install it with your
package manager. The package installs the gateway to `/usr/lib/confluente`, a launcher at
`/usr/bin/confluente`, configuration under `/etc/confluente/`, and a systemd
**user** unit. It runs as your own user, because it reads key files from your
home directory.

```sh
systemctl --user enable --now confluente
systemctl --user status confluente
```

### The dashboard subpackage

`confluente-dashboard` is optional and packaged separately. It is a read-only
web view of what the gateway did, running as its own process on its own port;
the gateway behaves identically whether or not it is installed.

```sh
# install the subpackage, then give it its own token
openssl rand -hex 24 > ~/.secrets/confluente-dashboard.key
chmod 600 ~/.secrets/confluente-dashboard.key
systemctl --user enable --now confluente-dashboard
```

Then open <http://127.0.0.1:8788>. Setup and configuration:
[Dashboard](../operations/dashboard.md).

## Providing API keys

Keys never live in configuration files. There are two sources:

### `key_file` (preferred)

A text file containing the bare key, conventionally under `~/.secrets/`:

```sh
mkdir -p ~/.secrets
chmod 700 ~/.secrets
printf '%s' 'sk-your-key-here' > ~/.secrets/deepseek.key
chmod 600 ~/.secrets/deepseek.key
```

Then point at it from `providers.yaml` (per provider) or `models.yaml`
(per model):

```yaml
deepseek:
  api_base: https://api.deepseek.com/anthropic
  wire: anthropic
  key_file: ~/.secrets/deepseek.key
```

The file is read **per request**, so rotating a key means rewriting the file —
no restart. A configured `key_file` that is missing or empty fails loudly with
a 529 naming the file; it never silently falls back.

!!! warning "No trailing newline is fine, but whitespace is trimmed"
    The file's contents are trimmed. An empty file is an error, not an empty
    key.

### `key_env` (fallback)

| Provider | Variable |
|---|---|
| DeepSeek | `DEEPSEEK_API_KEY` |
| Z.ai | `ZAI_API_KEY` |
| Kimi | `KIMI_API_KEY` |
| Qwen | `DASHSCOPE_API_KEY` |
| OpenRouter | `OPENROUTER_API_KEY` |
| Anthropic | `ANTHROPIC_API_KEY` |

### Precedence

```
model key_file  →  provider key_file  →  provider key_env
```

The first one *configured* wins — and if it is configured but unusable, that is
an error, not a reason to try the next.

## Build notes for source-built distro SDKs

The SDKs that some Linux distributions build from source need two
accommodations, both already applied in the repository:

- `run.sh` sets `DOTNET_NUGET_SIGNATURE_VERIFICATION=false`. The SDK has no
  working CA trust store for NuGet package signatures. Package versions are
  pinned and HTTPS transport integrity is unaffected.
- `<UseAppHost>false</UseAppHost>` in the csproj skips the apphost pack, whose
  distro RID the SDK cannot resolve. The gateway runs via `dotnet`, so no
  native host executable is needed.

See spec §9.6 for the full reasoning.

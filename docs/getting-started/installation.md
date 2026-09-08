# Installation

## Requirements

- **.NET 10 SDK.** `dotnet build` must work.
- **Claude Code**, if you intend to use the gateway for its actual purpose.
- **API keys** for whichever providers you enable.

## Build from source

```sh
git clone https://github.com/xquiet/confluente
cd confluente
dotnet build
```

Run the test suite to confirm the build is sound:

```sh
DOTNET_NUGET_SIGNATURE_VERIFICATION=false dotnet test
```

## Install from RPM

The package installs the gateway to `/usr/lib/confluente`, a launcher at
`/usr/bin/confluente`, configuration under `/etc/confluente/`, and a systemd
**user** unit. It runs as your own user, because it reads key files from your
home directory.

```sh
systemctl --user enable --now confluente
systemctl --user status confluente
```

To build the package yourself, see the `confluente.spec` in the repository
root.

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
  api_base: https://api.deepseek.com
  wire: openai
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

A source-built distro SDK needs two accommodations, both already applied in the
repository:

- `run.sh` sets `DOTNET_NUGET_SIGNATURE_VERIFICATION=false`. The SDK has no
  working CA trust store for NuGet package signatures. Package versions are
  pinned and HTTPS transport integrity is unaffected.
- `<UseAppHost>false</UseAppHost>` in the csproj skips the apphost pack, whose
  distro RID the SDK cannot resolve. The gateway runs via `dotnet`, so no
  native host executable is needed.

See spec §9.6 for the full reasoning.

# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later

# Framework-dependent deployment: the runtime comes from the distro packages,
# so the payload is just our assemblies plus the one NuGet dependency.
%global dotnet_tfm      net10.0
# Managed IL is architecture-independent, so it belongs in %%{_prefix}/lib even
# on a 64-bit build — this is what the .NET packages themselves do, and
# %%{_libdir} would be wrong here.
%global _confluente_lib %{_prefix}/lib/%{name}

# The build has no network, so restore runs against a local feed holding the
# vendored .nupkg (Source1). Bump this with the PackageReference in the csproj.
%global yamldotnet_ver 16.1.3

# Debug packages would need a portable-PDB extractor we do not have here, and
# the payload is managed IL anyway.
%global debug_package %{nil}

Name:           confluente
Version:        0.5.0
Release:        1%{?dist}
Summary:        Local gateway routing coding agents across LLM APIs by cost and capability
# SPDX: AGPL-3.0-or-later. Spelled the legacy way because some rpmlint license
# lists accept only that.
License:        AGPLv3+
Group:          Development/Other
URL:            https://confluente.example.org/
# Built from a source tarball produced locally; see packaging/README.md.
Source0:        %{name}-%{version}.tar.gz
# Vendored so the build resolves offline. Fetch with:
#   curl -LO https://www.nuget.org/api/v2/package/YamlDotNet/16.1.3 \
#     -o yamldotnet.16.1.3.nupkg
Source1:        yamldotnet.%{yamldotnet_ver}.nupkg

BuildRequires:  dotnet-sdk-10.0
BuildRequires:  aspnetcore-targeting-pack-10.0
BuildRequires:  systemd-rpm-macros

Requires:       aspnetcore-runtime-10.0
Requires:       dotnet-host

# Managed IL: the assemblies are architecture-independent, but the runtime
# dependency is not, so the package stays arch-specific.
%description
Confluente is a local gateway between coding agents and a set of LLM APIs. It
is built first for Claude Code, and also works with opencode, aider and other
agents that accept a custom Anthropic base URL. It
emulates the Anthropic Messages API and routes each request on exactly two
drivers: what the request costs at the rate in force right now, and which
capabilities it structurally requires. The agent keeps doing everything
else — the agent loop, the tools, context management.

Supported backends include DeepSeek, Z.ai (GLM), Kimi, Qwen, OpenRouter and
Anthropic, the last of which can bill against a Claude Pro/Max subscription
by forwarding the client's own OAuth token.

Every request is written to a JSON-lines ledger recording the model chosen,
why, and what it cost.

%package dashboard
Summary:        Read-only web dashboard for the Confluente gateway
Requires:       %{name} = %{version}-%{release}
Requires:       aspnetcore-runtime-10.0
Requires:       dotnet-host

%description dashboard
A local web view of what the Confluente gateway did: requests served, what
each cost, which provider and model handled it, how long it took, and every
operational issue it hit — upstream errors, failovers, quarantines and
credit exhaustion.

It reads the gateway's own JSON-lines ledger and incident log from disk, and
polls the gateway's authenticated /stats endpoint for the live state only the
running process knows (which providers and models are currently benched, how
much subscription quota is left, the model registry).

The dashboard is a reader: it holds no provider key, writes nothing to the
ledger, and exposes no endpoint that changes the gateway's behaviour. It runs
as a separate process on its own loopback port with its own token, so the
port that holds the provider keys serves nothing but the API.

The web assets (Bootstrap) are bundled, not fetched from a CDN; the page runs
under a Content-Security-Policy with no inline script. A CycloneDX SBOM for
the bundled components ships in the documentation directory.

%prep
%autosetup -p1

# Offline restore: a local feed holding only the vendored package, with
# nuget.org removed so a missing dependency fails loudly instead of silently
# reaching for the network.
mkdir -p localfeed
cp -p %{SOURCE1} localfeed/
cat > NuGet.config <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="localfeed" />
  </packageSources>
</configuration>
EOF

%build
# The source-built SDK has no CA trust store for NuGet package signatures.
# Versions are pinned and the feed is local, so nothing is fetched.
export DOTNET_NUGET_SIGNATURE_VERIFICATION=false
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

dotnet restore src/Confluente/Confluente.csproj --source localfeed
dotnet restore src/Confluente.Dashboard/Confluente.Dashboard.csproj --source localfeed

dotnet publish src/Confluente/Confluente.csproj \
    --no-restore \
    --configuration Release \
    --framework %{dotnet_tfm} \
    --output publish \
    -p:UseAppHost=false \
    -p:Version=%{version} \
    -p:DebugType=none

# The dashboard is versioned independently of the gateway (it is its own
# subpackage and may be upgraded on its own), so %%{version} is NOT forced
# onto it — its <Version> in the csproj stands.
dotnet publish src/Confluente.Dashboard/Confluente.Dashboard.csproj \
    --no-restore \
    --configuration Release \
    --framework %{dotnet_tfm} \
    --output publish-dashboard \
    -p:UseAppHost=false \
    -p:DebugType=none

%install
install -d %{buildroot}%{_confluente_lib}
# Framework-dependent output: assemblies, the deps/runtimeconfig pair, and
# the XML documentation file.
# Named rather than globbed: the Web SDK also emits
# Confluente.staticwebassets.endpoints.json (a manifest for a static-asset
# pipeline this app does not use) and web.config (IIS), neither of which
# belongs in the package.
install -p -m 0644 publish/Confluente.dll       %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish/YamlDotNet.dll       %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish/Confluente.runtimeconfig.json %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish/Confluente.deps.json %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish/Confluente.xml       %{buildroot}%{_confluente_lib}/

install -D -p -m 0755 packaging/confluente.sh   %{buildroot}%{_bindir}/confluente

# Interactive launcher for Claude Code against the gateway: checks for the
# claude CLI, brings the gateway up if it is not answering (the user unit,
# or a temporary instance it stops again on exit), exports the routing
# environment and runs claude. Its environment dies with the child process,
# so the calling shell stays clean.
install -D -p -m 0755 packaging/confluente-claude.sh \
    %{buildroot}%{_bindir}/confluente-claude

# Packaged defaults, copied into the user's config directory on first run.
# No key material here: the YAML names a key_file path or an environment
# variable, never a value.
install -d %{buildroot}%{_sysconfdir}/%{name}
install -p -m 0644 config/gateway.yaml          %{buildroot}%{_sysconfdir}/%{name}/
install -p -m 0644 config/providers.yaml        %{buildroot}%{_sysconfdir}/%{name}/
install -p -m 0644 config/models.yaml           %{buildroot}%{_sysconfdir}/%{name}/

# User unit, not a system one: the gateway reads the user's key files.
install -D -p -m 0644 packaging/confluente.service \
    %{buildroot}%{_userunitdir}/%{name}.service

# ---- dashboard subpackage ----

# Its own assembly plus the static web assets it serves. The dashboard loads
# wwwroot from next to its assembly, so the tree is installed whole.
install -d %{buildroot}%{_confluente_lib}
install -p -m 0644 publish-dashboard/Confluente.Dashboard.dll \
    %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish-dashboard/Confluente.Dashboard.runtimeconfig.json \
    %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish-dashboard/Confluente.Dashboard.deps.json \
    %{buildroot}%{_confluente_lib}/
install -p -m 0644 publish-dashboard/Confluente.Dashboard.xml \
    %{buildroot}%{_confluente_lib}/
# Deliberately not installed from publish-dashboard/: web.config (IIS) and
# Confluente.Dashboard.staticwebassets.endpoints.json, which describes the
# pre-compressed variants dropped below.

# Static assets, preserving the directory layout the page references.
# Three kinds of file are deliberately left out:
#   *.gz, *.br  pre-compressed siblings the SDK emits. The dashboard serves
#               wwwroot through a plain PhysicalFileProvider, which does not
#               negotiate them, so they would be dead weight.
#   VENDOR.json the provenance manifest tools/sbom.sh reads at build time.
#               Its content is already in the shipped SBOM; serving it from
#               the web root would publish it to no purpose.
find publish-dashboard/wwwroot -type f \
    ! -name '*.gz' ! -name '*.br' ! -name 'VENDOR.json' | while read -r f; do
    rel=${f#publish-dashboard/}
    install -D -p -m 0644 "$f" "%{buildroot}%{_confluente_lib}/$rel"
done

install -D -p -m 0755 packaging/confluente-dashboard.sh \
    %{buildroot}%{_bindir}/confluente-dashboard

install -p -m 0644 config/dashboard.yaml          %{buildroot}%{_sysconfdir}/%{name}/

install -D -p -m 0644 packaging/confluente-dashboard.service \
    %{buildroot}%{_userunitdir}/%{name}-dashboard.service

# SBOM for the bundled web assets and managed dependencies. Shipped in the
# package because the assets are vendored: no distro update can patch them,
# so what is bundled and at which version has to travel with the binary.
install -D -p -m 0644 sbom/confluente-dashboard.cdx.json \
    %{buildroot}%{_datadir}/doc/%{name}/sbom/confluente-dashboard.cdx.json
install -D -p -m 0644 sbom/confluente.cdx.json \
    %{buildroot}%{_datadir}/doc/%{name}/sbom/confluente.cdx.json

# Manual page, generated here rather than carried in the source tree.
install -d %{buildroot}%{_mandir}/man1
cat > %{buildroot}%{_mandir}/man1/confluente.1 <<'EOF'
.TH CONFLUENTE 1 "2026" "confluente %{version}" "User Commands"
.SH NAME
confluente \- local gateway routing Claude Code across LLM APIs
.SH SYNOPSIS
.B confluente
.RI [ config-dir ]
.br
.B confluente prices update
.RI [ config-dir ]
.br
.B confluente force
.IR model | auto
.RI [ config-dir ]
.br
.B confluente \-\-version
.SH DESCRIPTION
.B confluente
emulates the Anthropic Messages API on a loopback port and routes each request
on exactly two drivers: what it costs at the rate in force right now, and which
capabilities it structurally requires. Claude Code keeps doing everything else.
.PP
With no argument the gateway uses a per-user configuration directory, seeded on
first run from
.IR %{_sysconfdir}/%{name} .
An explicit
.I config-dir
overrides it.
.SH COMMANDS
.TP
.B prices update
Refresh the price store from the provider pricing pages, with OpenRouter as a
fallback. Providers that cannot be fetched or parsed keep their previous prices.
.TP
.BI force " model"
Pin every request to one model, bypassing both routing drivers. Takes effect
immediately;
.B force auto
clears the pin.
.TP
.B \-\-version
Print the version and exit.
.SH ENVIRONMENT
.TP
.B CONFLUENTE_CONFIG
Configuration directory, overriding the default under
.BR $XDG_CONFIG_HOME .
.SH FILES
.TP
.I %{_sysconfdir}/%{name}/
Packaged default configuration, copied on first run and never overwritten.
.TP
.I ~/.config/confluente/
The user's configuration, price store, ledger and model pin.
.SH SECURITY
The gateway holds every configured provider API key and binds to loopback. A
non-loopback bind exposes those keys behind nothing but a shared static token.
Keys are never written to configuration files or logs.
.SH SEE ALSO
Full documentation in
.IR %{_defaultdocdir}/%{name}/ .
EOF
chmod 0644 %{buildroot}%{_mandir}/man1/confluente.1

cat > %{buildroot}%{_mandir}/man1/confluente-claude.1 <<'EOF'
.TH CONFLUENTE-CLAUDE 1 "2026" "confluente %{version}" "User Commands"
.SH NAME
confluente\-claude \- run Claude Code against the local Confluente gateway
.SH SYNOPSIS
.B confluente-claude
.RI [ model ]
.RI [ claude-argument... ]
.br
.B confluente-claude \-s
.RI [ claude-argument... ]
.SH DESCRIPTION
.B confluente-claude
launches
.BR claude (1)
already pointed at the local Confluente gateway. The bind address and token
are read from the gateway's own configuration, so no secret is duplicated.
The script runs as a child process: the
.B ANTHROPIC_*
and
.B CLAUDE_CODE_*
variables it sets die with it and the calling shell stays clean. It sets
only what routing through the gateway needs and never writes Claude Code's
own settings.
.PP
If the gateway is not answering, the script asks to bring one up: the
.B confluente.service
user unit when systemd offers it, otherwise a temporary gateway that is
stopped again when the session ends.
.SH ARGUMENTS
.TP
.I model
Model id to request, e.g.
.B qwen3.8-max
or
.B kimi-k3
(default: \fBauto\fR, the gateway's two-driver routing). Inside a session,
open the \fB/model\fR picker and press \fBs\fR to switch for that session
only. Typing \fB/model <id>\fR also saves the id as Claude Code's default
for every later session; the script reports it on exit and reverts nothing.
.TP
.B \-s\fR, \fB\-\-subscription
Subscription session: claude authenticates with its own OAuth token (run
.B claude setup-token
once) and the gateway forwards it to the Anthropic provider, billing against
a Claude Pro/Max subscription. No static token is sent.
.PP
Everything else is passed to
.B claude
untouched.
.SH FILES
.TP
.I $XDG_CONFIG_HOME/confluente/gateway.yaml
Gateway bind and token (override with
.BR $CONFLUENTE_CONFIG );
falls back to
.IR /etc/confluente/gateway.yaml .
.SH SEE ALSO
.BR confluente (1)
EOF
chmod 0644 %{buildroot}%{_mandir}/man1/confluente-claude.1

cat > %{buildroot}%{_mandir}/man1/confluente-dashboard.1 <<'EOF'
.TH CONFLUENTE-DASHBOARD 1 "2026" "confluente %{version}" "User Commands"
.SH NAME
confluente\-dashboard \- read-only web view of the Confluente gateway
.SH SYNOPSIS
.B confluente-dashboard
.RI [ config-dir ]
.br
.B confluente-dashboard \-\-version
.SH DESCRIPTION
.B confluente-dashboard
serves a local web page showing what the gateway did: requests served, cost,
which provider and model handled each one, latency percentiles, and every
operational issue recorded \- upstream errors, failovers, quarantines and
credit exhaustion.
.PP
History comes from the gateway's JSON-lines ledger and incident log on disk,
so it survives a gateway restart and is readable even while the gateway is
down. Live state \- which providers and models are benched right now,
subscription quota, the model registry \- is polled from the gateway's
authenticated
.I /stats
endpoint.
.PP
The dashboard is a reader. It holds no provider key, writes nothing to the
ledger, and exposes no endpoint that changes the gateway's behaviour.
.SH CONFIGURATION
Settings live in
.I dashboard.yaml
in the same configuration directory the gateway uses. The dashboard requires
its own token, separate from the gateway's, and refuses to start without one:
.PP
.RS
openssl rand -hex 24 > ~/.secrets/confluente-dashboard.key
.br
chmod 600 ~/.secrets/confluente-dashboard.key
.RE
.PP
then set
.I token_file
to that path.
.SH SECURITY
The dashboard serves the instance's entire spend history, so its token is the
whole authentication boundary and the default bind is loopback. The token
travels in an HttpOnly, SameSite=Strict cookie over plain HTTP; a
non-loopback bind needs TLS in front of it.
.SH SEE ALSO
.BR confluente (1)
EOF
chmod 0644 %{buildroot}%{_mandir}/man1/confluente-dashboard.1

%files
%license LICENSE
%doc README.md NOTICE LICENSING.md CONTRIBUTING.md spec.md spec-organized-mode.md templates
%{_bindir}/confluente
%{_bindir}/confluente-claude
%dir %{_confluente_lib}
# Named rather than globbed: %%{_confluente_lib}/*.dll would swallow the
# dashboard subpackage's assembly and its json siblings.
%{_confluente_lib}/Confluente.dll
%{_confluente_lib}/Confluente.runtimeconfig.json
%{_confluente_lib}/Confluente.deps.json
%{_confluente_lib}/Confluente.xml
%{_confluente_lib}/YamlDotNet.dll
%dir %{_sysconfdir}/%{name}
%config(noreplace) %{_sysconfdir}/%{name}/gateway.yaml
%config(noreplace) %{_sysconfdir}/%{name}/providers.yaml
%config(noreplace) %{_sysconfdir}/%{name}/models.yaml
%{_userunitdir}/%{name}.service
%{_mandir}/man1/confluente.1*
%{_mandir}/man1/confluente-claude.1*

%files dashboard
%license LICENSE
%dir %{_datadir}/doc/%{name}/sbom
%{_datadir}/doc/%{name}/sbom/confluente.cdx.json
%{_datadir}/doc/%{name}/sbom/confluente-dashboard.cdx.json
%{_bindir}/confluente-dashboard
%{_confluente_lib}/Confluente.Dashboard.dll
%{_confluente_lib}/Confluente.Dashboard.runtimeconfig.json
%{_confluente_lib}/Confluente.Dashboard.deps.json
%{_confluente_lib}/Confluente.Dashboard.xml
%dir %{_confluente_lib}/wwwroot
%{_confluente_lib}/wwwroot/*
%config(noreplace) %{_sysconfdir}/%{name}/dashboard.yaml
%{_userunitdir}/%{name}-dashboard.service
%{_mandir}/man1/confluente-dashboard.1*

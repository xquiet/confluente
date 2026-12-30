<!--
SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
SPDX-License-Identifier: AGPL-3.0-or-later
-->

# Packaging

RPM packaging. The spec (`confluente.spec`) is maintained **outside the
repository** — it is gitignored and never pushed; the packager keeps it at
the repository root locally. The helper files it installs live here.

| File | Installed as | Package |
|---|---|---|
| `confluente.sh` | `/usr/bin/confluente` | `confluente` |
| `confluente-claude.sh` | `/usr/bin/confluente-claude` | `confluente` |
| `confluente-copilot.sh` | `/usr/bin/confluente-copilot` | `confluente` |
| `confluente-key.sh` | `/usr/bin/confluente-key` | `confluente` |
| `confluente.service` | `/usr/lib/systemd/user/confluente.service` | `confluente` |
| `confluente-dashboard.sh` | `/usr/bin/confluente-dashboard` | `confluente-dashboard` |
| `confluente-dashboard.service` | `/usr/lib/systemd/user/confluente-dashboard.service` | `confluente-dashboard` |

The spec builds two packages. `confluente-dashboard` is a subpackage that
`Requires: confluente = %{version}-%{release}` — it reads the gateway's ledger
format and calls its `/stats`, so the two are versioned together even though
the dashboard assembly carries its own `<Version>`.

## Building

The build has no network access, so the one NuGet dependency is vendored as a
second source and restored from a local feed.

The tarball is produced from a git checkout — there is no public release URL
to download it from. `git archive` packs only committed files, so local
settings, keys and build output in the working directory stay out of the
package. Commit your changes first, or they will be missing from it.

```sh
# 1. Source tarball
V=0.4.0
git archive --prefix=confluente-$V/ \
    -o ~/rpmbuild/SOURCES/confluente-$V.tar.gz HEAD

# 2. Vendored dependency — from the local NuGet cache, or downloaded
cp ~/.nuget/packages/yamldotnet/18.1.2/yamldotnet.18.1.2.nupkg ~/rpmbuild/SOURCES/
# or:
# curl -L https://www.nuget.org/api/v2/package/YamlDotNet/18.1.2 \
#      -o ~/rpmbuild/SOURCES/yamldotnet.18.1.2.nupkg

# 3. SRPM, then the binary packages
cp confluente.spec ~/rpmbuild/SPECS/
rpmbuild -ba ~/rpmbuild/SPECS/confluente.spec
rpmlint ~/rpmbuild/RPMS/x86_64/confluente-$V-*.x86_64.rpm
rpmlint ~/rpmbuild/RPMS/x86_64/confluente-dashboard-$V-*.x86_64.rpm
```

The spec installs `sbom/*.cdx.json` into the documentation directory, and
`git archive` only packs committed files — so regenerate and **commit** the
SBOM before building:

```sh
tools/sbom.sh && tools/sbom.sh --check
```

Bumping the YamlDotNet version means updating three places in step: the
`PackageReference` in `src/Confluente/Confluente.csproj`, the
`%global yamldotnet_ver` in the spec, and the vendored `.nupkg`.

## Layout decisions

**`/usr/lib/confluente`, not `/usr/lib64`.** The payload is managed IL and
architecture-independent. This is what the .NET packages themselves do.
rpmlint's `hardcoded-library-path` warning is expected here.

**A user unit, not a system one.** The gateway reads provider API key files
from the user's home directory and writes its request ledger. Running it as a
system service would mean either a system-wide key store or a service that
cannot read its own credentials.

```sh
systemctl --user enable --now confluente
sudo loginctl enable-linger "$USER"   # to survive logout
```

**`/etc/confluente` is a skeleton, not the live config.** The launcher copies
it into `~/.config/confluente` on first run and never overwrites afterwards, so
a package upgrade cannot clobber a tuned configuration. The gateway needs to
write into its config directory (the ledger, the `.force` pin), which `/etc`
should not permit.

The packaged YAML contains no key material — it names a `key_file` path or an
environment variable, never a value — so it is safe as a world-readable
`%config(noreplace)`.

## Expected rpmlint warnings

| Warning | Why |
|---|---|
| `only-non-binary-in-usr-lib`, `no-binary` | Managed IL; there is no ELF payload |
| `hardcoded-library-path` | Deliberate, per the layout note above |
| `no-signature`, `no-packager-tag`, `no-changelogname-tag` | Added by the build system at submission |

Zero errors is the gate.

## Submission

The spec carries no `%changelog` section; add one if your distribution requires
it. The `BuildRequires` and `Requires` names for .NET differ between
distributions, so check them before building.

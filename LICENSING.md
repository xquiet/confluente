# Licensing

Confluente is released under the **GNU Affero General Public License, version 3
or (at your option) any later version** — `AGPL-3.0-or-later`. The full text is
in [`LICENSE`](LICENSE).

Every source file carries an SPDX header, so the effective license of any file
is machine-readable:

```csharp
// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later
```

Binary assets carry the same information in a `.license` sidecar next to the
file, per the REUSE convention.

## The logo is not under the AGPL

The Confluente logo in [`docs/assets/`](docs/assets/) and the name
*Confluente* are brand marks, licensed separately under
[`LICENSES/LicenseRef-Confluente-Logo.txt`](LICENSES/LicenseRef-Confluente-Logo.txt).
You may redistribute the logo with unmodified copies and use it to refer to the
project; you may not use it as the identity of a fork or a derived service. A
fork under another name should drop the logo files and use its own. This
restricts nothing about the software itself.

## What the AGPL means here

Confluente is network-server software: it listens on a socket and answers API
requests. Section 13 of the AGPL is the clause that matters for that shape —
if you modify Confluente and let others interact with it over a network, you
must offer those users the corresponding source of your modified version.

Practical consequences:

- **Running it locally, unmodified** — no obligation beyond keeping the notices.
- **Running a modified copy for yourself** — no obligation; there are no remote
  users.
- **Offering a modified copy as a service** to anyone else, including inside
  another organization that is not yours — you must publish your modifications
  under the AGPL.
- **Linking Confluente into a larger work** — the combined work is AGPL.

The `-or-later` suffix is deliberate: it lets downstream users adopt a future
AGPL version if the FSF publishes one, without needing permission.

## Third-party components

| Component | License | Notes |
|---|---|---|
| [YamlDotNet](https://github.com/aaubry/YamlDotNet) 16.1.3 | MIT | NuGet dependency; permissive, AGPL-compatible |
| .NET runtime / ASP.NET Core | MIT | Platform, not redistributed by this project |

Neither imposes obligations that conflict with the AGPL. See [`NOTICE`](NOTICE)
for the attribution record.

## Dual licensing (planned)

The AGPL is intentionally strong copyleft. Some downstream users cannot accept
it — typically because they want to embed Confluente in a proprietary product
or run a modified copy as part of a closed service. For those cases the project
intends to offer a **separate commercial license** alongside the AGPL: the same
code, offered under either the AGPL (free, copyleft) or a paid commercial
agreement (proprietary use permitted, no source-disclosure obligation).

This is the standard "open core by license, not by feature" model — the same
one used by MongoDB (pre-SSPL), Qt, MySQL, and iText. It is only possible while
the copyright in the codebase is held by, or assigned to, a single party.

### Why this file exists now

Dual licensing cannot be retrofitted onto a codebase with scattered copyright
ownership. Once a third party contributes code under the AGPL and retains their
copyright, the project can no longer relicense that code without their
individual permission. To keep the option open:

1. **Single copyright holder.** All code to date is © Matteo Pasotti. This is
   recorded in [`NOTICE`](NOTICE) and in every file header.
2. **Contributor terms are declared up front.** Contributions are accepted only
   under the terms in [`CONTRIBUTING.md`](CONTRIBUTING.md), which includes a
   Developer Certificate of Origin sign-off *and* a grant permitting the
   maintainer to relicense the contribution. A contributor who is not willing
   to grant that should say so in the pull request; such a contribution can be
   accepted only as AGPL-only code, which forecloses dual licensing for the
   files it touches.
3. **Third-party dependencies stay permissive.** A GPL/AGPL-licensed dependency
   would make the combined work uncommercializable regardless of who owns the
   first-party copyright. New dependencies must be MIT, BSD, Apache-2.0, or
   similarly permissive.

### Status

No commercial license is offered today. Nothing in this document restricts your
rights under the AGPL; the AGPL grant in `LICENSE` is the only license currently
in force. If a commercial option is introduced, it will be published as
`COMMERCIAL-LICENSE.md` and announced in the release notes — and it will be
*additional*, never a replacement. Every version released under the AGPL stays
under the AGPL, permanently and irrevocably.

## Questions

Licensing questions, including commercial-use inquiries:
me@matteopasotti.it

*This document explains the project's licensing intent. It is not legal advice;
consult a lawyer for your own situation.*

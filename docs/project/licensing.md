# Licensing

Confluente is released under the **GNU Affero General Public License, version 3
or (at your option) any later version** — `AGPL-3.0-or-later`.

Every source file carries an SPDX header, so the effective license of any file
is machine-readable:

```csharp
// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later
```

## What the AGPL means here

Confluente is network-server software: it listens on a socket and answers API
requests. Section 13 is the clause that matters for that shape — if you modify
Confluente and let others interact with it over a network, you must offer those
users the corresponding source of your modified version.

| What you do | Obligation |
|---|---|
| Run it locally, unmodified | None beyond keeping the notices |
| Run a modified copy for yourself | None — there are no remote users |
| Offer a modified copy as a service to anyone else | Publish your modifications under the AGPL |
| Link it into a larger work | The combined work is AGPL |

"Anyone else" includes another organization that is not yours. It does not
include you.

The `-or-later` suffix is deliberate: it lets downstream users adopt a future
AGPL version if the FSF publishes one, without needing anyone's permission.

## Third-party components

| Component | License | Notes |
|---|---|---|
| YamlDotNet 16.1.3 | MIT | NuGet dependency; permissive, AGPL-compatible |
| .NET / ASP.NET Core | MIT | Platform, not redistributed by this project |

Neither imposes obligations that conflict with the AGPL.

## Dual licensing (planned)

The AGPL is intentionally strong copyleft. Some downstream users cannot accept
it — typically because they want to embed Confluente in a proprietary product,
or run a modified copy as part of a closed service. For those cases the project
intends to offer a **separate commercial license** alongside the AGPL: the same
code, available under either the AGPL (free, copyleft) or a paid commercial
agreement (proprietary use permitted, no source-disclosure obligation).

This is the standard "open core by license, not by feature" model — the one
used by Qt, MySQL, iText, and MongoDB before its SSPL move. It works only while
the copyright in the codebase is held by, or assigned to, a single party.

### Why this matters now

Dual licensing cannot be retrofitted onto a codebase with scattered copyright
ownership. Once a third party contributes code under the AGPL and keeps their
copyright, the project can no longer relicense that code without their
individual permission — and "individual permission" from a contributor who has
since changed jobs, changed email, or lost interest is, in practice,
unobtainable.

Three things keep the option alive:

1. **Single copyright holder.** All code to date is © Matteo Pasotti, recorded
   in `NOTICE` and in every file header.
2. **Contributor terms declared up front.** Contributions are accepted under
   the terms in [Contributing](contributing.md#licensing-of-contributions): a
   DCO sign-off *plus* a grant permitting the maintainer to relicense. A
   contributor unwilling to grant that says so in the pull request; such a
   contribution can be accepted as AGPL-only code, which forecloses commercial
   licensing of the files it touches.
3. **Permissive dependencies only.** A GPL or AGPL dependency would make the
   combined work uncommercializable no matter who owns the first-party
   copyright. New dependencies must be MIT, BSD, Apache-2.0, or similar.

### Status

**No commercial license is offered today.** Nothing on this page restricts your
rights under the AGPL; the AGPL grant is the only license currently in force.

If a commercial option is introduced it will be published as
`COMMERCIAL-LICENSE.md` and announced in the release notes — and it will be
*additional*, never a replacement. Every version released under the AGPL stays
under the AGPL, permanently and irrevocably. A future relicensing cannot reach
back and revoke the freedoms in a release you already have.

## Questions

Licensing questions, including commercial-use inquiries:
me@matteopasotti.it

!!! note
    This page explains the project's licensing intent. It is not legal advice;
    consult a lawyer about your own situation.

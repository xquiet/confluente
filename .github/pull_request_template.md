<!--
SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
SPDX-License-Identifier: AGPL-3.0-or-later
-->

## What

<!-- One logical change per pull request. What does this one do, and why? -->

## Checklist

- [ ] `dotnet test tests/Confluente.Tests` passes (and
      `tests/Confluente.Dashboard.Tests` if the dashboard changed)
- [ ] Wire-format change → test added; routing change → `RouterTests` case
      pinning the decision
- [ ] No key material anywhere: code, tests, fixtures, commit messages
- [ ] Routing still uses exactly two drivers (capabilities, then cost) and
      capability derivation reads request structure only
- [ ] New files carry the SPDX header
      (`AGPL-3.0-or-later`, see CONTRIBUTING.md)
- [ ] Commits: `type: short imperative summary` and signed off
      (`git commit -s`, DCO — see "Licensing of contributions")
- [ ] User-visible behaviour change → `docs/` (and `README.md`) updated
- [ ] Dependency or vendored asset changed → `tools/sbom.sh` re-run in the
      same commit (CI enforces freshness)
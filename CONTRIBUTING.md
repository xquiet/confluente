# Contributing to Confluente

## Scope

Confluente routes on exactly two drivers — **API cost** and **model
capabilities**. That constraint is the design, not a limitation to be worked
around. Changes that add a third routing driver (latency, load-balancing,
"smartness" heuristics, prompt-content inspection) will be declined unless the
spec is changed first. Open an issue before writing that code.

Capability derivation reads request **structure** only — tool count, schema
shape, presence of `thinking`, presence of image blocks. It never inspects
prompt content. This is a hard invariant.

## Development

Requirements: .NET 10 SDK.

```sh
dotnet build                              # build
dotnet test                               # full test suite
dotnet run --project src/Confluente config   # run against ./config
```

Point Claude Code at a running gateway with `tools/ccgw.sh` or by exporting
`ANTHROPIC_BASE_URL`; see the README.

### Tests

Every wire-format change needs a test. The SSE fixtures under
`tests/Confluente.Tests/Fixtures/` are recorded upstream traffic — regenerate
them rather than hand-editing when a provider changes shape. Routing changes
need a `RouterTests` case pinning the decision, because a routing regression is
silent: it costs money without failing anything.

### Style

Match the surrounding code. Comments explain *why* a line exists — especially
where the reason is an upstream quirk found live (`WhenWritingNull` on the
optionals, the `stream` nullability, the `query_source` strip). Those comments
are load-bearing; do not compress them away.

Public types and members carry XML `///` documentation. The build treats missing
docs on public API as a warning, so `dotnet build` tells you what you forgot.

## Security

Never log key material. Provider keys and passthrough bearer tokens appear in
the ledger only as SHA-256 fingerprints; error messages name the *source* of a
key (`key_file '~/.secrets/foo.key' empty`) and never its value. A patch that
prints a token, even at debug level, will be rejected.

The gateway binds to `127.0.0.1` by default. Changes that make a non-loopback
bind easier must come with an explanation of the auth model that backs it.

## Submitting changes

1. One logical change per pull request.
2. Commit messages follow the existing style: `type: short imperative summary`,
   where type is `feat`, `fix`, `build`, `config`, `docs`, `test`, or `refactor`.
3. `dotnet test` passes.
4. New files carry the SPDX header:

   ```csharp
   // SPDX-FileCopyrightText: <year> <your name> <your email>
   // SPDX-License-Identifier: AGPL-3.0-or-later
   ```

## Licensing of contributions

Confluente is `AGPL-3.0-or-later`, and the project intends to keep the option of
offering a commercial license alongside it — see [`LICENSING.md`](LICENSING.md).
That option only survives while the maintainer can relicense the whole codebase,
which requires every contribution to come with that permission.

By submitting a pull request you:

1. **Certify origin.** Add a `Signed-off-by:` line to each commit
   (`git commit -s`), certifying the
   [Developer Certificate of Origin 1.1](https://developercertificate.org/) —
   that you wrote the contribution or have the right to submit it.

2. **Grant relicensing rights.** You grant Matteo Pasotti a perpetual,
   worldwide, irrevocable, royalty-free license to use, modify, and
   sublicense your contribution under the AGPL **and under other license terms,
   including proprietary commercial terms**. You keep your copyright; this is a
   grant, not an assignment.

If you are not willing to grant (2), say so explicitly in the pull request. Such
a contribution can still be accepted as AGPL-only code, but it permanently
forecloses commercial licensing of the files it touches, so it will be weighed
against that cost.

If you are contributing on behalf of an employer, confirm you have their
authorization before signing off.

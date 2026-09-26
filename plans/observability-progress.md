# Progress log — observability (plans/observability.md)

One entry per step, newest last. Each entry: what changed, files touched,
verification run, result. This is the working log; `observability.md` §9
keeps the one-line summary in sync with it.

---

## 2026-09-26 — Plan drafted

- Read the existing surfaces first: `Ledger.cs`/`FailureTracker.cs`/
  `QuotaTracker.cs`, `docs/reference/ledger.md` and `spec.md` §6 M2.
- Two open decisions put to the user: metrics surface (JSON `/stats` vs
  Prometheus) and issue-log shape (separate file vs ledger field vs
  in-memory only). Answers: **JSON `/stats` only**, **separate
  `incidents.jsonl`**.
- Wrote `plans/observability.md` v0.1: goal, incident taxonomy (§3.1),
  `incidents.jsonl` schema (§3.2), `/stats` response shape (§3.3), request
  correlation id (§3.4), metrics plumbing (§3.5), config keys (§3.6), code
  change map, tests, milestones O1–O3, risks, out-of-scope.
- No code changed yet. Next step: O1 (incident log + wiring).

## 2026-09-26 — O1 shipped: incident log + wiring

Files touched:
- `src/Confluente/Ledger.cs` — extracted `JsonlLog` (rotation/prune/file-mode
  rules, base-name parameterised) so the incident log reuses them instead of
  copying; `Ledger` now delegates. Added nullable `RequestId` to
  `LedgerEntry` (no schema bump, per the field's own doc comment).
- `src/Confluente/Incidents.cs` — **new**: `IncidentEntry` (schema 1) +
  `IncidentLog` (enabled flag, `WriteFailures` counter; appends swallow
  `IOException`/`UnauthorizedAccessException` so a full disk never fails a
  request).
- `src/Confluente/FailureTracker.cs` — `RecordFailure` now returns whether
  the strike benched the provider, so `provider_quarantined` rows are raised
  exactly when the quarantine trips.
- `src/Confluente/Config.cs` — `GatewaySettings.Incidents` (default true).
- `config/gateway.yaml` — `incidents: true` documented.
- `src/Confluente/Program.cs` — all 12 kinds wired (host_rejected,
  concurrency_rejected, auth_rejected ×3 endpoints, bad_request,
  no_candidate, no_key, credit_exhausted, model_quarantined,
  provider_quarantined ×5 sites, upstream_error ×5 sites, transport_error ×4
  sites, failover ×5 sites); `Note` helper scrubs (`SecretScrub`) and
  truncates every detail at one choke point; 8-hex `request_id` per request
  threads through console line, ledger row and incident rows.

Plan deviations recorded:
- §3.4 (request correlation id) pulled forward from O3 into O1 — incident
  rows carry `request_id` from day one instead of writing nulls.
- Taxonomy grew a 12th kind, `no_key`: the empty-key 529 is a credential
  gap, not a routing failure; conflating it with `no_candidate` would blur
  two different operator questions. Spec table updated.

Verification:
- `dotnet test`: 268 passed (11 new: 9 IncidentLogTests, RequestId
  serialization, RecordFailure return).
- Live probe against a scratch config (extra `broken` provider bound to a
  closed port, gateway on :8790): host_rejected and auth_rejected rows
  written; forced `broken-test` request → `transport_error` + `failover`
  rows (same `request_id`, attempt 0), re-routed to `ollama-coder`
  (`forced-failover`, `failovers:["broken-test"]`) and served 200; ledger
  row and console line carry the same id. Scratch config deleted after.

Next step: O2 (Metrics + `GET /stats`).

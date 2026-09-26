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

# Plan — Gateway performance metrics and issue accounting

**Status:** O1 (incident log, request id) and O2 (`Metrics`, `GET /stats`) shipped.
No `/metrics` endpoint, per decision §2.1. O3's docs are done; a web dashboard —
listed as out of scope in §8 below — was subsequently built as a separate,
separately packaged project (`src/Confluente.Dashboard`), which does not change
the gateway's surface beyond `/stats`. Plan v0.1, 2026-09-26.
**Branch:** `master` (small, additive; no feature branch warranted)
**Base:** 759d63d (`fix: silence framework info logs and show sub-cent request costs`)
**Scope:** make the gateway's own behaviour measurable — throughput, latency,
cost and failure counts — and record every operational issue durably, so a
running instance can be judged without correlating a console log against
provider dashboards by hand.

Closes the `/stats` half of spec.md §6 M2 ("Key vault + failover + ledger …
`/stats`") and its acceptance line "Ledger shows per-session cost estimates;
`/stats` aggregates (M2)".

---

## 1. Goal

Today the gateway records one ledger row per **served** request and prints one
console line per request (commit ef40c3d). Two things are missing:

1. **Aggregate performance.** Latency, throughput, token and cost totals exist
   only as raw rows — every question ("is the p95 bad today?", "which provider
   is slowest?") needs a hand-written `jq` pipeline over `requests.jsonl`.
2. **Issue accounting.** A request that *failed* leaves no row at all. A
   failover leaves only a `failovers` array on the row of whichever model
   eventually succeeded; a quarantine, a 402 credit exhaustion, an auth
   rejection or a 529 "no candidate" leaves nothing but a console line that
   scrolls away. There is no answer to "how many issues did this instance hit
   since Monday, and with whom?"

"Measurable" means concretely:

1. `GET /stats` answers, in one authenticated request, with a JSON snapshot of
   the instance: uptime, request counts by outcome, latency percentiles, cost
   and token totals, a per-provider and per-model breakdown, the live
   quarantine state, and issue counts by type.
2. Every issue is appended to `incidents.jsonl` next to `requests.jsonl`, one
   JSON object per line, rotated and pruned by the same rules.
3. Counting is cheap and never on the critical path of a request in a way that
   can fail it: a metrics or incident write that throws must not turn a
   successful upstream call into a client-visible error.

## 2. Decisions taken (2026-09-26)

Both settled with the user before implementation:

1. **Surface: JSON `/stats` only.** No Prometheus `/metrics` endpoint. The
   ledger is already consumed with `jq`; a JSON snapshot fits that habit and
   adds no exposition format to keep in sync. Revisit only if a scraper is
   actually deployed.
2. **Issues: a separate `incidents.jsonl`.** Not an `outcome` field on
   `requests.jsonl`. Rationale: bumping the request schema would touch
   `QuotaTracker`'s startup replay (which reads every row and counts
   `billing: subscription`) and would invalidate the `jq` recipes already
   documented in `docs/reference/ledger.md`. A second file is additive,
   independently prunable, and cannot corrupt the quota replay.

## 3. Design

### 3.1 What counts as an "issue"

One incident row per distinct operational event, typed:

| `kind` | Raised when | Where in `Program.cs` today |
|---|---|---|
| `upstream_error` | An `UpstreamException` ends or re-routes an attempt | the four `catch (UpstreamException …)` clauses |
| `transport_error` | `HttpRequestException` / `IOException` — upstream never answered | the `HttpRequestException` / `IOException` clauses |
| `failover` | An attempt was abandoned and the request re-routed | every clause that does `failovers.Add(modelId)` |
| `credit_exhausted` | 402, or a money-worded 429 (`QuotaExhaustion`) | the credit-exhaustion clause |
| `provider_quarantined` | `FailureTracker` benched a provider | inside `FailureTracker` (callback) |
| `model_quarantined` | `QuotaTracker` benched one model on a 429 | the anthropic-429 clause |
| `no_candidate` | Router returned null — 529 with a diagnostic | the `routed == null` branch |
| `no_key` | A route was chosen but the key vault could not serve it | the empty-key 529 branch (added during O1 — the two 529s are different operator questions: *routing* found nothing vs *credentials* are missing) |
| `auth_rejected` | A request failed `RequireAuth` | the three auth branches |
| `bad_request` | Malformed body (JSON) — client-shape problem, terminal | the `JsonException` branch |
| `concurrency_rejected` | The `max_concurrent_requests` gate answered 429 | the concurrency middleware |
| `host_rejected` | `HostGuard` answered 421 | the host-guard middleware |

Deliberately **not** an incident: a client disconnect
(`OperationCanceledException` with the token cancelled) — that is normal Claude
Code behaviour (Esc during a stream), not a gateway or provider problem.

### 3.2 `incidents.jsonl`

One object per line, snake_case, nulls written explicitly — same conventions as
`LedgerEntry`, so the two files read alike:

```json
{"schema":1,"ts":"2026-09-26T08:15:56.1204410Z","kind":"upstream_error",
 "provider":"zai","model":"glm-5.3","status":429,"retry_after_seconds":60,
 "detail":"rate limit exceeded","classifier":false,"attempt":1,
 "failovers":["glm-5.3"],"cooldown_seconds":null,"request_id":"3f2a1c9d"}
```

| Field | Type | Meaning |
|---|---|---|
| `schema` | int | Row schema version |
| `ts` | string | Round-trip UTC timestamp |
| `kind` | string | One of the table in §3.1 |
| `provider` | string? | Provider involved; null for client-side kinds |
| `model` | string? | Registry model id; null when no route was chosen |
| `status` | int? | Upstream or gateway HTTP status |
| `retry_after_seconds` | int? | Upstream's `Retry-After`, when sent |
| `cooldown_seconds` | int? | Bench length for the quarantine kinds |
| `detail` | string? | Short scrubbed reason — **`SecretScrub` + truncate 200** |
| `classifier` | bool | Whether the request was `query_source: auto_mode` |
| `attempt` | int? | 0-based attempt index within the request |
| `failovers` | array | Model ids abandoned so far on this request |
| `request_id` | string? | Per-request correlation id (see §3.4) |

**Security:** no prompts, no completions, no key material, no bearer tokens.
`detail` goes through the existing `SecretScrub` used for upstream error bodies
and is truncated; the file is created 0600 in the already-0700 ledger
directory.

Rotation and pruning reuse `Ledger`'s rules (`incidents-YYYY-MM-DD.jsonl`,
`ledger_retention_days`). Implementation note: `Ledger` hardcodes
`requests.jsonl` / `requests-` — the rotation logic is parameterised by base
name rather than copy-pasted.

### 3.3 `GET /stats`

Authenticated exactly like `/v1/messages` (`RequireAuth`; not open like
`/healthz` — these numbers describe spend and are a fingerprint of the
instance). Read-only, no side effects.

```json
{
  "version": "0.4.0",
  "started_at": "2026-09-26T06:02:11.0000000Z",
  "uptime_seconds": 8025,
  "window": {"since": "2026-09-26T00:00:00.0000000Z", "days": 1},
  "requests": {
    "total": 412, "served": 401, "failed": 11,
    "classifier": 96, "dry_run": 0,
    "streaming": 305, "with_failover": 14
  },
  "latency_ms": {"p50": 1840, "p90": 6120, "p95": 9400, "p99": 23110, "max": 41002},
  "tokens": {"input": 1284221, "output": 98443, "input_estimated_rows": 37},
  "cost_usd": {"actual": 0.4182, "estimated": 0.7731, "subscription_rows": 88},
  "by_provider": [
    {"provider": "deepseek", "requests": 260, "failed": 3,
     "latency_p95_ms": 7300, "cost_usd": 0.2011,
     "quarantined": false, "quarantined_until": null}
  ],
  "by_model": [
    {"model": "deepseek-flash", "requests": 240, "failed": 2,
     "latency_p95_ms": 6900, "cost_usd": 0.1804, "quarantined": false}
  ],
  "incidents": {
    "total": 19,
    "by_kind": {"failover": 14, "upstream_error": 4, "model_quarantined": 1},
    "by_provider": {"zai": 12, "kimi": 7},
    "recent": [
      {"ts": "2026-09-26T08:15:56Z", "kind": "upstream_error",
       "provider": "zai", "model": "glm-5.3", "status": 429,
       "detail": "rate limit exceeded"}
    ]
  },
  "quarantine": {
    "providers": [{"provider": "kimi", "until": "2026-09-26T08:44:00Z"}],
    "models": [{"model": "claude-opus-5", "until": "2026-09-26T08:20:00Z"}]
  },
  "subscription": {"limit_per_5h": 50, "used_per_model": {"claude-sonnet-5": 12}}
}
```

Two data sources, both already on disk:

- **Process counters** (in memory, since start): request outcomes, latency
  samples, token and cost sums, incident counts. Authoritative for "since this
  process started", free to read, lost on restart — which is honest and stated
  in `started_at`.
- **Ledger + incidents replay** (bounded window, default 1 day, `?days=N` up to
  `ledger_retention_days`): what the files say, surviving restarts. This is
  what makes "issues registered during its running" answerable across a
  restart.

`/stats` reports the replayed window and labels it (`window`); the in-process
counters appear under `process` when they differ from the window (e.g. a
restart mid-day). Percentiles come from the replayed rows — exact, no
reservoir sampling, since the window is a bounded number of lines.

Cost: reading one or two ledger files per call is a few MB at worst and `/stats`
is operator-driven, not per-request. No caching in v1; if it ever matters, a
1-second memo is the obvious fix.

### 3.4 Request correlation id

A short random id per request (8 hex chars), so a console line, a ledger row
and one or more incident rows can be tied together. Added to `LedgerEntry` as
`request_id` — a **nullable added field**, which `LedgerEntry.SchemaVersion`'s
own doc comment explicitly says does not require a schema bump ("adding a
nullable field does not require it"). Also printed in the per-request console
line.

### 3.5 Metrics plumbing

New `Metrics` class (singleton, registered before the endpoints):

- `RecordServed(LedgerEntry)` — one call from the existing `LogServed` site, so
  counters and the ledger can never disagree.
- `RecordIncident(IncidentEntry)` — writes the incident file *and* bumps
  counters, one call.
- Concurrency: `Interlocked` for scalars; latency samples are not kept in
  memory (percentiles come from the replay), so there is no unbounded buffer.
- Failure isolation: both methods swallow and count their own write errors
  (`incident_write_failures` in `/stats`). A full disk must not fail a request.

### 3.6 Config

```yaml
# gateway.yaml
# Record operational issues (upstream errors, failovers, quarantines) to
# incidents.jsonl in ledger_dir. Rotated and pruned like requests.jsonl.
incidents: true
# Default window in days for GET /stats when ?days= is not given.
stats_window_days: 1
```

Both default to the values above; `incidents: false` disables the file (the
in-memory counters still work, so `/stats` degrades gracefully rather than
breaking).

## 4. Code change map

| File | Change |
|---|---|
| `src/Confluente/Incidents.cs` | **new** — `IncidentEntry` (record + schema) and `IncidentLog` (append/rotate/prune/replay), reusing the rotation rules |
| `src/Confluente/Ledger.cs` | parameterise rotation by base file name so `IncidentLog` reuses it; add nullable `RequestId` to `LedgerEntry`; expose a row-replay reader |
| `src/Confluente/Metrics.cs` | **new** — process counters, `RecordServed`/`RecordIncident`, snapshot assembly from counters + replay |
| `src/Confluente/Program.cs` | generate `request_id`; call `RecordIncident` at each site in §3.1; `MapGet("/stats")`; pass `Metrics` into `RunAttempt`/`WriteDryRun`; print the id in the console line |
| `src/Confluente/FailureTracker.cs` | optional `onQuarantine` callback so a provider bench raises an incident from where it is decided |
| `src/Confluente/QuotaTracker.cs` | same for the per-model bench; expose `QuarantinedUntil` for `/stats` |
| `src/Confluente/Config.cs` | `GatewaySettings`: `Incidents`, `StatsWindowDays` |
| `config/gateway.yaml` | the two new keys, commented as in §3.6 |
| `docs/reference/http-api.md` | `GET /stats` section |
| `docs/reference/ledger.md` | `request_id` row field; link to the new incidents page |
| `docs/reference/incidents.md` | **new** — incident format, kinds table, `jq` recipes |
| `docs/operations/running.md` | "Is it healthy?" — reading `/stats` |
| `mkdocs.yml` | nav entry for the incidents page |
| `spec.md` | tick the M2 `/stats` acceptance line |

## 5. Tests

Mirroring the existing suites (`LedgerEntryTests`, `FailureTrackerTests`,
`QuotaTrackerTests` — deterministic clocks, no real HTTP):

- **`IncidentLogTests`** — serialization is snake_case with explicit nulls;
  rotation renames to `incidents-YYYY-MM-DD.jsonl` on the first append after
  midnight; pruning honours `ledger_retention_days`; a corrupt line is skipped
  by the replay, not fatal; `detail` is scrubbed and truncated; file mode 0600.
- **`MetricsTests`** — counters after a scripted sequence of served/failed
  rows; percentiles exact against a known sample (p50/p95 boundaries at small
  n); a write failure increments `incident_write_failures` and does not throw;
  `incidents: false` keeps counters and writes no file.
- **`StatsTests`** — snapshot shape and field names; `?days=` clamps to
  retention; unauthenticated `/stats` is 401; quarantine state reflects a
  benched provider and model.
- **Existing suites must stay green** — particularly `QuotaTrackerTests`
  (the replay path `Ledger` changes touch) and `LedgerEntryTests` (the added
  nullable field must not rename or drop any existing key).

## 6. Milestones

| # | Milestone | Acceptance |
|---|---|---|
| O1 | **Incident log.** `Incidents.cs`, rotation reuse, wiring at every §3.1 site, config key | A forced upstream failure (unreachable provider) writes one `transport_error` + one `failover` row; the served request still succeeds via the next provider |
| O2 | **Metrics + `/stats`.** `Metrics.cs`, replay, endpoint, auth | `GET /stats` on a live instance returns the §3.3 shape with non-zero counts; unauthenticated is 401; numbers agree with `jq` over the same window |
| O3 | **Docs + correlation id.** `request_id` through console/ledger/incidents, docs pages, spec tick | One request's console line, ledger row and incident rows share an id; `mkdocs build` clean; spec M2 `/stats` line ticked |

## 7. Risks & mitigations

| # | Risk | Mitigation |
|---|---|---|
| 1 | An incident write failing (full disk, permissions) turns a working request into an error | `RecordIncident` swallows its own exceptions and counts them; never in the request's failure path |
| 2 | Touching `Ledger`'s rotation breaks `QuotaTracker`'s startup replay | Parameterise, do not rewrite; `QuotaTrackerTests` + `LedgerEntryTests` are the gate, run before each commit |
| 3 | Adding a ledger field silently renames an existing key (the `unified_5h` precedent) | `LedgerEntryTests` asserts the exact key set; `request_id` is plain snake_case with no digits |
| 4 | Incidents leak prompt or key material via `detail` | Reuse `SecretScrub`, truncate 200, and never pass a request body — only status lines and exception messages; asserted in tests |
| 5 | `/stats` becomes a fingerprinting surface | Authenticated like `/v1/messages`; `/healthz` stays version-free |
| 6 | Reading ledger files per `/stats` call is slow on a busy day | Window-bounded (default 1 day), files skipped by date as the quota replay already does; memo only if measured |
| 7 | Incident volume explodes during a provider outage (one row per attempt) | Rows are small and pruned with retention; `/stats` aggregates by kind so the file is not the reading surface |

## 8. Out of scope (deliberately)

- Prometheus/OpenMetrics exposition, dashboards, OpenTelemetry traces
  (decision §2.1 — revisit only when a scraper exists).
- Per-session (per bearer fingerprint) aggregation in `/stats`; the ledger
  already carries `auth_fp` and `jq` answers it.
- Alerting or notification on incident thresholds.
- Rewriting history: both files stay append-only.
- ~~A TUI/web dashboard.~~ **Revisited 2026-12-21.** Built as
  `src/Confluente.Dashboard`, a separate project in its own RPM subpackage on
  its own port with its own token. The exclusion held for the *gateway
  process*, which is what it was protecting: nothing was added there to serve
  a UI, and `/stats` (already planned here) is the only surface it consumes.

## 9. Progress log

Each step appended as it happens — newest last. `plans/observability-progress.md`
holds the running detail; this section keeps the one-line summary.

| Date | Step | State |
|---|---|---|
| 2026-09-26 | Plan drafted; surface + issue-log decisions taken with the user | done |
| 2026-09-26 | O1 incident log shipped (Incidents.cs, rotation reuse, all 12 kinds wired, config key, 11 tests) | done |
| 2026-12-21 | O2 shipped: `Metrics.cs` + `ReplayWindow`, `GET /stats` (authenticated), `stats_window_days`, `Ledger.OnAppend` observer, 16 tests | done |
| 2026-12-21 | O3 docs shipped: `/stats` reference, "Is it healthy?" in running.md, configuration reference | done |
| 2026-12-21 | Web dashboard built as a separate project/package (reverses §8's "no TUI/web dashboard" — the gateway process is unchanged) | done |

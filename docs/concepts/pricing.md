# Pricing

The cost driver is only as good as its price data. This page covers where that
data comes from, how it is layered, and when the gateway stops trusting it.

All rates are **USD per million tokens** ($/MTok).

## The three layers

Later layers win:

```
models.yaml seeds  <  prices.json (fetched)  <  prices.overrides.yaml (pinned)
```

**Seeds** live in `models.yaml` next to each model. They are placeholders —
enough to route on before the first fetch, and marked `source: seed` so the
staleness check flags them.

**`prices.json`** is written by `confluente prices update`, which scrapes the
provider pricing pages. It is generated; do not hand-edit it.

**`prices.overrides.yaml`** is yours. Anything here wins permanently and is
never considered stale — the right place for a negotiated rate, or for pinning
a price the scraper keeps getting wrong.

```yaml
# config/prices.overrides.yaml
glm-5.3:
  cost_in: 0.29
  cost_out: 1.14
```

## Time-aware rates

A model's price can depend on when the request happens.

```yaml
prices:
  cost_in: 0.44          # peak
  cost_out: 1.32         # peak
  off_peak_in: 0.22
  off_peak_out: 0.66
  peak_windows_utc:
    - { start: 1, end: 4, days: weekdays }
    - { start: 6, end: 10, days: weekdays }
```

`cost_in`/`cost_out` are the **peak** rates whenever `peak_windows_utc` is
present, and the flat rates when it is absent.

Windows use decimal hours in UTC and are wrap-aware: `start: 22, end: 2` means
22:00–02:00. `days` is `weekdays` (Mon–Fri) or `all`. Any hour not inside a
window — weekends included, when `days: weekdays` — bills off-peak.

The tier that priced a request is recorded in the ledger as `price_tier`:
`peak`, `off-peak` or `flat`.

## Updating prices

```sh
confluente prices update
# or, from a source checkout:
dotnet run --project src/Confluente -- prices update
```

Output names every model it touched and every one it could not:

```
  deepseek-v4-flash: 0.22 / 0.66 off-peak, 0.44 / 1.32 peak $/MTok (deepseek)
  glm-5.3-flash: 0.05 / 0.2 $/MTok (promo until 2026-09-09) (zai)
  kimi-k3: not found on platform.kimi.ai/docs/pricing (kept previous)
```

Provider pricing pages are authoritative. OpenRouter's public catalogue is
consulted only as a fallback, for models carrying an `or_slug` that the
provider fetch did not cover.

Models no longer in the registry are dropped from the store.

!!! warning "Scrapers break"
    These fetchers parse HTML. A redesigned pricing page means a fetch that
    finds nothing — reported as "kept previous", never as a silent zero. A
    price of zero would make a model *win every ranking*, so the failure mode
    is deliberately conservative. Run `prices update` periodically and read
    what it prints.

## Staleness

At startup the gateway warns about every price it does not trust:

```
[confluente] price for 'kimi-k3' is stale/unverified — run: dotnet run -- prices update
```

An entry is stale when any of these holds:

- it has never been fetched (a seed);
- it was fetched more than `price_ttl_days` ago (default 7);
- it carries a `promo_until` date that has passed.

Overrides are never stale.

Staleness is a warning, not a refusal. A stale price still ranks better than no
price — but it is exactly how a routing decision quietly becomes wrong, so the
warning is worth acting on.

## Cache-hit rates

The store records `cache_hit_in` (and `off_peak_cache_hit_in`) where providers
publish them. The after-the-fact `cost_actual` in the ledger uses them to price
the prompt tokens the provider reports as served from its cache; the cost
*driver* does **not**. The gateway cannot
know in advance which prompt prefix a provider will treat as cached, so it
prices every request at the cache-miss rate — pessimistic, and stable.

## Cost estimates versus reality

`cost_est` in the ledger is an estimate, computed from an estimated prompt size
and the *requested* `max_tokens` rather than tokens actually generated. It runs
high on output, and its input side depends on a four-characters-per-token
heuristic.

The ledger's `input_tokens` and `output_tokens` fields are more trustworthy:
whenever the upstream reports real usage, those are the reported numbers.
Reconciling the estimate against them is the M2 work.

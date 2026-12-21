// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;

namespace Confluente.Dashboard.Reading;

/// <summary>
/// The file-replay half of the dashboard: aggregates built from the gateway's
/// <c>requests.jsonl</c> and <c>incidents.jsonl</c>, memoized briefly so a
/// roomful of browser tabs does not re-read the ledger once per tab per
/// second.
/// </summary>
/// <remarks>
/// Reuses <see cref="ReplayWindow"/> from the gateway assembly rather than
/// reimplementing the walk. That matters more than the saved lines: the window
/// bound (skip a dated file whose UTC day precedes the window), the
/// torn-line tolerance and the field names all have to mean the same thing in
/// both processes, and a copy would drift the first time a ledger field was
/// added.
/// <para>
/// The memo is keyed on the window length and expires on a short TTL. It is
/// deliberately not invalidated by a file watcher: the ledger is appended to
/// constantly, so a watcher would invalidate on every request and buy nothing.
/// </para>
/// </remarks>
public sealed class ReportStore
{
    private readonly string _ledgerDir;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<int, Entry> _memo = new();

    private sealed record Entry(ReplayWindow Window, DateTime Built, DateTime Since);

    /// <summary>
    /// Creates the store over a ledger directory.
    /// </summary>
    /// <param name="ledgerDir">Absolute path of the gateway's ledger directory.</param>
    /// <param name="ttlSeconds">
    /// How long a built window is reused. A few seconds: long enough that a
    /// page with several panels costs one replay, short enough that the view
    /// still tracks a live session.
    /// </param>
    public ReportStore(string ledgerDir, int ttlSeconds = 3)
    {
        _ledgerDir = ledgerDir;
        _ttl = TimeSpan.FromSeconds(Math.Max(1, ttlSeconds));
    }

    /// <summary>Absolute path of the ledger directory being read.</summary>
    public string LedgerDir => _ledgerDir;

    /// <summary>True when the ledger directory exists and can be listed.</summary>
    public bool Available => Directory.Exists(_ledgerDir);

    /// <summary>
    /// Windows currently held in the memo. A test seam for the eviction that
    /// keeps a caller-chosen <c>days</c> from growing the cache without bound.
    /// </summary>
    public int MemoCount => _memo.Count;

    /// <summary>
    /// The aggregated window for the trailing <paramref name="days"/> days,
    /// from the memo when fresh.
    /// </summary>
    /// <param name="days">Window length in days, at least 1.</param>
    /// <param name="now">Clock override for tests; defaults to now.</param>
    public ReplayWindow Window(int days, DateTime? now = null)
    {
        var utcNow = now ?? DateTime.UtcNow;
        days = Math.Clamp(days, 1, 3650);
        var since = utcNow.Date.AddDays(-(days - 1));

        if (_memo.TryGetValue(days, out var hit) && utcNow - hit.Built < _ttl && hit.Since == since)
            return hit.Window;

        var window = ReplayWindow.Read(_ledgerDir, since, utcNow);
        _memo[days] = new Entry(window, utcNow, since);
        // Drop whatever has aged out, every time a miss adds one. `days` comes
        // from the query string, so without this an authenticated caller
        // walking ?days=1..N pins one ReplayWindow per distinct value — none
        // of which can ever be served again once its TTL passes, since a stale
        // entry is always recomputed above.
        foreach (var (key, entry) in _memo)
            if (utcNow - entry.Built >= _ttl)
                _memo.TryRemove(new KeyValuePair<int, Entry>(key, entry));
        return window;
    }

    /// <summary>
    /// The window plus the metadata a reader needs to interpret it: how many
    /// days, from when, and how many ledger files back it.
    /// </summary>
    /// <param name="days">Window length in days.</param>
    /// <param name="now">Clock override for tests.</param>
    public Dictionary<string, object?> Report(int days, DateTime? now = null)
    {
        var utcNow = now ?? DateTime.UtcNow;
        days = Math.Clamp(days, 1, 3650);
        var w = Window(days, utcNow);
        return new Dictionary<string, object?>
        {
            ["window"] = new Dictionary<string, object?>
            {
                ["since"] = utcNow.Date.AddDays(-(days - 1)).ToString("o"),
                ["days"] = days,
                ["generated_at"] = utcNow.ToString("o")
            },
            ["source"] = new Dictionary<string, object?>
            {
                ["ledger_dir"] = _ledgerDir,
                ["available"] = Available,
                ["request_files"] = Available ? Ledger.FilesNewestFirst(_ledgerDir).Count() : 0,
                ["incident_files"] = Available ? IncidentLog.FilesNewestFirst(_ledgerDir).Count() : 0
            },
            ["requests"] = w.Requests,
            ["latency_ms"] = w.Latency,
            ["tokens"] = w.Tokens,
            ["cost_usd"] = w.Cost,
            ["by_provider"] = w.ByProvider,
            ["by_model"] = w.ByModel,
            ["by_hour"] = w.ByHour,
            ["bucket_seconds"] = w.BucketSeconds,
            ["incidents"] = w.Incidents,
            ["recent"] = w.Recent
        };
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Text.Json;
using Confluente.Providers;

namespace Confluente;

/// <summary>
/// Subscription quota bookkeeping.
/// </summary>
/// <remarks>
/// Two mechanisms, both per model:
/// <list type="number">
/// <item><description><b>Soft filter</b> — a rolling 5-hour window counter per
/// model, rebuilt from the ledger on startup. The real quota is shared with
/// claude.ai and invisible to the gateway, so this is a depletion estimate
/// only; it removes candidates when a configured limit is hit, and never
/// blocks at the default (limit 0 = off).</description></item>
/// <item><description><b>Real-quota filter</b> — the account-wide
/// utilization Anthropic reports in the <c>anthropic-ratelimit-unified-*</c>
/// response headers. Once the 5-hour or 7-day window reaches the configured
/// fraction (or the unified status reads <c>rejected</c>), every subscription
/// model leaves routing until that window's reset, or for
/// <see cref="UtilizationRecheck"/> when no reset was sent — no subscription
/// request means no fresh header, so the block must expire on its own.</description></item>
/// <item><description><b>Hard backstop</b> — a per-model 429 quarantine
/// honoring <c>Retry-After</c>. Upstream throttling degrades per model (Opus
/// throttles while Haiku keeps working), so quarantine targets the model,
/// never the provider.</description></item>
/// </list>
/// <para>
/// Both filters announce each transition into exclusion exactly once
/// (<see cref="NewlyExhausted"/>, <see cref="DrainNotices"/>), so the
/// incident log records why subscription models left routing instead of the
/// switch happening silently.
/// </para>
/// <para>
/// Concurrency: requests arrive in parallel, so the bench is a
/// <see cref="Quarantine"/> and the per-model timestamp lists live in a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/>. The lists themselves are
/// mutable, so every read and write of one holds that list's own lock — fine
/// here because the contention is per model, not global.
/// </para>
/// </remarks>
public sealed class QuotaTracker
{
    /// <summary>Length of the rolling usage window: five hours.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);

    /// <summary>
    /// How long a utilization block lasts when the upstream sent no reset
    /// time; the next subscription request then refreshes the reading.
    /// </summary>
    public static readonly TimeSpan UtilizationRecheck = TimeSpan.FromMinutes(10);

    private readonly int _limitPerWindow;
    private readonly double _utilizationLimit;
    private readonly ConcurrentDictionary<string, List<DateTime>> _requests = new();
    private readonly Quarantine _quarantine = new();
    private readonly HashSet<string> _announced = new();
    private readonly ConcurrentQueue<string> _notices = new();
    private readonly object _utilizationLock = new();
    private DateTime _utilizationBlockedUntil = DateTime.MinValue;

    /// <summary>
    /// Builds the tracker, replaying the ledger so a restart does not reset
    /// the estimate of what has already been spent.
    /// </summary>
    /// <param name="ledgerDir">Directory holding the <c>*.jsonl</c> ledger files.</param>
    /// <param name="limitPerWindow">
    /// Requests per model per window before the soft filter kicks in.
    /// <c>0</c> disables it.
    /// </param>
    /// <param name="utilizationLimit">
    /// Fraction (0-1) of a reported quota window at which subscription models
    /// leave routing. <c>0</c> disables it.
    /// </param>
    public QuotaTracker(string ledgerDir, int limitPerWindow = 0, DateTime? utcNow = null, double utilizationLimit = 0)
    {
        _limitPerWindow = limitPerWindow;
        _utilizationLimit = utilizationLimit;
        RebuildFromLedger(ledgerDir, utcNow ?? DateTime.UtcNow);
    }

    // Counts only subscription-billed requests — those are the ones burning
    // quota (billing == "subscription" in the ledger).
    private void RebuildFromLedger(string ledgerDir, DateTime now)
    {
        // Only the trailing window can ever affect a count. Two bounds keep the
        // replay O(window) instead of O(history): a dated file whose date is
        // strictly before the cutoff cannot hold an in-window entry (rotation
        // names each file for its own UTC day), so it is skipped without being
        // read — and because files come newest-first, the first such file ends
        // the whole replay. The current requests.jsonl and the previous day's
        // file are read in full and filtered per line.
        var cutoff = now - Window;
        try
        {
            foreach (var file in Ledger.FilesNewestFirst(ledgerDir))
            {
                if (Ledger.TryParseDatedName(Path.GetFileName(file), out var fileDate)
                    && fileDate < cutoff.Date)
                    break;

                foreach (var line in File.ReadLines(file))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;
                        // Only explicit subscription entries burn quota —
                        // legacy lines without a billing field were
                        // usage-billed and are skipped.
                        if (!root.TryGetProperty("billing", out var b) || b.GetString() != "subscription") continue;
                        if (!root.TryGetProperty("model", out var m) || m.GetString() is not string model) continue;
                        if (!root.TryGetProperty("ts", out var ts)
                            || !DateTime.TryParse(ts.GetString(), null,
                                System.Globalization.DateTimeStyles.RoundtripKind, out var when)) continue;
                        if (when < cutoff) continue;
                        Add(model, when);
                    }
                    catch (JsonException) { }
                }
            }
        }
        catch (IOException) { }
    }

    /// <summary>
    /// Counts one subscription-billed request against
    /// <paramref name="model"/>'s window.
    /// </summary>
    public void Record(string model, DateTime now) => Add(model, now);

    // The list is mutable, so its own lock guards every touch of it. The
    // dictionary lookup is lock-free; GetOrAdd may construct a spare list under
    // contention, but only one is ever stored and that is the one locked.
    private void Add(string model, DateTime when)
    {
        var list = _requests.GetOrAdd(model, _ => new List<DateTime>());
        lock (list) list.Add(when);
    }

    /// <summary>
    /// Subscription-billed requests recorded for <paramref name="model"/> in
    /// the trailing <see cref="Window"/>. Expired entries are pruned as a side
    /// effect, so the backing list cannot grow without bound.
    /// </summary>
    public int CountInWindow(string model, DateTime now)
    {
        if (!_requests.TryGetValue(model, out var list)) return 0;
        var cutoff = now - Window;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            return list.Count;
        }
    }

    /// <summary>
    /// Soft filter: true when the configured per-window limit has been
    /// reached. Always false when no limit is configured.
    /// </summary>
    public bool Exhausted(string model, DateTime now)
    {
        if (_limitPerWindow <= 0) return false;
        var n = CountInWindow(model, now);
        return n >= _limitPerWindow;
    }

    /// <summary>
    /// Benches <paramref name="model"/> after an upstream 429, until
    /// <paramref name="retryAfterSeconds"/> have elapsed.
    /// </summary>
    /// <remarks>
    /// A <c>Retry-After</c> of zero (or negative) means the upstream is asking
    /// for no wait at all, so the model is left eligible rather than benched
    /// for a nominal instant.
    /// </remarks>
    public void Quarantine(string model, DateTime now, int retryAfterSeconds) =>
        _quarantine.Bench(model, now, Math.Max(0, retryAfterSeconds));

    /// <summary>True while <paramref name="model"/> is still benched.</summary>
    public bool IsQuarantined(string model, DateTime now) =>
        _quarantine.IsBenched(model, now);

    /// <summary>
    /// The currently quarantined model ids — passed to
    /// <see cref="Router.Route"/> as the exclusion set on a failover attempt.
    /// </summary>
    public HashSet<string> QuarantinedIds(DateTime now) => _quarantine.Benched(now);

    /// <summary>
    /// Model ids the soft filter currently excludes: subscription-eligible
    /// models that have reached <see cref="GatewaySettings.SubscriptionQuotaLimit"/>
    /// in the trailing window. Empty when no limit is configured.
    /// </summary>
    /// <param name="subscriptionModels">
    /// The subscription-eligible model ids — only those can burn quota, so
    /// only those are worth testing.
    /// </param>
    /// <param name="now">Current UTC time.</param>
    public HashSet<string> ExhaustedIds(IEnumerable<string> subscriptionModels, DateTime now)
    {
        var ids = new HashSet<string>();
        if (_limitPerWindow <= 0) return ids;
        foreach (var id in subscriptionModels)
            if (Exhausted(id, now)) ids.Add(id);
        return ids;
    }

    /// <summary>
    /// The members of <paramref name="exhausted"/> not announced since they
    /// last became eligible; models no longer exhausted are forgotten, so
    /// their next exhaustion is announced again.
    /// </summary>
    public List<string> NewlyExhausted(HashSet<string> exhausted)
    {
        lock (_announced)
        {
            _announced.IntersectWith(exhausted);
            var fresh = exhausted.Where(id => _announced.Add(id)).ToList();
            return fresh;
        }
    }

    /// <summary>
    /// Folds one subscription response's quota headers into the real-quota
    /// filter. A reading under the limit lifts any block; a reading at or
    /// over it blocks until the window's reset. A no-op when disabled.
    /// </summary>
    public void Observe(NativeQuota quota, DateTime now)
    {
        if (_utilizationLimit <= 0) return;
        var until = DateTime.MinValue;
        string? why = null;
        if (string.Equals(quota.Status, "rejected", StringComparison.OrdinalIgnoreCase))
        {
            until = ParseReset(quota.Reset5h) ?? now + UtilizationRecheck;
            why = "unified status rejected";
        }
        if (ParseUtilization(quota.Unified5h) is double u5 && u5 >= _utilizationLimit)
        {
            until = Max(until, ParseReset(quota.Reset5h) ?? now + UtilizationRecheck);
            why = FormattableString.Invariant($"5h utilization {u5:0.##} >= {_utilizationLimit:0.##}");
        }
        if (ParseUtilization(quota.Unified7d) is double u7 && u7 >= _utilizationLimit)
        {
            until = Max(until, ParseReset(quota.Reset7d) ?? now + UtilizationRecheck);
            why = FormattableString.Invariant($"7d utilization {u7:0.##} >= {_utilizationLimit:0.##}");
        }
        // Nothing parseable at all says nothing about the quota — keep state.
        if (why == null && ParseUtilization(quota.Unified5h) == null && ParseUtilization(quota.Unified7d) == null)
            return;
        lock (_utilizationLock)
        {
            var wasBlocked = _utilizationBlockedUntil > now;
            _utilizationBlockedUntil = until;
            if (why != null && !wasBlocked)
                _notices.Enqueue($"{why}; subscription models excluded until {until:o}");
        }
    }

    /// <summary>
    /// True while the real-quota filter keeps every subscription model out of
    /// routing.
    /// </summary>
    public bool UtilizationBlocked(DateTime now)
    {
        lock (_utilizationLock) return _utilizationBlockedUntil > now;
    }

    /// <summary>
    /// Real-quota transitions not yet written to the incident log, oldest
    /// first. Each is handed out once.
    /// </summary>
    public IEnumerable<string> DrainNotices()
    {
        while (_notices.TryDequeue(out var n)) yield return n;
    }

    /// <summary>
    /// Parses an <c>anthropic-ratelimit-unified-*-utilization</c> header value
    /// to a 0-1 fraction, or null when it is absent or unparseable.
    /// </summary>
    /// <remarks>
    /// Anthropic reports a 0-1 fraction; a trailing <c>%</c> (or a value above
    /// 1) is read as a percentage so either spelling lands on the same scale.
    /// </remarks>
    /// <param name="raw">The raw header value.</param>
    public static double? ParseUtilization(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        var percent = s.EndsWith('%');
        if (percent) s = s[..^1];
        if (!double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) || v < 0) return null;
        return percent || v > 1 ? v / 100 : v;
    }

    /// <summary>
    /// Parses a quota-window reset header to UTC, or null when it is absent or
    /// unparseable. Accepts Unix seconds or an ISO-8601 timestamp.
    /// </summary>
    /// <param name="raw">The raw header value.</param>
    public static DateTime? ParseReset(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (long.TryParse(raw.Trim(), out var secs) && secs > 0)
            return DateTimeOffset.FromUnixTimeSeconds(secs).UtcDateTime;
        return DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var when) ? when : null;
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}

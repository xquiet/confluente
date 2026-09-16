// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Text.Json;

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
/// <item><description><b>Hard backstop</b> — a per-model 429 quarantine
/// honoring <c>Retry-After</c>. Upstream throttling degrades per model (Opus
/// throttles while Haiku keeps working), so quarantine targets the model,
/// never the provider.</description></item>
/// </list>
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

    private readonly int _limitPerWindow;
    private readonly ConcurrentDictionary<string, List<DateTime>> _requests = new();
    private readonly Quarantine _quarantine = new();

    /// <summary>
    /// Builds the tracker, replaying the ledger so a restart does not reset
    /// the estimate of what has already been spent.
    /// </summary>
    /// <param name="ledgerDir">Directory holding the <c>*.jsonl</c> ledger files.</param>
    /// <param name="limitPerWindow">
    /// Requests per model per window before the soft filter kicks in.
    /// <c>0</c> disables it.
    /// </param>
    public QuotaTracker(string ledgerDir, int limitPerWindow = 0, DateTime? utcNow = null)
    {
        _limitPerWindow = limitPerWindow;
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
}

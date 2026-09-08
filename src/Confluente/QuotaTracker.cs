// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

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
/// </remarks>
public sealed class QuotaTracker
{
    /// <summary>Length of the rolling usage window: five hours.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);

    private readonly int _limitPerWindow;
    private readonly Dictionary<string, List<DateTime>> _requests = new();
    private readonly Dictionary<string, DateTime> _quarantineUntil = new();

    /// <summary>
    /// Builds the tracker, replaying the ledger so a restart does not reset
    /// the estimate of what has already been spent.
    /// </summary>
    /// <param name="ledgerDir">Directory holding the <c>*.jsonl</c> ledger files.</param>
    /// <param name="limitPerWindow">
    /// Requests per model per window before the soft filter kicks in.
    /// <c>0</c> disables it.
    /// </param>
    public QuotaTracker(string ledgerDir, int limitPerWindow = 0)
    {
        _limitPerWindow = limitPerWindow;
        RebuildFromLedger(ledgerDir);
    }

    // Counts only subscription-billed requests — those are the ones burning
    // quota (billing == "subscription" in the ledger).
    private void RebuildFromLedger(string ledgerDir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(ledgerDir, "*.jsonl"))
            {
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
                        _requests.TryAdd(model, new List<DateTime>());
                        _requests[model].Add(when);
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
    public void Record(string model, DateTime now)
    {
        lock (_requests)
        {
            _requests.TryAdd(model, new List<DateTime>());
            _requests[model].Add(now);
        }
    }

    /// <summary>
    /// Subscription-billed requests recorded for <paramref name="model"/> in
    /// the trailing <see cref="Window"/>. Expired entries are pruned as a side
    /// effect, so the backing list cannot grow without bound.
    /// </summary>
    public int CountInWindow(string model, DateTime now)
    {
        lock (_requests)
        {
            if (!_requests.TryGetValue(model, out var list)) return 0;
            var cutoff = now - Window;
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
    public void Quarantine(string model, DateTime now, int retryAfterSeconds) =>
        _quarantineUntil[model] = now.AddSeconds(Math.Max(0, retryAfterSeconds));

    /// <summary>True while <paramref name="model"/> is still benched.</summary>
    public bool IsQuarantined(string model, DateTime now) =>
        _quarantineUntil.TryGetValue(model, out var until) && now < until;

    /// <summary>
    /// The currently quarantined model ids — passed to
    /// <see cref="Router.Route"/> as the exclusion set on a failover attempt.
    /// </summary>
    public HashSet<string> QuarantinedIds(DateTime now)
    {
        var ids = new HashSet<string>();
        foreach (var (model, until) in _quarantineUntil)
            if (now < until) ids.Add(model);
        return ids;
    }
}

using System.Text.Json;

namespace Confluente;

// Subscription quota bookkeeping. Two
// mechanisms, both per model:
//
// 1. Soft filter — a rolling 5-hour window counter per model, rebuilt from
//    the ledger on startup. The real quota is shared with claude.ai and
//    invisible to the gateway, so this is a depletion estimate only; it
//    removes candidates when a configured limit is hit and never blocks at
//    the default (limit 0 = off).
// 2. Hard backstop — per-model 429 quarantine honoring Retry-After. Upstream
//    throttling degrades per model (Opus throttles while Haiku works), so
//    quarantine targets the model, never the provider.
public sealed class QuotaTracker
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);

    private readonly int _limitPerWindow;
    private readonly Dictionary<string, List<DateTime>> _requests = new();
    private readonly Dictionary<string, DateTime> _quarantineUntil = new();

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

    public void Record(string model, DateTime now)
    {
        lock (_requests)
        {
            _requests.TryAdd(model, new List<DateTime>());
            _requests[model].Add(now);
        }
    }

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

    // Soft filter: only when a limit is configured (0 = never exhausted).
    public bool Exhausted(string model, DateTime now)
    {
        if (_limitPerWindow <= 0) return false;
        var n = CountInWindow(model, now);
        return n >= _limitPerWindow;
    }

    public void Quarantine(string model, DateTime now, int retryAfterSeconds) =>
        _quarantineUntil[model] = now.AddSeconds(Math.Max(0, retryAfterSeconds));

    public bool IsQuarantined(string model, DateTime now) =>
        _quarantineUntil.TryGetValue(model, out var until) && now < until;

    // Live view for the router: quarantined model ids only.
    public HashSet<string> QuarantinedIds(DateTime now)
    {
        var ids = new HashSet<string>();
        foreach (var (model, until) in _quarantineUntil)
            if (now < until) ids.Add(model);
        return ids;
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Confluente;

/// <summary>
/// One model's stored price matrix, together with its provenance.
/// </summary>
public sealed class PriceEntry
{
    /// <summary>Cache-miss input rate ($/MTok); the peak rate when windows exist.</summary>
    public double CostIn { get; set; }

    /// <summary>Output rate ($/MTok); the peak rate when windows exist.</summary>
    public double CostOut { get; set; }

    /// <summary>Cache-hit input rate ($/MTok), when published.</summary>
    public double? CacheHitIn { get; set; }

    /// <summary>Off-peak cache-miss input rate ($/MTok).</summary>
    public double? OffPeakIn { get; set; }

    /// <summary>Off-peak output rate ($/MTok).</summary>
    public double? OffPeakOut { get; set; }

    /// <summary>Off-peak cache-hit input rate ($/MTok).</summary>
    public double? OffPeakCacheHitIn { get; set; }

    /// <summary>Peak windows in UTC; empty means flat pricing.</summary>
    public List<PeakWindowDef> PeakWindowsUtc { get; set; } = new();

    /// <summary>Currency of the rates. Always USD in phase 1.</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>
    /// Where this entry came from: <c>seed</c> (a models.yaml placeholder),
    /// <c>override</c> (user-pinned, never stale), <c>openrouter</c>, or a
    /// provider pricing page such as <c>deepseek-pricing-page</c>.
    /// </summary>
    public string Source { get; set; } = "seed";

    /// <summary>
    /// Round-trip timestamp of the last successful fetch, or null for a seed
    /// that has never been refreshed. Drives the staleness check.
    /// </summary>
    public string? FetchedAt { get; set; }

    /// <summary>
    /// ISO date a promotional rate expires; a passed date forces staleness.
    /// </summary>
    public string? PromoUntil { get; set; }

    /// <summary>
    /// The cache-hit input rate in force at <paramref name="utc"/> — the
    /// off-peak hit rate when the same clock reading prices off-peak and one
    /// is published, else the peak/flat hit rate. Null when the provider
    /// publishes no cache price.
    /// </summary>
    public double? CacheHitRateAt(DateTime utc) =>
        RateAt(utc).Tier == "off-peak" ? OffPeakCacheHitIn ?? CacheHitIn : CacheHitIn;

    /// <summary>
    /// The rate in force at <paramref name="utc"/>: peak when the time falls
    /// inside any configured window, otherwise off-peak; <c>flat</c> when no
    /// windows are configured.
    /// </summary>
    /// <returns>Input rate, output rate, and the tier name that produced them.</returns>
    public (double CostIn, double CostOut, string Tier) RateAt(DateTime utc)
    {
        if (PeakWindowsUtc.Count == 0)
            return (CostIn, CostOut, "flat");
        var h = utc.Hour + utc.Minute / 60.0;
        var weekday = utc.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday;
        var inPeak = PeakWindowsUtc.Any(w =>
            (w.Days == "all" || (w.Days == "weekdays" && weekday)) &&
            (w.Start < w.End ? h >= w.Start && h < w.End : h >= w.Start || h < w.End));
        if (inPeak) return (CostIn, CostOut, "peak");
        return (OffPeakIn ?? CostIn, OffPeakOut ?? CostOut, "off-peak");
    }
}

/// <summary>
/// The local price store: what each model costs, and how fresh that number is.
/// </summary>
/// <remarks>
/// Precedence, lowest to highest: <c>models.yaml</c> seeds &lt;
/// <c>prices.json</c> (fetched) &lt; <c>prices.overrides.yaml</c> (user-pinned).
/// Seeds are placeholders until a real fetch sets <c>fetched_at</c>; the TTL
/// check warns about the rest at startup.
/// </remarks>
public sealed class PriceStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true
    };

    private readonly string _dir;
    private readonly int _ttlDays;

    /// <summary>Price entries by registry model id.</summary>
    public Dictionary<string, PriceEntry> Entries { get; private set; } = new();

    private PriceStore(string dir, int ttlDays)
    {
        _dir = dir;
        _ttlDays = ttlDays;
    }

    /// <summary>
    /// Builds the store by layering seeds, then <c>prices.json</c>, then
    /// <c>prices.overrides.yaml</c>. A corrupt <c>prices.json</c> is ignored
    /// and the seeds survive, rather than leaving the gateway priceless.
    /// </summary>
    /// <param name="dir">Config directory holding the price files.</param>
    /// <param name="seeds">The model registry, for the seed layer.</param>
    /// <param name="ttlDays">Staleness threshold in days.</param>
    public static PriceStore Load(string dir, IEnumerable<ModelDef> seeds, int ttlDays)
    {
        var store = new PriceStore(dir, ttlDays);
        foreach (var m in seeds)
            store.Entries[m.Id] = FromDef(m.Prices ?? new PriceDef { CostIn = m.CostIn, CostOut = m.CostOut }, "seed");

        var jsonPath = Path.Combine(dir, "prices.json");
        if (File.Exists(jsonPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                if (doc.RootElement.TryGetProperty("entries", out var entries))
                {
                    foreach (var e in entries.EnumerateObject())
                    {
                        var prev = store.Entries.GetValueOrDefault(e.Name);
                        var entry = new PriceEntry
                        {
                            CostIn = OptDouble(e.Value, "cost_in") ?? prev?.CostIn ?? 0,
                            CostOut = OptDouble(e.Value, "cost_out") ?? prev?.CostOut ?? 0,
                            CacheHitIn = OptDouble(e.Value, "cache_hit_in"),
                            OffPeakIn = OptDouble(e.Value, "off_peak_in"),
                            OffPeakOut = OptDouble(e.Value, "off_peak_out"),
                            OffPeakCacheHitIn = OptDouble(e.Value, "off_peak_cache_hit_in"),
                            Currency = e.Value.TryGetProperty("currency", out var cu) ? cu.GetString() ?? "USD" : "USD",
                            Source = e.Value.TryGetProperty("source", out var s) ? s.GetString() ?? "json" : "json",
                            FetchedAt = e.Value.TryGetProperty("fetched_at", out var fa) ? fa.GetString() : null,
                            PromoUntil = e.Value.TryGetProperty("promo_until", out var pu) ? pu.GetString() : null
                        };
                        if (e.Value.TryGetProperty("peak_windows_utc", out var wins) && wins.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var w in wins.EnumerateArray())
                                entry.PeakWindowsUtc.Add(new PeakWindowDef
                                {
                                    Start = w.TryGetProperty("start", out var st) ? st.GetDouble() : 0,
                                    End = w.TryGetProperty("end", out var en) ? en.GetDouble() : 0,
                                    Days = w.TryGetProperty("days", out var dy) ? dy.GetString() ?? "weekdays" : "weekdays"
                                });
                        }
                        store.Entries[e.Name] = entry;
                    }
                }
            }
            catch (JsonException) { /* keep seeds on corrupt file */ }
        }

        var ovPath = Path.Combine(dir, "prices.overrides.yaml");
        if (File.Exists(ovPath))
        {
            var d = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build();
            var overrides = d.Deserialize<Dictionary<string, PriceDef>>(File.ReadAllText(ovPath));
            if (overrides != null)
            {
                foreach (var (id, o) in overrides)
                    store.Entries[id] = FromDef(o, "override");
            }
        }
        return store;
    }

    private static double? OptDouble(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static PriceEntry FromDef(PriceDef p, string source) => new()
    {
        CostIn = p.CostIn,
        CostOut = p.CostOut,
        CacheHitIn = p.CacheHitIn,
        OffPeakIn = p.OffPeakIn,
        OffPeakOut = p.OffPeakOut,
        OffPeakCacheHitIn = p.OffPeakCacheHitIn,
        PeakWindowsUtc = p.PeakWindowsUtc,
        PromoUntil = p.PromoUntil,
        Source = source
    };

    /// <summary>
    /// Records a freshly fetched price, stamping it with its source and fetch
    /// time so the staleness check can see it.
    /// </summary>
    public void Set(string modelId, PriceDef p, string source, DateTime fetchedAt)
    {
        var entry = FromDef(p, source);
        entry.FetchedAt = fetchedAt.ToString("o");
        Entries[modelId] = entry;
    }

    /// <summary>
    /// Writes the whole store to <c>prices.json</c>, keys sorted so the file
    /// diffs cleanly between runs.
    /// </summary>
    public void Save()
    {
        Directory.CreateDirectory(_dir);
        var payload = new
        {
            version = 1,
            entries = Entries.OrderBy(e => e.Key).ToDictionary(e => e.Key, e => new
            {
                e.Value.CostIn,
                e.Value.CostOut,
                e.Value.CacheHitIn,
                e.Value.OffPeakIn,
                e.Value.OffPeakOut,
                e.Value.OffPeakCacheHitIn,
                peak_windows_utc = e.Value.PeakWindowsUtc.Select(w => new { w.Start, w.End, w.Days }),
                e.Value.Currency,
                e.Value.Source,
                e.Value.FetchedAt,
                e.Value.PromoUntil
            })
        };
        File.WriteAllText(Path.Combine(_dir, "prices.json"), JsonSerializer.Serialize(payload, JsonOpts));
    }

    /// <summary>
    /// Model ids whose price should not be trusted: never fetched, fetched
    /// longer ago than the TTL, or carrying a promotional rate whose deadline
    /// has passed. User-pinned overrides are never stale.
    /// </summary>
    /// <remarks>
    /// The gateway warns about these at startup rather than refusing to route
    /// — a stale price still ranks better than no price at all.
    /// </remarks>
    public IEnumerable<string> StaleModels(DateTime now) =>
        Entries.Where(e =>
        {
            if (e.Value.Source == "override") return false;
            if (e.Value.PromoUntil is string p && DateTime.TryParse(p, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var promo) && now > promo)
                return true;
            return e.Value.FetchedAt == null ||
                   !DateTime.TryParse(e.Value.FetchedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var fetched) ||
                   (now - fetched).TotalDays > _ttlDays;
        }).Select(e => e.Key);
}

using System.Text.Json;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Confluente;

public sealed class PriceEntry
{
    public double CostIn { get; set; }        // cache-miss input — peak rate when windows present
    public double CostOut { get; set; }       // output — peak rate when windows present
    public double? CacheHitIn { get; set; }
    public double? OffPeakIn { get; set; }
    public double? OffPeakOut { get; set; }
    public double? OffPeakCacheHitIn { get; set; }
    public List<PeakWindowDef> PeakWindowsUtc { get; set; } = new();
    public string Currency { get; set; } = "USD";
    public string Source { get; set; } = "seed";
    public string? FetchedAt { get; set; }
    public string? PromoUntil { get; set; }

    // Time-aware rate: peak if the UTC time falls in any window, else
    // off-peak; flat when no windows are configured.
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

// Local price store. Precedence: models.yaml seeds < prices.json < prices.overrides.yaml.
// Seeds are placeholders until a real fetch sets fetched_at (TTL check warns on startup).
public sealed class PriceStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true
    };

    private readonly string _dir;
    private readonly int _ttlDays;

    public Dictionary<string, PriceEntry> Entries { get; private set; } = new();

    private PriceStore(string dir, int ttlDays)
    {
        _dir = dir;
        _ttlDays = ttlDays;
    }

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

    public void Set(string modelId, PriceDef p, string source, DateTime fetchedAt)
    {
        var entry = FromDef(p, source);
        entry.FetchedAt = fetchedAt.ToString("o");
        Entries[modelId] = entry;
    }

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

    // Overrides are user-pinned and never stale; seeds are stale until fetched;
    // a passed promo deadline is stale regardless of fetch date.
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

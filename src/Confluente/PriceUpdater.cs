// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Confluente;

/// <summary>
/// Fetchers for the provider pricing pages — the authoritative source per
/// spec §4.2 — plus the OpenRouter public API as a cross-check.
/// </summary>
/// <remarks>
/// Each fetcher returns registry model ids mapped to their price matrix; the
/// caller applies results only for models it actually has configured. These
/// scrape HTML, so they are inherently brittle: a fetcher that cannot find
/// what it expects throws <see cref="InvalidDataException"/> or returns fewer
/// entries, and the caller keeps the previous prices rather than zeroing them.
/// </remarks>
public static class PriceUpdater
{
    private static double P(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    private static string StripTags(string html) => Regex.Replace(html, "<[^>]+>", " ");

    /// <summary>
    /// Fetches DeepSeek prices from
    /// <c>api-docs.deepseek.com/quick_start/pricing/</c>.
    /// </summary>
    /// <remarks>
    /// The table is transposed: a MODEL header row, then one row per metric
    /// (off-peak and peak). Peak windows are parsed from the surrounding prose,
    /// so this is the one provider whose entries carry
    /// <see cref="PriceDef.PeakWindowsUtc"/>.
    /// </remarks>
    /// <exception cref="InvalidDataException">
    /// The peak-window text or the model header row could not be found — the
    /// page shape changed.
    /// </exception>
    public static async Task<Dictionary<string, PriceDef>> FetchDeepSeekAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://api-docs.deepseek.com/quick_start/pricing/", ct);
        var flat = Regex.Replace(html, "\\s+", " ");

        var winText = Regex.Match(flat, "Peak hours are ([^.]*)").Groups[1].Value;
        var windows = Regex.Matches(winText, @"(\d{2}):00\s*-\s*(\d{2}):00")
            .Select(m => new PeakWindowDef
            {
                Start = P(m.Groups[1].Value),
                End = P(m.Groups[2].Value),
                Days = winText.Contains("Monday through Friday") ? "weekdays" : "all"
            }).ToList();
        if (windows.Count == 0) throw new InvalidDataException("peak window text not found");

        var header = Regex.Match(flat, "MODEL(.*?)</tr>").Groups[1].Value;
        var ids = Regex.Matches(header, "deepseek-[a-z0-9.-]+").Select(m => m.Value).Distinct().ToList();
        if (ids.Count == 0) throw new InvalidDataException("model header row not found");

        // metric rows carry $values in model-column order; the metric name is
        // carried on the OFF-PEAK row and reused by the following PEAK row
        var data = ids.ToDictionary(id => id, _ => new Dictionary<string, double>());
        string cur = "";
        foreach (Match row in Regex.Matches(flat, "<tr[^>]*>(.*?)</tr>"))
        {
            var text = StripTags(row.Groups[1].Value).Replace("(1)", "").Replace("(2)", "");
            if (text.Contains("CACHE HIT")) cur = "hit";
            else if (text.Contains("CACHE MISS")) cur = "miss";
            else if (text.Contains("OUTPUT") && text.Contains("1M")) cur = "out";
            if (cur == "") continue;
            var off = text.Contains("OFF-PEAK");
            var vals = Regex.Matches(text, @"\$\s*([0-9.]+)").Select(m => P(m.Groups[1].Value)).ToArray();
            for (var i = 0; i < ids.Count && i < vals.Length; i++)
                data[ids[i]][cur + (off ? "Off" : "Peak")] = vals[i];
        }

        var result = new Dictionary<string, PriceDef>();
        foreach (var id in ids)
        {
            var d = data[id];
            if (!d.ContainsKey("missPeak") || !d.ContainsKey("missOff")) continue; // incomplete row
            result[id] = new PriceDef
            {
                CostIn = d["missPeak"],
                CostOut = d["outPeak"],
                CacheHitIn = d.GetValueOrDefault("hitPeak"),
                OffPeakIn = d["missOff"],
                OffPeakOut = d.GetValueOrDefault("outOff"),
                OffPeakCacheHitIn = d.GetValueOrDefault("hitOff"),
                PeakWindowsUtc = windows
            };
        }
        return result;
    }

    /// <summary>
    /// Fetches Z.ai (GLM) prices from <c>docs.z.ai/guides/overview/pricing</c>.
    /// </summary>
    /// <remarks>
    /// One row per model: Model | Input | Cached | storage | Output, where a
    /// live promotion renders each price twice (struck standard, then promo).
    /// Six dollar values therefore mean a promotion is running and the 2nd,
    /// 4th and 6th bill; three mean standard pricing. The promo end date is
    /// parsed from the surrounding prose into
    /// <see cref="PriceDef.PromoUntil"/>.
    /// </remarks>
    public static async Task<Dictionary<string, PriceDef>> FetchZaiAsync(HttpClient http, CancellationToken ct)
    {
        var html = await http.GetStringAsync("https://docs.z.ai/guides/overview/pricing", ct);
        var flat = Regex.Replace(html, "\\s+", " ");
        var targets = new Dictionary<string, string>
        {
            ["GLM-5.3"] = "glm-5.3",
            ["GLM-5.3-Flash"] = "glm-5.3-flash",
            ["GLM-4.6V"] = "glm-4.6v"
        };
        var promoDate = DateTime.TryParseExact(
            Regex.Match(flat, @"ends at 24:00 on ([A-Za-z]+ \d{1,2}, \d{4})").Groups[1].Value,
            "MMMM d, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd)
            ? pd.ToString("yyyy-MM-dd") : null;

        var result = new Dictionary<string, PriceDef>();
        foreach (Match row in Regex.Matches(flat, "<tr[^>]*>(.*?)</tr>"))
        {
            var text = StripTags(row.Groups[1].Value);
            // StripTags joins cells with spaces: the first token is the model name
            var name = Regex.Match(text.TrimStart(), @"^([^\s$]+)").Groups[1].Value;
            if (!targets.TryGetValue(name, out var id)) continue;
            var vals = Regex.Matches(text, @"\$\s*([0-9.]+)").Select(m => P(m.Groups[1].Value)).ToArray();
            if (vals.Length == 6) // promo live: std, promo, std, promo, std, promo
                result[id] = new PriceDef { CostIn = vals[1], CostOut = vals[5], CacheHitIn = vals[3], PromoUntil = promoDate };
            else if (vals.Length == 3)
                result[id] = new PriceDef { CostIn = vals[0], CostOut = vals[2], CacheHitIn = vals[1] };
        }
        return result;
    }

    /// <summary>
    /// Fetches Kimi prices from <c>platform.kimi.ai/docs/pricing/chat-*</c>,
    /// one page per model.
    /// </summary>
    /// <remarks>
    /// The pages are MDX serialized as JSX inside static HTML, so each model
    /// row appears as a JavaScript array: the id, <c>1M tokens</c>, three
    /// <c>$</c>/value fragments (cache-hit, cache-miss, output), then the
    /// context size. A page that fails to load is skipped and reported as
    /// missing by the caller.
    /// </remarks>
    public static async Task<Dictionary<string, PriceDef>> FetchKimiAsync(HttpClient http, CancellationToken ct)
    {
        var pages = new (string Page, string Id)[]
        {
            ("chat-k27-code", "kimi-k2.7-code"),
            ("chat-k3", "kimi-k3"),
            ("chat-k26", "kimi-k2.6")
        };
        var result = new Dictionary<string, PriceDef>();
        foreach (var (page, id) in pages)
        {
            try
            {
                var html = await http.GetStringAsync($"https://platform.kimi.ai/docs/pricing/{page}", ct);
                var flat = Regex.Replace(html, "\\s+", " ");
                var m = Regex.Match(flat, Regex.Escape("`" + id + "`,`1M tokens`") + "(.*?)`([\\d,]+) tokens`");
                if (!m.Success) continue;
                var vals = Regex.Matches(m.Groups[1].Value, "`\\$`,`([0-9.]+)`")
                    .Select(v => P(v.Groups[1].Value)).ToArray();
                if (vals.Length < 3) continue;
                result[id] = new PriceDef { CostIn = vals[1], CostOut = vals[2], CacheHitIn = vals[0] };
            }
            catch (HttpRequestException) { /* report as missing at the caller */ }
        }
        return result;
    }

    /// <summary>
    /// Fetches Qwen prices from the <c>www.qwencloud.com/models/&lt;id&gt;</c>
    /// marketplace pages.
    /// </summary>
    /// <remarks>
    /// Each page carries a price menu: a label, an optional struck original
    /// price when a promotion is running, then the current price — so the
    /// trailing value is the one that bills. Cache-hit pricing comes from the
    /// "Explicit Cache Read" row. These pages publish no promotion end date,
    /// so entries carry no <see cref="PriceDef.PromoUntil"/> and rely on the
    /// TTL alone.
    /// </remarks>
    public static async Task<Dictionary<string, PriceDef>> FetchQwenAsync(HttpClient http, CancellationToken ct)
    {
        var ids = new[] { "qwen3.7-flash", "qwen3.7-plus", "qwen3.8-flash", "qwen3.8-max" };
        var result = new Dictionary<string, PriceDef>();
        foreach (var id in ids)
        {
            try
            {
                var html = await http.GetStringAsync($"https://www.qwencloud.com/models/{id}", ct);
                var flat = Regex.Replace(html, "\\s+", " ");
                double? costIn = null, costOut = null, cacheHit = null;
                foreach (Match li in Regex.Matches(flat, "<li class=\"[^\"]*priceMenuItem[^\"]*\">(.*?)</li>"))
                {
                    var seg = li.Groups[1].Value;
                    var name = Regex.Match(seg, "priceName\">([^<]+)<").Groups[1].Value;
                    // originalPrice (struck, promo rows only) precedes the current one
                    var vals = Regex.Matches(seg, "Symbol\">\\$</span><span>([0-9.]+)</span>")
                        .Select(v => P(v.Groups[1].Value)).ToArray();
                    var val = vals.Length >= 2 ? vals[^1] : vals.Length == 1 ? vals[0] : -1.0;
                    switch (name)
                    {
                        case "Input": costIn = val; break;
                        case "Output": costOut = val; break;
                        case "Explicit Cache Read": cacheHit = val; break;
                    }
                }
                if (costIn is double ci && costOut is double co)
                    result[id] = new PriceDef { CostIn = ci, CostOut = co, CacheHitIn = cacheHit };
            }
            catch (HttpRequestException) { /* report as missing at the caller */ }
        }
        return result;
    }

    /// <summary>
    /// Fetches the OpenRouter model catalogue from
    /// <c>openrouter.ai/api/v1/models</c> (no API key needed).
    /// </summary>
    /// <remarks>
    /// The fallback source, keyed by OpenRouter slug rather than registry id —
    /// see <see cref="ModelDef.OrSlug"/>. OpenRouter quotes per-token prices;
    /// they are scaled to $/MTok here so every price in the store shares one
    /// unit.
    /// </remarks>
    public static async Task<Dictionary<string, (double CostIn, double CostOut)>> FetchOpenRouterAsync(
        HttpClient http, CancellationToken ct)
    {
        var result = new Dictionary<string, (double, double)>();
        var body = await http.GetStringAsync("https://openrouter.ai/api/v1/models", ct);
        using var doc = JsonDocument.Parse(body);
        foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var id = m.GetProperty("id").GetString() ?? "";
            if (!m.TryGetProperty("pricing", out var p)) continue;
            if (!p.TryGetProperty("prompt", out var pr) || pr.ValueKind != JsonValueKind.String) continue;
            if (!p.TryGetProperty("completion", out var co) || co.ValueKind != JsonValueKind.String) continue;
            if (!double.TryParse(pr.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var costIn)) continue;
            if (!double.TryParse(co.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var costOut)) continue;
            result[id] = (costIn * 1_000_000, costOut * 1_000_000);
        }
        return result;
    }
}

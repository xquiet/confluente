// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class PriceStoreTests
{
    private static List<ModelDef> Seeds() => new()
    {
        new() { Id = "deepseek-chat", Provider = "deepseek", CostIn = 0.28, CostOut = 0.42 }
    };

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PriceEntry WindowedEntry() => new()
    {
        CostIn = 0.44,
        CostOut = 1.32,
        OffPeakIn = 0.22,
        OffPeakOut = 0.66,
        PeakWindowsUtc = new() { new PeakWindowDef { Start = 1, End = 4 } }
    };

    [Fact]
    public void SeedsUsed_WhenNoFiles_AndStale()
    {
        var dir = TempDir();
        var store = PriceStore.Load(dir, Seeds(), 7);
        Assert.Equal(0.28, store.Entries["deepseek-chat"].CostIn);
        Assert.Equal("seed", store.Entries["deepseek-chat"].Source);
        Assert.Contains("deepseek-chat", store.StaleModels(DateTime.UtcNow));
    }

    [Fact]
    public void PricesJson_OverridesSeeds()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "prices.json"),
            "{\"version\":1,\"entries\":{\"deepseek-chat\":{\"cost_in\":0.30,\"cost_out\":0.44,\"currency\":\"USD\",\"source\":\"openrouter\",\"fetched_at\":\"2026-08-15T00:00:00Z\"}}}");
        var store = PriceStore.Load(dir, Seeds(), 7);
        Assert.Equal(0.30, store.Entries["deepseek-chat"].CostIn);
        Assert.Equal("openrouter", store.Entries["deepseek-chat"].Source);
    }

    [Fact]
    public void OverridesWin_AndNeverStale()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "prices.json"),
            "{\"version\":1,\"entries\":{\"deepseek-chat\":{\"cost_in\":0.30,\"cost_out\":0.44,\"currency\":\"USD\",\"source\":\"openrouter\",\"fetched_at\":\"2026-08-15T00:00:00Z\"}}}");
        File.WriteAllText(Path.Combine(dir, "prices.overrides.yaml"),
            "deepseek-chat:\n  cost_in: 0.25\n  cost_out: 0.40\n");
        var store = PriceStore.Load(dir, Seeds(), 7);
        Assert.Equal(0.25, store.Entries["deepseek-chat"].CostIn);
        Assert.Equal("override", store.Entries["deepseek-chat"].Source);
        Assert.DoesNotContain("deepseek-chat", store.StaleModels(DateTime.UtcNow));
    }

    [Fact]
    public void StaleAfterTtl()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "prices.json"),
            "{\"version\":1,\"entries\":{\"deepseek-chat\":{\"cost_in\":0.30,\"cost_out\":0.44,\"currency\":\"USD\",\"source\":\"openrouter\",\"fetched_at\":\"2026-01-01T00:00:00Z\"}}}");
        var store = PriceStore.Load(dir, Seeds(), 7);
        Assert.Contains("deepseek-chat", store.StaleModels(DateTime.UtcNow));
    }

    [Fact]
    public void Save_ThenLoad_Roundtrips()
    {
        var dir = TempDir();
        var store = PriceStore.Load(dir, Seeds(), 7);
        store.Set("deepseek-chat", new PriceDef { CostIn = 0.31, CostOut = 0.45 }, "openrouter", DateTime.UtcNow);
        store.Save();
        var reloaded = PriceStore.Load(dir, Seeds(), 7);
        Assert.Equal(0.31, reloaded.Entries["deepseek-chat"].CostIn);
        Assert.Equal(0.45, reloaded.Entries["deepseek-chat"].CostOut);
        Assert.Equal("openrouter", reloaded.Entries["deepseek-chat"].Source);
        Assert.DoesNotContain("deepseek-chat", reloaded.StaleModels(DateTime.UtcNow));
    }

    [Fact]
    public void Save_ThenLoad_RoundtripsWindows()
    {
        var dir = TempDir();
        var store = PriceStore.Load(dir, Seeds(), 7);
        store.Set("ds", new PriceDef
        {
            CostIn = 0.44,
            CostOut = 1.32,
            CacheHitIn = 0.014,
            OffPeakIn = 0.22,
            OffPeakOut = 0.66,
            OffPeakCacheHitIn = 0.007,
            PeakWindowsUtc = new() { new PeakWindowDef { Start = 1, End = 4 }, new PeakWindowDef { Start = 22, End = 2 } }
        }, "deepseek-pricing-page", DateTime.UtcNow);
        store.Save();
        var reloaded = PriceStore.Load(dir, new List<ModelDef> { new() { Id = "ds", CostIn = 9, CostOut = 9 } }, 7);
        var e = reloaded.Entries["ds"];
        Assert.Equal(2, e.PeakWindowsUtc.Count);
        Assert.Equal(0.22, e.OffPeakIn);
        Assert.Equal("peak", e.RateAt(new DateTime(2026, 8, 24, 2, 30, 0, DateTimeKind.Utc)).Tier);
        Assert.Equal("off-peak", e.RateAt(new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc)).Tier);
    }

    [Fact]
    public void RateAt_Flat_NoWindows()
    {
        var e = new PriceEntry { CostIn = 0.28, CostOut = 0.42 };
        var (ci, co, tier) = e.RateAt(new DateTime(2026, 8, 24, 2, 0, 0, DateTimeKind.Utc));
        Assert.Equal(0.28, ci);
        Assert.Equal(0.42, co);
        Assert.Equal("flat", tier);
    }

    [Fact]
    public void RateAt_Peak_InsideWeekdayWindow()
    {
        // Mon 2026-08-24 02:30 UTC inside 01:00-04:00
        var (ci, co, tier) = WindowedEntry().RateAt(new DateTime(2026, 8, 24, 2, 30, 0, DateTimeKind.Utc));
        Assert.Equal(0.44, ci);
        Assert.Equal(1.32, co);
        Assert.Equal("peak", tier);
    }

    [Fact]
    public void RateAt_OffPeak_OutsideWindow()
    {
        // Wed 2026-08-26 12:00 UTC
        var (ci, co, tier) = WindowedEntry().RateAt(new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc));
        Assert.Equal(0.22, ci);
        Assert.Equal(0.66, co);
        Assert.Equal("off-peak", tier);
    }

    [Fact]
    public void RateAt_Weekend_AlwaysOffPeak()
    {
        // Sat 2026-08-29 02:00 UTC — inside the hours, outside the weekdays
        var (_, _, tier) = WindowedEntry().RateAt(new DateTime(2026, 8, 29, 2, 0, 0, DateTimeKind.Utc));
        Assert.Equal("off-peak", tier);
    }

    [Fact]
    public void RateAt_WrapAroundWindow()
    {
        var e = new PriceEntry
        {
            CostIn = 1.0,
            CostOut = 2.0,
            OffPeakIn = 0.5,
            OffPeakOut = 1.0,
            PeakWindowsUtc = new() { new PeakWindowDef { Start = 22, End = 2 } }
        };
        Assert.Equal("peak", e.RateAt(new DateTime(2026, 8, 26, 23, 0, 0, DateTimeKind.Utc)).Tier);   // Wed 23:00
        Assert.Equal("peak", e.RateAt(new DateTime(2026, 8, 27, 1, 0, 0, DateTimeKind.Utc)).Tier);    // Thu 01:00
        Assert.Equal("off-peak", e.RateAt(new DateTime(2026, 8, 27, 12, 0, 0, DateTimeKind.Utc)).Tier); // Thu 12:00
    }

    [Fact]
    public void PromoExpired_IsStale()
    {
        var dir = TempDir();
        var store = PriceStore.Load(dir, Seeds(), 7);
        store.Set("deepseek-chat", new PriceDef { CostIn = 0.075, CostOut = 0.25, PromoUntil = "2026-08-01" },
            "zai-pricing-page", DateTime.UtcNow);
        Assert.Contains("deepseek-chat", store.StaleModels(new DateTime(2026, 8, 28, 0, 0, 0, DateTimeKind.Utc)));
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class AffinityTests
{
    // "incumbent" is dearer per cold token but publishes a cache-hit rate;
    // "rival" is cheaper cold and publishes none.
    private static AppConfig Config(bool rivalHasHit = false) => new()
    {
        Models = new List<ModelDef>
        {
            new() { Id = "incumbent", Provider = "p1", Context = 1_000_000, Caps = new() { "tool-use:basic" },
                    Prices = new PriceDef { CostIn = 1.00, CostOut = 0, CacheHitIn = 0.10 } },
            new() { Id = "rival", Provider = "p2", Context = 1_000_000, Caps = new() { "tool-use:basic" },
                    Prices = new PriceDef { CostIn = 0.80, CostOut = 0, CacheHitIn = rivalHasHit ? 0.08 : null } }
        },
        Providers = new()
        {
            ["p1"] = new ProviderDef { ApiBase = "https://a", Wire = "anthropic", KeyEnv = "A" },
            ["p2"] = new ProviderDef { ApiBase = "https://b", Wire = "anthropic", KeyEnv = "B" }
        }
    };

    private static PriceStore Prices(AppConfig cfg) => PriceStore.Load(Path.GetTempPath(), cfg.Models, 7);

    private static AnthropicRequest Req(string model = "auto") => new()
    {
        Model = model,
        MaxTokens = 64,
        Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
    };

    private static RouteResult? Route(AppConfig cfg, Dictionary<string, int>? warm, int est = 100_000,
        int min = 20_000, string? model = null, HashSet<string>? excludeProviders = null) =>
        Router.Route(Req(model ?? "auto"), cfg, Prices(cfg), null, est, out _, warm: warm, warmMinTokens: min,
            excludeProviders: excludeProviders);

    [Fact]
    public void WithoutWarmthTheCheaperColdModelWins()
    {
        Assert.Equal("rival", Route(Config(), null)!.Model.Id);
    }

    [Fact]
    public void WarmIncumbentBeatsCheaperColdRival()
    {
        var r = Route(Config(), new() { ["incumbent"] = 90_000 })!;
        Assert.Equal("incumbent", r.Model.Id);
        Assert.Equal("affinity", r.Reason);
        Assert.Equal(90_000, r.WarmTokens);
    }

    [Fact]
    public void WarmthSmallerThanTheSavingDoesNotHold()
    {
        // 5k warm of 100k: incumbent = 95k*1.0 + 5k*0.1 = 95.5k > rival 80k
        var r = Route(Config(), new() { ["incumbent"] = 5_000 })!;
        Assert.Equal("rival", r.Model.Id);
        Assert.Equal("cheapest", r.Reason);
    }

    [Fact]
    public void BelowTheMinimumPrefixAffinityIsIgnored()
    {
        var r = Route(Config(), new() { ["incumbent"] = 9_000 }, est: 10_000, min: 20_000)!;
        Assert.Equal("rival", r.Model.Id);
        Assert.Equal(0, r.WarmTokens);
    }

    [Fact]
    public void ModelWithoutPublishedHitRateGetsNoDiscount()
    {
        // rival warm but publishes no hit price: stays at 0.80 cold, still wins over 0.8*... incumbent cold
        var r = Route(Config(), new() { ["rival"] = 90_000 })!;
        Assert.Equal("rival", r.Model.Id);
        Assert.Equal(0, r.WarmTokens);
    }

    [Fact]
    public void WarmRivalWithHitRateStaysChosenWithoutBeingCalledAffinity()
    {
        // both warm; rival cheaper either way, so warmth did not change the winner
        var r = Route(Config(rivalHasHit: true), new() { ["incumbent"] = 90_000, ["rival"] = 90_000 })!;
        Assert.Equal("rival", r.Model.Id);
        Assert.Equal("cheapest", r.Reason);
    }

    [Fact]
    public void UnhealthyIncumbentIsNeverKeptOnWarmth()
    {
        var r = Route(Config(), new() { ["incumbent"] = 90_000 }, excludeProviders: new() { "p1" })!;
        Assert.Equal("rival", r.Model.Id);
    }

    [Fact]
    public void ForcedRouteBypassesAffinity()
    {
        var r = Route(Config(), new() { ["incumbent"] = 90_000 }, model: "rival")!;
        Assert.Equal("rival", r.Model.Id);
        Assert.Equal("forced", r.Reason);
    }

    [Fact]
    public void WarmTokensAreCappedAtTheCurrentPrompt()
    {
        var r = Route(Config(), new() { ["incumbent"] = 900_000 })!;
        Assert.Equal("incumbent", r.Model.Id);
        Assert.Equal(100_000, r.WarmTokens);
    }

    [Fact]
    public void TrackerWarmListsRecentModelsWithTheirPromptSize()
    {
        var now = new DateTime(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc);
        var t = new SessionTracker(utcNow: () => now);
        t.Record("s", "a", 100_000);
        now += TimeSpan.FromMinutes(2);
        t.Record("s", "b", 120_000);
        var warm = t.Warm("s", TimeSpan.FromMinutes(5));
        Assert.Equal(100_000, warm["a"]);
        Assert.Equal(120_000, warm["b"]);
        now += TimeSpan.FromMinutes(4);               // a is 6 min old, b is 4
        warm = t.Warm("s", TimeSpan.FromMinutes(5));
        Assert.False(warm.ContainsKey("a"));
        Assert.True(warm.ContainsKey("b"));
        Assert.Empty(t.Warm("nope", TimeSpan.FromMinutes(5)));
        Assert.Empty(t.Warm(null, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void TrackerIgnoresModelsRecordedWithoutAPrompt()
    {
        var t = new SessionTracker();
        t.Record("s", "a");
        Assert.Empty(t.Warm("s", TimeSpan.FromMinutes(5)));
    }
}

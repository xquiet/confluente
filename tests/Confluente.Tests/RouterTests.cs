// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class RouterTests
{
    private static AppConfig Config() => new()
    {
        Models = new List<ModelDef>
        {
            new() { Id = "deepseek-chat", Provider = "deepseek", Context = 128000, CostIn = 0.28, CostOut = 0.42, Caps = new() { "tool-use:basic", "coding", "speed:fast" } },
            new() { Id = "glm-5.2", Provider = "zai", Context = 1000000, CostIn = 0.50, CostOut = 2.00, Caps = new() { "tool-use:reliable", "thinking", "coding", "speed:fast" } },
            new() { Id = "kimi-k2.5", Provider = "kimi", Context = 256000, CostIn = 0.60, CostOut = 2.50, Caps = new() { "tool-use:reliable", "coding", "speed:fast" } }
        },
        Providers = new()
        {
            ["deepseek"] = new ProviderDef { ApiBase = "https://api.deepseek.com", Wire = "openai", KeyEnv = "DEEPSEEK_API_KEY" },
            ["zai"] = new ProviderDef { ApiBase = "https://api.z.ai/api/anthropic", Wire = "anthropic", KeyEnv = "ZAI_API_KEY" },
            ["kimi"] = new ProviderDef { ApiBase = "https://api.moonshot.ai/v1", Wire = "openai", KeyEnv = "KIMI_API_KEY" }
        }
    };

    private static PriceStore Prices(AppConfig cfg) => PriceStore.Load(Path.GetTempPath(), cfg.Models, 7);

    private static AnthropicRequest Req(string model = "auto", int maxTokens = 64) => new()
    {
        Model = model,
        MaxTokens = maxTokens,
        Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
    };

    private static List<AnthropicTool> Tools(int n) => Enumerable.Range(0, n).Select(i => new AnthropicTool
    {
        Name = $"t{i}",
        InputSchema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}}}").RootElement.Clone()
    }).ToList();

    private static AnthropicTool ComplexTool() => new()
    {
        Name = "t",
        InputSchema = JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"object\",\"properties\":{\"y\":{\"type\":\"string\"}}}}}")
            .RootElement.Clone()
    };

    [Fact]
    public void NoTools_RoutesCheapestCapable()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal("cheapest", r.Reason);
    }

    [Fact]
    public void ThreeTools_RequiresReliable_ExcludesBasicOnly()
    {
        var cfg = Config();
        var req = Req();
        req.Tools = Tools(3);
        var r = Router.Route(req, cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id); // cheapest among reliable-tier
    }

    [Fact]
    public void ComplexNestedSchema_RequiresReliable()
    {
        var cfg = Config();
        var req = Req();
        req.Tools = new List<AnthropicTool> { ComplexTool() };
        var r = Router.Route(req, cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id);
    }

    [Fact]
    public void ThinkingParam_OnlyRoutesToThinkingCapable()
    {
        var cfg = Config();
        var req = Req();
        req.Thinking = JsonDocument.Parse("{\"type\":\"adaptive\"}").RootElement.Clone();
        var r = Router.Route(req, cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id); // only model with the thinking cap
    }

    [Fact]
    public void ContextOverflow_ExcludesSmallContextModels()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 200_000, out _);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id); // deepseek (128K) doesn't fit, glm cheapest of the rest
    }

    [Fact]
    public void ImageBlock_NoVisionModel_NoCandidate()
    {
        var cfg = Config();
        var req = Req();
        req.Messages[0].Content = JsonDocument.Parse(
            "[{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"AA==\"}}]")
            .RootElement.Clone();
        var r = Router.Route(req, cfg, Prices(cfg), null, 1000, out var diag);
        Assert.Null(r);
        Assert.Contains("vision", diag);
    }

    [Fact]
    public void ConcreteId_ForcesModel()
    {
        var cfg = Config();
        var r = Router.Route(Req(model: "kimi-k2.5"), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("kimi-k2.5", r!.Model.Id);
        Assert.Equal("forced", r.Reason);
    }

    [Fact]
    public void Pin_ForcesModel()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), "deepseek-chat", 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal("forced", r.Reason);
    }

    [Fact]
    public void UnknownPin_NoCandidate()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), "no-such-model", 1000, out var diag);
        Assert.Null(r);
        Assert.Contains("pin", diag);
    }

    [Fact]
    public void DisabledModel_ExcludedFromAuto_ExplicitPinStillRoutes()
    {
        var cfg = Config();
        cfg.Models.Add(new ModelDef { Id = "qwen3.8-flash", Provider = "qwen", Context = 1000000, CostIn = 0.01, CostOut = 0.02, Caps = new() { "tool-use:basic" }, Disabled = true });
        cfg.Providers["qwen"] = new ProviderDef { ApiBase = "https://dashscope-intl.aliyuncs.com/apps/anthropic", Wire = "anthropic", KeyEnv = "DASHSCOPE_API_KEY" };

        // Cheapest but disabled: auto must skip it.
        var auto = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(auto);
        Assert.NotEqual("qwen3.8-flash", auto!.Model.Id);

        // Explicit pin still reaches a disabled model.
        var pin = Router.Route(Req(model: "qwen3.8-flash"), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(pin);
        Assert.Equal("qwen3.8-flash", pin!.Model.Id);
    }

    [Fact]
    public void QualityWeight_DividesCostScore()
    {
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                // Same price, higher quality: wins despite equal raw cost.
                new() { Id = "pref", Provider = "zai", Context = 128000, CostIn = 0.30, CostOut = 1.00, Quality = 10 },
                new() { Id = "plain", Provider = "kimi", Context = 128000, CostIn = 0.30, CostOut = 1.00 }
            },
            Providers = new()
            {
                ["zai"] = new ProviderDef { ApiBase = "https://api.z.ai/api/anthropic", KeyEnv = "ZAI_API_KEY" },
                ["kimi"] = new ProviderDef { ApiBase = "https://api.moonshot.ai/v1", KeyEnv = "KIMI_API_KEY" }
            }
        };
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("pref", r!.Model.Id);
        // Ledger cost stays the real dollar estimate, not the adjusted score.
        Assert.Equal(0.30 * 1000 / 1_000_000 + 1.00 * 64 / 1_000_000, r.Cost);
    }

    [Fact]
    public void QualityWeight_OffPeakBeatsCheapFlat_PeakLosesToIt()
    {
        // The deepseek-vs-qwen shape: deepseek off-peak (0.22) with quality 10
        // scores 0.022 and beats flat (0.03); at peak (0.44) it scores 0.044
        // and loses.
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                new()
                {
                    Id = "ds", Provider = "deepseek", Context = 1000000, Quality = 10,
                    Prices = new PriceDef
                    {
                        CostIn = 0.44, CostOut = 1.32, OffPeakIn = 0.22, OffPeakOut = 0.66,
                        PeakWindowsUtc = new() { new PeakWindowDef { Start = 1, End = 4 } }
                    }
                },
                new() { Id = "flat", Provider = "qwen", Context = 1000000, CostIn = 0.03, CostOut = 0.13 }
            },
            Providers = new()
            {
                ["deepseek"] = new ProviderDef { ApiBase = "https://api.deepseek.com", KeyEnv = "DEEPSEEK_API_KEY" },
                ["qwen"] = new ProviderDef { ApiBase = "https://dashscope-intl.aliyuncs.com/apps/anthropic", KeyEnv = "DASHSCOPE_API_KEY" }
            }
        };
        var prices = Prices(cfg);

        // Off-peak: ds scores 0.022 < flat 0.03.
        var r1 = Router.Route(Req(), cfg, prices, null, 1000, out _, new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(r1);
        Assert.Equal("ds", r1!.Model.Id);

        // Peak: ds scores 0.044 > flat 0.03.
        var r2 = Router.Route(Req(), cfg, prices, null, 1000, out _, new DateTime(2026, 8, 24, 2, 30, 0, DateTimeKind.Utc));
        Assert.NotNull(r2);
        Assert.Equal("flat", r2!.Model.Id);
    }

    [Fact]
    public void PeakOffPeak_FlipsCheapest()
    {
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                new()
                {
                    Id = "ds",
                    Provider = "deepseek",
                    Context = 128000,
                    Prices = new PriceDef
                    {
                        CostIn = 0.44,
                        CostOut = 1.32,
                        OffPeakIn = 0.22,
                        OffPeakOut = 0.66,
                        PeakWindowsUtc = new() { new PeakWindowDef { Start = 1, End = 4 } }
                    }
                },
                new() { Id = "flat", Provider = "zai", Context = 128000, CostIn = 0.30, CostOut = 1.00 }
            },
            Providers = new()
            {
                ["deepseek"] = new ProviderDef { ApiBase = "https://api.deepseek.com", KeyEnv = "DEEPSEEK_API_KEY" },
                ["zai"] = new ProviderDef { ApiBase = "https://api.z.ai/api/anthropic", KeyEnv = "ZAI_API_KEY" }
            }
        };
        var prices = Prices(cfg);

        // Wed 2026-08-26 12:00 UTC: off-peak → ds (0.22/0.66) beats flat (0.30/1.00)
        var r1 = Router.Route(Req(), cfg, prices, null, 1000, out _, new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(r1);
        Assert.Equal("ds", r1!.Model.Id);
        Assert.Equal("off-peak", r1.PriceTier);

        // Mon 2026-08-24 02:30 UTC: peak → ds (0.44/1.32) loses to flat (0.30/1.00)
        var r2 = Router.Route(Req(), cfg, prices, null, 1000, out _, new DateTime(2026, 8, 24, 2, 30, 0, DateTimeKind.Utc));
        Assert.NotNull(r2);
        Assert.Equal("flat", r2!.Model.Id);
        Assert.Equal("flat", r2.PriceTier);
    }

    [Fact]
    public void ExcludedProvider_RoutesToNextCheapest()
    {
        var cfg = Config();
        // deepseek is cheapest with no tools — excluding its provider must
        // re-rank among the survivors and pick the next one
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _,
            excludeProviders: new HashSet<string> { "deepseek" });
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id);
    }

    [Fact]
    public void AllProvidersExcluded_NoRoute()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out var diag,
            excludeProviders: new HashSet<string> { "deepseek", "zai", "kimi" });
        Assert.Null(r);
        Assert.Contains("no model satisfies", diag);
    }

    [Fact]
    public void ExcludedProvider_ExplicitPinStillRoutes()
    {
        var cfg = Config();
        // a forced model is the user's decision: provider exclusion never
        // applies to it, only to the two-driver candidate filter
        var r = Router.Route(Req(model: "deepseek-chat"), cfg, Prices(cfg), null, 1000, out _,
            excludeProviders: new HashSet<string> { "deepseek" });
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
    }

    [Fact]
    public void ForcedFallsBack_ConcreteModel_ExcludedProvider_RoutesNextCheapest()
    {
        var cfg = Config();
        // failover re-route: the pinned model's provider is out of credits —
        // the ranked path takes over and the ledger records forced-failover
        var r = Router.Route(Req(model: "deepseek-chat"), cfg, Prices(cfg), null, 1000, out _,
            excludeProviders: new HashSet<string> { "deepseek" }, forcedFallsBack: true);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id);
        Assert.Equal("forced-failover", r.Reason);
    }

    [Fact]
    public void ForcedFallsBack_ExcludedPin_RoutesNextCheapest()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), "kimi-k2.5", 1000, out _,
            excludeProviders: new HashSet<string> { "kimi" }, forcedFallsBack: true);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal("forced-failover", r.Reason);
    }

    [Fact]
    public void ForcedFallsBack_NotExcluded_StillForced()
    {
        var cfg = Config();
        // exhaustion benched another provider — the forced route is untouched
        var r = Router.Route(Req(model: "deepseek-chat"), cfg, Prices(cfg), null, 1000, out _,
            excludeProviders: new HashSet<string> { "zai" }, forcedFallsBack: true);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal("forced", r.Reason);
    }

    [Fact]
    public void ForcedFallsBack_ExcludedModelId_RoutesNextCheapest()
    {
        var cfg = Config();
        // per-model 429 quarantine also breaks a forced pick on re-route
        var r = Router.Route(Req(model: "deepseek-chat"), cfg, Prices(cfg), null, 1000, out _,
            exclude: new HashSet<string> { "deepseek-chat" }, forcedFallsBack: true);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id);
        Assert.Equal("forced-failover", r.Reason);
    }

    // ---- D1: the route carries the rates so the ledger can price real usage ----

    [Fact]
    public void RouteCarriesTheRatesItPricedWith()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal(0.28, r.RateCostIn);
        Assert.Equal(0.42, r.RateCostOut);
        // and Cost is those rates applied to the estimate (prompt + max_tokens)
        Assert.Equal(Pricing.Cost(0.28, 0.42, 1000, 64), r.Cost, 12);
    }

    [Fact]
    public void ForcedRouteAlsoCarriesRates()
    {
        var cfg = Config();
        var r = Router.Route(Req(model: "kimi-k2.5"), cfg, Prices(cfg), null, 1000, out _);
        Assert.NotNull(r);
        Assert.Equal("forced", r!.Reason);
        Assert.Equal(0.60, r.RateCostIn);
        Assert.Equal(2.50, r.RateCostOut);
    }

    [Fact]
    public void RatesFollowThePeakOffPeakTier()
    {
        // cost_actual must price at the same tier the routing decision used,
        // so the rates travel with the route rather than being re-read later
        // at a possibly different clock reading.
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                new()
                {
                    Id = "ds", Provider = "deepseek", Context = 1000000,
                    Prices = new PriceDef
                    {
                        CostIn = 0.44, CostOut = 1.32, OffPeakIn = 0.22, OffPeakOut = 0.66,
                        PeakWindowsUtc = new() { new PeakWindowDef { Start = 1, End = 4 } }
                    }
                }
            },
            Providers = new() { ["deepseek"] = new ProviderDef { ApiBase = "https://api.deepseek.com", KeyEnv = "DEEPSEEK_API_KEY" } }
        };
        var prices = Prices(cfg);

        var peak = Router.Route(Req(), cfg, prices, null, 1000, out _, new DateTime(2026, 8, 24, 2, 30, 0, DateTimeKind.Utc));
        Assert.NotNull(peak);
        Assert.Equal("peak", peak!.PriceTier);
        Assert.Equal(0.44, peak.RateCostIn);
        Assert.Equal(1.32, peak.RateCostOut);

        var off = Router.Route(Req(), cfg, prices, null, 1000, out _, new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(off);
        Assert.Equal("off-peak", off!.PriceTier);
        Assert.Equal(0.22, off.RateCostIn);
        Assert.Equal(0.66, off.RateCostOut);
    }

    [Fact]
    public void AutoEligibleFalse_ZeroPriceLocalModel_NeverWinsAuto_ButForcedPinStillRoutes()
    {
        // A local model seeded at $0/$0 would win the cost-ranked driver on
        // every single request unless it opts out — auto_eligible: false is
        // that opt-out. An explicit pin still reaches it on the first
        // attempt; forcedFallsBack (a failover re-route) still excludes it.
        var cfg = Config();
        cfg.Models.Add(new ModelDef
        {
            Id = "ollama-qwen3", Provider = "ollama", Context = 40000,
            Prices = new PriceDef { CostIn = 0.0, CostOut = 0.0 },
            AutoEligible = false
        });
        cfg.Providers["ollama"] = new ProviderDef { ApiBase = "http://localhost:11434", Wire = "anthropic", Auth = "none" };
        var prices = Prices(cfg);

        var auto = Router.Route(Req(), cfg, prices, null, 1000, out _);
        Assert.NotNull(auto);
        Assert.NotEqual("ollama-qwen3", auto!.Model.Id); // never the free auto pick

        var pinned = Router.Route(Req("ollama-qwen3"), cfg, prices, null, 1000, out _);
        Assert.NotNull(pinned);
        Assert.Equal("ollama-qwen3", pinned!.Model.Id);
        Assert.Equal("forced", pinned.Reason);

        var failoverExcluded = Router.Route(Req("ollama-qwen3"), cfg, prices, null, 1000, out _,
            exclude: new HashSet<string> { "ollama-qwen3" }, forcedFallsBack: true);
        Assert.NotNull(failoverExcluded);
        Assert.NotEqual("ollama-qwen3", failoverExcluded!.Model.Id);
        Assert.Equal("forced-failover", failoverExcluded.Reason);
    }
}

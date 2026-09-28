// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class RouterSubscriptionTests
{
    private static AppConfig Config() => new()
    {
        Models = new List<ModelDef>
        {
            new() { Id = "claude-opus-5", Provider = "anthropic", Context = 1000000,
                Subscription = true, CostIn = 5.00, CostOut = 25.00,
                Caps = new() { "tool-use:reliable", "thinking" } },
            new() { Id = "claude-haiku-4-5", Provider = "anthropic", Context = 200000,
                Subscription = true, CostIn = 1.00, CostOut = 5.00,
                Caps = new() { "tool-use:basic", "thinking", "speed:fast" } },
            new() { Id = "deepseek-chat", Provider = "deepseek", Context = 128000,
                CostIn = 0.28, CostOut = 0.42, Caps = new() { "tool-use:basic", "coding" } },
            new() { Id = "glm-5.2", Provider = "zai", Context = 1000000,
                CostIn = 0.50, CostOut = 2.00, Caps = new() { "tool-use:reliable", "thinking" } }
        },
        Providers = new()
        {
            ["anthropic"] = new ProviderDef { ApiBase = "https://api.anthropic.com", Wire = "anthropic", Auth = "passthrough", KeyEnv = "ANTHROPIC_API_KEY" },
            ["deepseek"] = new ProviderDef { ApiBase = "https://api.deepseek.com", Wire = "openai", KeyEnv = "DEEPSEEK_API_KEY" },
            ["zai"] = new ProviderDef { ApiBase = "https://api.z.ai/api/anthropic", Wire = "anthropic", KeyEnv = "ZAI_API_KEY" }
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

    [Fact]
    public void ZeroCost_SubscriptionCandidateWinsCheapest()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _, subscriptionZeroCost: true);
        Assert.NotNull(r);
        // both subscription models cost 0; the bigger context breaks the tie
        Assert.Equal("claude-opus-5", r!.Model.Id);
        Assert.Equal("cheapest", r.Reason);
        Assert.Equal("subscription", r.Billing);
        Assert.Equal(0.0, r.Cost);
    }

    [Fact]
    public void ZeroCostOff_SubscriptionPricedNormally()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _, subscriptionZeroCost: false);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal("usage", r.Billing);
    }

    [Fact]
    public void Classifier_SkipsZeroCostByDefault()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _,
            classifier: true, subscriptionZeroCost: true);
        Assert.NotNull(r);
        // reliable tier is forced for classifiers; haiku (basic) and
        // deepseek (basic) are out, opus/glm carry it — but priced: the
        // default skips the subscription for classifiers, so the cheaper
        // priced reliable model wins.
        Assert.Equal("glm-5.2", r!.Model.Id);
        Assert.Equal("usage", r.Billing);
        Assert.True(r.Cost > 0);
    }

    [Fact]
    public void Classifier_OptIn_UsesZeroCost()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _,
            classifier: true, subscriptionZeroCost: true, classifierSkipSubscription: false);
        Assert.NotNull(r);
        Assert.Equal("claude-opus-5", r!.Model.Id);
        Assert.Equal("subscription", r.Billing);
        Assert.Equal(0.0, r.Cost);
    }

    [Fact]
    public void Exclude_QuarantinedModel_NextCandidateWins()
    {
        var cfg = Config();
        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _,
            subscriptionZeroCost: true, exclude: new HashSet<string> { "claude-opus-5" });
        Assert.NotNull(r);
        Assert.Equal("claude-haiku-4-5", r!.Model.Id);
        Assert.Equal("subscription", r.Billing);
    }

    [Fact]
    public void Failover_ExcludingFailedModel_KeepsRequiredCaps()
    {
        var cfg = Config();
        var req = Req();
        req.Tools = Tools(3); // reliable tier required
        var r = Router.Route(req, cfg, Prices(cfg), null, 1000, out _,
            subscriptionZeroCost: true, exclude: new HashSet<string> { "claude-opus-5" });
        Assert.NotNull(r);
        // the failover candidate must still carry tool-use:reliable
        Assert.Equal("glm-5.2", r!.Model.Id);
        Assert.Contains("tool-use:reliable", r.Model.Caps);
        Assert.Equal("usage", r.Billing);
    }

    [Fact]
    public void ForcedSubscription_BillsSubscription()
    {
        var cfg = Config();
        var r = Router.Route(Req("claude-haiku-4-5"), cfg, Prices(cfg), null, 1000, out _,
            subscriptionZeroCost: true);
        Assert.NotNull(r);
        Assert.Equal("claude-haiku-4-5", r!.Model.Id);
        Assert.Equal("forced", r.Reason);
        Assert.Equal("subscription", r.Billing);
        Assert.Equal(0.0, r.Cost);
    }

    [Fact]
    public void ZeroCostTie_FreeLocalBeatsSubscription_SoQuotaIsKept()
    {
        // A $0 local model and a zero-cost subscription model tie at score 0.
        // The subscription is quota-bound, the local model is not: the tie
        // goes to the local model even though opus has the bigger context.
        var cfg = Config();
        cfg.Models.Add(new ModelDef
        {
            Id = "ollama-coder", Provider = "ollama", Context = 8192,
            Prices = new PriceDef { CostIn = 0.0, CostOut = 0.0 }
        });
        cfg.Providers["ollama"] = new ProviderDef { ApiBase = "http://localhost:11434", Wire = "anthropic", Auth = "none" };

        var r = Router.Route(Req(), cfg, Prices(cfg), null, 1000, out _, subscriptionZeroCost: true);
        Assert.NotNull(r);
        Assert.Equal("ollama-coder", r!.Model.Id);
        Assert.Equal("usage", r.Billing);

        // When the local model does not qualify (no thinking cap here), the
        // subscription model still wins over every priced candidate.
        var thinking = Req();
        thinking.Thinking = JsonSerializer.SerializeToElement(new { type = "adaptive" });
        var s = Router.Route(thinking, cfg, Prices(cfg), null, 1000, out _, subscriptionZeroCost: true);
        Assert.NotNull(s);
        Assert.Equal("claude-opus-5", s!.Model.Id);
        Assert.Equal("subscription", s.Billing);
    }

    [Fact]
    public void ForcedPayPerToken_StillBillsUsage()
    {
        var cfg = Config();
        var r = Router.Route(Req("deepseek-chat"), cfg, Prices(cfg), null, 1000, out _,
            subscriptionZeroCost: true);
        Assert.NotNull(r);
        Assert.Equal("usage", r!.Billing);
        Assert.True(r.Cost > 0);
    }
}

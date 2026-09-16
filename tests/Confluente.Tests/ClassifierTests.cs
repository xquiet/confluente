// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class ClassifierTests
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

    private static AnthropicRequest ClassifierReq(string model = "auto") => new()
    {
        Model = model,
        MaxTokens = 2048,
        QuerySource = "auto_mode",
        StopSequences = new() { "</severity>" },
        Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("<action>") } }
    };

    // Classifier requests without a pinned model must land on the reliable
    // tool-use tier even though they carry no tools — cheap speed-tier models
    // mangle the verdict-tag format.
    [Fact]
    public void Classifier_Auto_RequiresReliableTier()
    {
        var cfg = Config();
        var r = Router.Route(ClassifierReq(), cfg, Prices(cfg), null, 1000, out _, classifier: true);
        Assert.NotNull(r);
        Assert.Equal("glm-5.2", r!.Model.Id); // cheapest among reliable-tier
        Assert.True(r.Classifier);
    }

    // A concrete classifier model (the main conversation model on third-party
    // sessions) is a forced route — no capability floor overrides it.
    [Fact]
    public void Classifier_ConcreteModel_ForcedRoute()
    {
        var cfg = Config();
        var r = Router.Route(ClassifierReq("deepseek-chat"), cfg, Prices(cfg), null, 1000, out _, classifier: true);
        Assert.NotNull(r);
        Assert.Equal("deepseek-chat", r!.Model.Id);
        Assert.Equal("forced", r.Reason);
    }

    // Severity mode: exactly one severity match in the backend text is
    // re-emitted clean (leading space, closing tag, noise dropped).
    [Fact]
    public void CleanVerdict_Severity_ExtractsSingleValue()
    {
        var req = ClassifierReq();
        Assert.Equal(" <severity>5</severity>", ClassifierGuard.CleanVerdict("<thinking>x</thinking>\n<severity>5", req));
        Assert.Equal(" <severity>10</severity>", ClassifierGuard.CleanVerdict("noise <severity>10</severity> tail", req));
        Assert.Equal(" <severity>3.5</severity>", ClassifierGuard.CleanVerdict("<severity>3.5</severity>", req));
    }

    // Severity mode with no/multiple distinct values fails closed with 90.
    [Fact]
    public void CleanVerdict_Severity_FailsClosed()
    {
        var req = ClassifierReq();
        Assert.Equal(" <severity>90</severity>", ClassifierGuard.CleanVerdict("plain text, no tag", req));
        Assert.Equal(" <severity>90</severity>", ClassifierGuard.CleanVerdict("<severity>5</severity> <severity>30</severity>", req));
        Assert.Equal(" <severity>90</severity>", ClassifierGuard.CleanVerdict("<severity>no</severity>", req));
    }

    // Block mode: block verdicts pass through (even with a missing closing
    // tag — qwen/kimi emit "<block>no" and stop), tags inside <thinking> are
    // invisible (the client's parser strips them the same way), anything
    // else — including a lone severity tag — fails closed with a deny.
    // Third-party sites parse BOTH stages with the block parser, so a
    // severity-only verdict is as unparseable as noise.
    [Fact]
    public void CleanVerdict_Block_Formats()
    {
        var req = new AnthropicRequest { StopSequences = new() { "</block>" } };
        Assert.Equal(" <block>no</block>", ClassifierGuard.CleanVerdict("<block>no</block>", req));
        Assert.Equal(" <block>no</block>", ClassifierGuard.CleanVerdict("<block>no", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("x <block>yes</block>\n<category>Destructive</category>", req));
        Assert.Equal(" <block>no</block>", ClassifierGuard.CleanVerdict("<thinking>must deny\n<block>yes</block></thinking><block>no</block>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("<severity>7</severity>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("garbage", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("<block>no</block> <block>yes</block>", req));
    }

    // Stage 2 carries no stop_sequences — still block mode on third-party
    // sessions, so the same rules apply.
    [Fact]
    public void CleanVerdict_NoStopSequences_BlockMode()
    {
        var req = new AnthropicRequest();
        Assert.Equal(" <block>no</block>", ClassifierGuard.CleanVerdict("<block>no</block>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("<severity>4</severity>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("unparseable", req));
    }

    // ---- thinking policy (PrepareClassifierRequest) ----

    private static AnthropicRequest ThinkingReq(bool? enabled, int maxTokens = 64)
    {
        var req = new AnthropicRequest
        {
            MaxTokens = maxTokens,
            QuerySource = "auto_mode",
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("<action>") } }
        };
        if (enabled is bool e)
            req.Thinking = e
                ? JsonSerializer.SerializeToElement(new { type = "enabled", budget_tokens = 4096 })
                : JsonSerializer.SerializeToElement(new { type = "disabled" });
        return req;
    }

    private static ModelDef AlwaysOn() => new() { Id = "glm-5.3-flash", Provider = "zai", Thinking = "always_on" };
    private static ModelDef RequiresOn() => new() { Id = "kimi-k2.7-code", Provider = "kimi", Thinking = "requires_on" };
    private static ModelDef Flexible() => new() { Id = "kimi-k3", Provider = "kimi", Thinking = "flexible" };

    // always_on models reject the client's thinking:disabled (Z.ai error
    // 1210) — it must be replaced by an enabled budget and max_tokens raised
    // above it (stage 1's 64 ends the stream mid-think otherwise).
    [Fact]
    public void PrepareClassifier_AlwaysOn_OverridesDisabled_AndRaisesMaxTokens()
    {
        var req = ThinkingReq(enabled: false);
        var prepared = ClassifierGuard.PrepareClassifierRequest(req, AlwaysOn(), "anthropic");
        Assert.Equal("enabled", prepared.Thinking!.Value.GetProperty("type").GetString());
        Assert.Equal(ClassifierGuard.ClassifierThinkingBudget, prepared.Thinking.Value.GetProperty("budget_tokens").GetInt32());
        Assert.Equal(ClassifierGuard.ClassifierThinkingBudget + ClassifierGuard.ClassifierVerdictHeadroom, prepared.MaxTokens);
    }

    // requires_on gets the same treatment (kimi k2.7/k2.6: disabled → 400).
    [Fact]
    public void PrepareClassifier_RequiresOn_OverridesDisabled()
    {
        var req = ThinkingReq(enabled: false);
        var prepared = ClassifierGuard.PrepareClassifierRequest(req, RequiresOn(), "anthropic");
        Assert.Equal("enabled", prepared.Thinking!.Value.GetProperty("type").GetString());
    }

    // An explicitly-enabled request keeps its own budget — only max_tokens
    // is corrected when the budget would overflow it.
    [Fact]
    public void PrepareClassifier_AlwaysOn_RespectsExplicitEnabledBudget()
    {
        var req = ThinkingReq(enabled: true, maxTokens: 64);
        var prepared = ClassifierGuard.PrepareClassifierRequest(req, AlwaysOn(), "anthropic");
        Assert.Equal(4096, prepared.Thinking!.Value.GetProperty("budget_tokens").GetInt32());
        Assert.Equal(4096 + ClassifierGuard.ClassifierVerdictHeadroom, prepared.MaxTokens);
    }

    [Fact]
    public void PrepareClassifier_AlwaysOn_Stage2MaxTokensUntouched()
    {
        var req = ThinkingReq(enabled: false, maxTokens: 8192);
        var prepared = ClassifierGuard.PrepareClassifierRequest(req, AlwaysOn(), "anthropic");
        Assert.Equal(8192, prepared.MaxTokens);
    }

    // flexible models and the openai wire pass through untouched.
    [Fact]
    public void PrepareClassifier_FlexibleOrOpenAiWire_Untouched()
    {
        var flex = ThinkingReq(enabled: false);
        ClassifierGuard.PrepareClassifierRequest(flex, Flexible(), "anthropic");
        Assert.Equal("disabled", flex.Thinking!.Value.GetProperty("type").GetString());
        Assert.Equal(64, flex.MaxTokens);

        var openai = ThinkingReq(enabled: false);
        ClassifierGuard.PrepareClassifierRequest(openai, AlwaysOn(), "openai");
        Assert.Equal("disabled", openai.Thinking!.Value.GetProperty("type").GetString());
        Assert.Equal(64, openai.MaxTokens);
    }

    // C4: the caller's request must survive for a failover re-route — a
    // re-route re-derives capabilities from the original, so mutating it in
    // place would add a phantom "thinking" tag and a raised max_tokens.
    [Fact]
    public void PrepareClassifier_DoesNotMutateTheCallerRequest()
    {
        var req = ThinkingReq(enabled: false, maxTokens: 64);
        _ = ClassifierGuard.PrepareClassifierRequest(req, AlwaysOn(), "anthropic");
        Assert.Equal("disabled", req.Thinking!.Value.GetProperty("type").GetString());
        Assert.Equal(64, req.MaxTokens);
    }
}

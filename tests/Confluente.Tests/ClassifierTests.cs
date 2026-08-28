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

    // Block mode: block verdicts pass through, a lone severity verdict is
    // accepted, anything else fails closed with a deny.
    [Fact]
    public void CleanVerdict_Block_Formats()
    {
        var req = new AnthropicRequest { StopSequences = new() { "</block>" } };
        Assert.Equal(" <block>no</block>", ClassifierGuard.CleanVerdict("<block>no</block>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("x <block>yes</block>\n<category>Destructive</category>", req));
        Assert.Equal(" <severity>7</severity>", ClassifierGuard.CleanVerdict("<severity>7</severity>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("garbage", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("<block>no</block> <block>yes</block>", req));
    }

    // Stage 2 carries no stop_sequences: either format is accepted.
    [Fact]
    public void CleanVerdict_NoStopSequences_EitherFormat()
    {
        var req = new AnthropicRequest();
        Assert.Equal(" <block>no</block>", ClassifierGuard.CleanVerdict("<block>no</block>", req));
        Assert.Equal(" <severity>4</severity>", ClassifierGuard.CleanVerdict("<severity>4</severity>", req));
        Assert.Equal(" <block>yes</block>", ClassifierGuard.CleanVerdict("unparseable", req));
    }
}

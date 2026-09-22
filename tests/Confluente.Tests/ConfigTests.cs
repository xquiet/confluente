// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class ConfigTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private const string GatewayYaml = "token: test-token-not-default\n";

    private static void Write(string dir, string gateway, string providers, string models)
    {
        File.WriteAllText(Path.Combine(dir, "gateway.yaml"), gateway);
        File.WriteAllText(Path.Combine(dir, "providers.yaml"), providers);
        File.WriteAllText(Path.Combine(dir, "models.yaml"), models);
    }

    [Fact]
    public void ProviderDef_AuthNoneAndNewFlags_Parse()
    {
        var dir = TempDir();
        Write(dir, GatewayYaml,
            "ollama:\n" +
            "  api_base: http://localhost:11434\n" +
            "  wire: anthropic\n" +
            "  auth: none\n" +
            "  anthropic_headers: false\n" +
            "  strip_tool_choice: true\n" +
            "  strip_metadata: true\n" +
            "  strip_cache_control: true\n" +
            "  synthesize_signatures: true\n",
            "[]\n");

        var cfg = ConfigLoader.Load(dir);
        var p = cfg.Providers["ollama"];
        Assert.Equal("none", p.Auth);
        Assert.False(p.AnthropicHeaders);
        Assert.True(p.StripToolChoice);
        Assert.True(p.StripMetadata);
        Assert.True(p.StripCacheControl);
        Assert.True(p.SynthesizeSignatures);
    }

    [Fact]
    public void ProviderDef_NewFlags_DefaultToBackwardCompatibleValues()
    {
        var dir = TempDir();
        Write(dir, GatewayYaml,
            "anthropic:\n" +
            "  api_base: https://api.anthropic.com\n" +
            "  wire: anthropic\n" +
            "  auth: passthrough\n",
            "[]\n");

        var cfg = ConfigLoader.Load(dir);
        var p = cfg.Providers["anthropic"];
        Assert.True(p.AnthropicHeaders);   // still replayed by default
        Assert.False(p.StripToolChoice);
        Assert.False(p.StripMetadata);
        Assert.False(p.StripCacheControl);
        Assert.False(p.SynthesizeSignatures);
    }

    [Fact]
    public void ModelDef_UpstreamAndZeroPricesAndAutoEligible_Parse()
    {
        var dir = TempDir();
        Write(dir, GatewayYaml,
            "ollama:\n" +
            "  api_base: http://localhost:11434\n" +
            "  wire: anthropic\n" +
            "  auth: none\n",
            "- id: ollama-qwen3\n" +
            "  provider: ollama\n" +
            "  upstream: qwen3:8b\n" +
            "  context: 40960\n" +
            "  auto_eligible: false\n" +
            "  caps: [tool-use:basic, thinking]\n" +
            "  prices:\n" +
            "    cost_in: 0.0\n" +
            "    cost_out: 0.0\n");

        var cfg = ConfigLoader.Load(dir);
        var m = Assert.Single(cfg.Models);
        Assert.Equal("ollama-qwen3", m.Id);
        Assert.Equal("qwen3:8b", m.Upstream);
        Assert.Equal("ollama", m.Provider);
        Assert.False(m.AutoEligible);
        Assert.Equal(0.0, m.Prices!.CostIn);
        Assert.Equal(0.0, m.Prices.CostOut);
    }

    [Fact]
    public void ModelDef_AutoEligible_DefaultsTrue()
    {
        var dir = TempDir();
        Write(dir, GatewayYaml,
            "deepseek:\n  api_base: https://api.deepseek.com\n  wire: openai\n  key_env: DEEPSEEK_API_KEY\n",
            "- id: deepseek-chat\n  provider: deepseek\n");

        var cfg = ConfigLoader.Load(dir);
        Assert.True(Assert.Single(cfg.Models).AutoEligible);
    }
}

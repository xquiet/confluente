// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class LocalUpstreamProbeTests
{
    /// <summary>
    /// Tests that Select only returns providers with auth="none" and at least one enabled model.
    /// </summary>
    [Fact]
    public void SelectsOnlyAuthNoneProvidersWithEnabledModels()
    {
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                new() { Id = "local-a", Provider = "colibri", Context = 32768 },
                new() { Id = "cloud", Provider = "zai", Context = 128000 }
            },
            Providers = new()
            {
                ["colibri"] = new ProviderDef { ApiBase = "http://127.0.0.1:8000/", Auth = "none" },
                ["zai"] = new ProviderDef { ApiBase = "https://api.z.ai/api/anthropic", Auth = "key", KeyEnv = "ZAI_API_KEY" }
            }
        };
        var got = LocalUpstreamProbe.Select(cfg);
        Assert.Single(got);
        Assert.Equal("colibri", got[0].Provider);
        Assert.Equal("http://127.0.0.1:8000", got[0].ApiBase); // trailing slash trimmed
    }

    /// <summary>
    /// Tests that Select skips providers whose only model is disabled.
    /// </summary>
    [Fact]
    public void SkipsProviderWhoseOnlyModelIsDisabled()
    {
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                new() { Id = "ollama-coder", Provider = "ollama", Context = 8192, Disabled = true }
            },
            Providers = new()
            {
                ["ollama"] = new ProviderDef { ApiBase = "http://localhost:11434", Auth = "none" }
            }
        };
        Assert.Empty(LocalUpstreamProbe.Select(cfg));
    }

    /// <summary>
    /// Tests that Select orders results by provider name.
    /// </summary>
    [Fact]
    public void OrdersByProviderName()
    {
        var cfg = new AppConfig
        {
            Models = new List<ModelDef>
            {
                new() { Id = "m1", Provider = "ollama", Context = 8192 },
                new() { Id = "m2", Provider = "colibri", Context = 8192 }
            },
            Providers = new()
            {
                ["ollama"] = new ProviderDef { ApiBase = "http://localhost:11434", Auth = "none" },
                ["colibri"] = new ProviderDef { ApiBase = "http://127.0.0.1:8000", Auth = "none" }
            }
        };
        var got = LocalUpstreamProbe.Select(cfg);
        Assert.Equal(2, got.Count);
        Assert.Equal("colibri", got[0].Provider);
        Assert.Equal("ollama", got[1].Provider);
    }
}
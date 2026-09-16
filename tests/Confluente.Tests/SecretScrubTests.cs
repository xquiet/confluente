// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class SecretScrubTests
{
    [Theory]
    [InlineData("Bearer sk-ant-oat01-abcdefghijklmnop", "Bearer sk-«redacted»")]
    [InlineData("{\"api_key\":\"sk-1234567890\"}", "{\"api_key\":\"sk-«redacted»\"}")]
    [InlineData("Authorization: sk-ant-api01-zzz", "Authorization: sk-«redacted»")]
    [InlineData("refresh sk-ant-ort01-rrrr", "refresh sk-«redacted»")]
    [InlineData("deepseek sk-abc.def_ghi-1234", "deepseek sk-«redacted»")]
    public void Scrub_RedactsTokenShapedSubstrings(string input, string expected)
    {
        Assert.Equal(expected, SecretScrub.Scrub(input));
    }

    [Theory]
    [InlineData("The model `qwen3.8` does not exist")]
    [InlineData("insufficient balance, please recharge")]
    [InlineData("")]
    [InlineData("sk-")]           // no body after the prefix — not a token
    [InlineData("sk-ab")]         // too short to be a real token
    public void Scrub_LeavesNonTokenTextUntouched(string input)
    {
        Assert.Equal(input, SecretScrub.Scrub(input));
    }

    [Fact]
    public void Scrub_NullBecomesEmpty()
    {
        Assert.Equal("", SecretScrub.Scrub(null!));
    }
}

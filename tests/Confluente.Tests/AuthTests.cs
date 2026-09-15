// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Confluente.Providers;
using Xunit;

namespace Confluente.Tests;

public class AuthTests
{
    [Theory]
    [InlineData("sk-ant-oat01-abc", true)]
    [InlineData("sk-ant-api01-abc", false)] // API key, not OAuth
    [InlineData("sk-ant-ort01-abc", false)] // refresh token, not access
    [InlineData("", false)]
    public void IsOAuthBearer_MatchesAccessTokenShapeOnly(string sent, bool expected)
    {
        Assert.Equal(expected, Auth.IsOAuthBearer(sent));
    }

    [Fact]
    public void Check_StaticMode_AcceptsOnlyGatewayToken()
    {
        Assert.True(Auth.Check("static", "gw-token", "gw-token"));
        Assert.False(Auth.Check("static", "gw-token", "sk-ant-oat01-abc"));
        Assert.False(Auth.Check("static", "gw-token", "other"));
    }

    [Fact]
    public void Check_StaticMode_IgnoresTokenHeader()
    {
        // static means the bearer itself is the token; a correct value in the
        // side header does not substitute for it.
        Assert.False(Auth.Check("static", "gw-token", "sk-ant-oat01-abc", "gw-token"));
    }

    [Fact]
    public void Check_SubscriptionMode_NeedsOAuthBearerAndTokenHeader()
    {
        Assert.True(Auth.Check("subscription", "gw-token", "sk-ant-oat01-abc", "gw-token"));
        Assert.False(Auth.Check("subscription", "gw-token", "gw-token", "gw-token"));  // not an OAuth bearer
        Assert.False(Auth.Check("subscription", "gw-token", "", "gw-token"));
    }

    [Fact]
    public void Check_BothMode_AcceptsEitherArrangement()
    {
        Assert.True(Auth.Check("both", "gw-token", "gw-token"));                        // static
        Assert.True(Auth.Check("both", "gw-token", "sk-ant-oat01-abc", "gw-token"));    // subscription
        Assert.False(Auth.Check("both", "gw-token", ""));
        Assert.False(Auth.Check("both", "gw-token", "sk-ant-api01-abc"));
    }

    [Fact]
    public void Check_UnknownMode_FallsBackToBoth()
    {
        Assert.True(Auth.Check("", "gw-token", "gw-token"));
        Assert.True(Auth.Check("nonsense", "gw-token", "sk-ant-oat01-abc", "gw-token"));
    }

    // ---- S1: the OAuth prefix is public and must never authenticate alone ----

    [Theory]
    [InlineData("subscription")]
    [InlineData("both")]
    [InlineData("")]          // unknown mode falls back to both
    public void Check_OAuthBearerAlone_IsRejected(string mode)
    {
        // The sk-ant-oat01- prefix is published documentation, not a secret:
        // without the gateway token in the side header it proves nothing.
        Assert.False(Auth.Check(mode, "gw-token", "sk-ant-oat01-abc"));
        Assert.False(Auth.Check(mode, "gw-token", "sk-ant-oat01-abc", ""));
        Assert.False(Auth.Check(mode, "gw-token", "sk-ant-oat01-abc", "wrong-token"));
    }

    [Theory]
    [InlineData("static")]
    [InlineData("subscription")]
    [InlineData("both")]
    public void Check_EmptyConfiguredToken_RejectsEverything(string mode)
    {
        // An empty token would otherwise authenticate a client sending nothing.
        Assert.False(Auth.Check(mode, "", ""));
        Assert.False(Auth.Check(mode, "", "anything"));
        Assert.False(Auth.Check(mode, "", "sk-ant-oat01-abc", ""));
    }

    [Fact]
    public void FixedTimeEquals_MatchesOrdinalEquality()
    {
        Assert.True(Auth.FixedTimeEquals("gw-token", "gw-token"));
        Assert.False(Auth.FixedTimeEquals("gw-token", "gw-tokeN"));
        Assert.False(Auth.FixedTimeEquals("gw-token", "gw-token-longer"));
        Assert.False(Auth.FixedTimeEquals("", "gw-token"));
        Assert.True(Auth.FixedTimeEquals("", ""));
        Assert.True(Auth.FixedTimeEquals("ünïcodé", "ünïcodé"));
    }

    [Fact]
    public void BetaHeaders_Merge_AppendsBothWhenMissing()
    {
        Assert.Equal(
            BetaHeaders.ClaudeCode + "," + BetaHeaders.OAuth,
            BetaHeaders.Merge(null));
        Assert.Equal(
            BetaHeaders.ClaudeCode + "," + BetaHeaders.OAuth,
            BetaHeaders.Merge(""));
    }

    [Fact]
    public void BetaHeaders_Merge_PreservesClientValues()
    {
        Assert.Equal(
            "fancy-beta-42," + BetaHeaders.ClaudeCode + "," + BetaHeaders.OAuth,
            BetaHeaders.Merge("fancy-beta-42"));
    }

    [Fact]
    public void BetaHeaders_Merge_NeverDuplicates()
    {
        Assert.Equal(
            BetaHeaders.ClaudeCode + "," + BetaHeaders.OAuth,
            BetaHeaders.Merge(BetaHeaders.ClaudeCode + "," + BetaHeaders.OAuth));
        // reversed order client input: kept as-is, missing one appended
        Assert.Equal(
            BetaHeaders.OAuth + "," + BetaHeaders.ClaudeCode,
            BetaHeaders.Merge(BetaHeaders.OAuth + "," + BetaHeaders.ClaudeCode));
    }

    [Fact]
    public void BetaHeaders_Merge_ToleratesSpacesAndEmpties()
    {
        Assert.Equal(
            "a," + BetaHeaders.ClaudeCode + "," + BetaHeaders.OAuth,
            BetaHeaders.Merge(" a , ,  "));
    }
}

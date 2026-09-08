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
    public void Check_SubscriptionMode_AcceptsOnlyOAuthBearer()
    {
        Assert.True(Auth.Check("subscription", "gw-token", "sk-ant-oat01-abc"));
        Assert.False(Auth.Check("subscription", "gw-token", "gw-token"));
        Assert.False(Auth.Check("subscription", "gw-token", ""));
    }

    [Fact]
    public void Check_BothMode_AcceptsEither()
    {
        Assert.True(Auth.Check("both", "gw-token", "gw-token"));
        Assert.True(Auth.Check("both", "gw-token", "sk-ant-oat01-abc"));
        Assert.False(Auth.Check("both", "gw-token", ""));
        Assert.False(Auth.Check("both", "gw-token", "sk-ant-api01-abc"));
    }

    [Fact]
    public void Check_UnknownMode_FallsBackToBoth()
    {
        Assert.True(Auth.Check("", "gw-token", "gw-token"));
        Assert.True(Auth.Check("nonsense", "gw-token", "sk-ant-oat01-abc"));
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

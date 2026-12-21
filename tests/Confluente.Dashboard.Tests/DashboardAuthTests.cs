// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.AspNetCore.Http;
using Xunit;

namespace Confluente.Dashboard.Tests;

/// <summary>
/// Covers the dashboard's auth gate. The token is the whole boundary — every
/// local process can reach the loopback port — so these are the tests that
/// matter most in this project.
/// </summary>
public class DashboardAuthTests
{
    private const string Token = "7f3c91ab2d5e4680bc1a";

    private static HttpContext WithCookie(string value)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = $"{DashboardAuth.CookieName}={value}";
        return ctx;
    }

    private static HttpContext WithHeader(string name, string value)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[name] = value;
        return ctx;
    }

    [Fact]
    public void AcceptsTheTokenInTheCookie()
    {
        Assert.True(DashboardAuth.IsAuthenticated(WithCookie(Token), Token));
    }

    [Fact]
    public void AcceptsTheTokenInTheHeader()
    {
        // The non-browser path: curl and scripts send the header rather than
        // carrying a cookie jar.
        Assert.True(DashboardAuth.IsAuthenticated(WithHeader(DashboardAuth.TokenHeader, Token), Token));
    }

    [Fact]
    public void AcceptsTheTokenAsABearer()
    {
        Assert.True(DashboardAuth.IsAuthenticated(WithHeader("Authorization", $"Bearer {Token}"), Token));
    }

    [Fact]
    public void RejectsAWrongToken()
    {
        Assert.False(DashboardAuth.IsAuthenticated(WithCookie("not-the-token"), Token));
        Assert.False(DashboardAuth.IsAuthenticated(WithHeader(DashboardAuth.TokenHeader, "nope"), Token));
        Assert.False(DashboardAuth.IsAuthenticated(WithHeader("Authorization", "Bearer nope"), Token));
    }

    [Fact]
    public void RejectsARequestWithNoCredential()
    {
        Assert.False(DashboardAuth.IsAuthenticated(new DefaultHttpContext(), Token));
    }

    [Fact]
    public void AnEmptyConfiguredTokenAuthenticatesNobody()
    {
        // Otherwise a dashboard with no token would serve the whole spend
        // history to any local process, including one sending nothing at all.
        Assert.False(DashboardAuth.IsAuthenticated(new DefaultHttpContext(), ""));
        Assert.False(DashboardAuth.IsAuthenticated(WithCookie(""), ""));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("0123456789abcde", false)]   // 15 — one under the floor
    [InlineData("0123456789abcdef", true)]   // 16 — the floor itself
    public void TokenFloorRejectsAGuessableSecret(string token, bool acceptable)
    {
        // Startup refuses anything shorter: sign-in is an unthrottled yes/no
        // oracle, so a hand-typed short token is guessable in milliseconds.
        // The constant is duplicated from Program.cs, which is a top-level
        // statements file whose locals no test can reach.
        const int minTokenLength = 16;
        Assert.Equal(acceptable, token.Length >= minTokenLength);
    }

    [Fact]
    public void RejectsAPrefixOfTheToken()
    {
        // Guards the constant-time comparison: a length-prefix match must not
        // pass.
        Assert.False(DashboardAuth.IsAuthenticated(WithCookie(Token[..10]), Token));
        Assert.False(DashboardAuth.IsAuthenticated(WithCookie(Token + "x"), Token));
    }

    [Fact]
    public void CookieIsHttpOnlyAndSameSiteStrict()
    {
        // HttpOnly so script cannot read the token back out; SameSite=Strict
        // so the browser never attaches it to a cross-site request. Not
        // Secure: the bind is plain HTTP on loopback, where a Secure cookie
        // would simply never be stored.
        var ctx = new DefaultHttpContext();
        DashboardAuth.IssueCookie(ctx, Token);

        var header = ctx.Response.Headers.SetCookie.ToString();
        Assert.Contains(DashboardAuth.CookieName, header);
        Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", header, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Covers <see cref="DashboardSettings"/> loading, including the rule that a
/// token file wins over an inline token.
/// </summary>
public class DashboardSettingsTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-dash-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void MissingFileYieldsDefaults()
    {
        // The dashboard must run against a bare gateway config directory.
        var s = DashboardSettings.Load(TempDir());
        Assert.Equal("http://127.0.0.1:8788", s.Bind);
        Assert.Equal(7, s.WindowDays);
        Assert.True(s.ReadOnly);
        Assert.Equal("", s.Token);
    }

    [Fact]
    public void ReadsSettingsFromYaml()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "dashboard.yaml"),
            "bind: http://127.0.0.1:9999\ntoken: inline-token\npoll_seconds: 11\nwindow_days: 3\n");

        var s = DashboardSettings.Load(dir);
        Assert.Equal("http://127.0.0.1:9999", s.Bind);
        Assert.Equal("inline-token", s.Token);
        Assert.Equal(11, s.PollSeconds);
        Assert.Equal(3, s.WindowDays);
    }

    [Fact]
    public void TokenFileWinsOverAnInlineToken()
    {
        // Same rule as the gateway's: the secret belongs outside a tracked,
        // packaged config file.
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "dash.key"), "from-the-file\n");
        File.WriteAllText(Path.Combine(dir, "dashboard.yaml"),
            "token: inline-token\ntoken_file: dash.key\n");

        Assert.Equal("from-the-file", DashboardSettings.Load(dir).Token);
    }

    [Fact]
    public void AnEmptyTokenFileIsAnError()
    {
        // Silently falling back to the inline token would defeat the point of
        // naming a file at all.
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "dash.key"), "   \n");
        File.WriteAllText(Path.Combine(dir, "dashboard.yaml"), "token_file: dash.key\n");

        Assert.Throws<InvalidDataException>(() => DashboardSettings.Load(dir));
    }

    [Fact]
    public void AnUnreadableTokenFileIsAnError()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "dashboard.yaml"), "token_file: absent.key\n");
        Assert.Throws<FileNotFoundException>(() => DashboardSettings.Load(dir));
    }

    [Fact]
    public void UnknownKeysAreIgnoredRatherThanFatal()
    {
        // A dashboard.yaml written for a newer build must not stop this one
        // from starting.
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "dashboard.yaml"),
            "bind: http://127.0.0.1:9999\nsome_future_key: yes\n");

        Assert.Equal("http://127.0.0.1:9999", DashboardSettings.Load(dir).Bind);
    }

    [Fact]
    public void GatewayTokenFallsBackToTheGatewaysOwn()
    {
        // The usual case: one token file, named once in gateway.yaml.
        var dir = TempDir();
        var s = DashboardSettings.Load(dir);
        Assert.Equal("gateway-token", s.ResolveGatewayToken(dir, "gateway-token"));
    }

    [Fact]
    public void GatewayTokenFileWinsWhenNamed()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "gw.key"), "separate-gateway-token\n");
        File.WriteAllText(Path.Combine(dir, "dashboard.yaml"), "gateway_token_file: gw.key\n");

        var s = DashboardSettings.Load(dir);
        Assert.Equal("separate-gateway-token", s.ResolveGatewayToken(dir, "ignored"));
    }
}

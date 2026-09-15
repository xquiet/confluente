// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class HostGuardTests
{
    private static readonly System.Collections.Generic.HashSet<string> Default =
        HostGuard.AllowedHosts("http://127.0.0.1:8787");

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]  // Host headers are case-insensitive
    [InlineData("::1")]
    public void LoopbackNames_Allowed(string host)
    {
        Assert.True(HostGuard.IsAllowed(host, Default));
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("rebind.attacker.test")]
    [InlineData("127.0.0.1.nip.io")]     // resolves to loopback, but is not it
    [InlineData("localhost.evil.example")]
    [InlineData("192.168.1.10")]
    public void ForeignNames_Rejected(string host)
    {
        Assert.False(HostGuard.IsAllowed(host, Default));
    }

    [Fact]
    public void AbsentHostHeader_Rejected()
    {
        // HTTP/1.0, or HTTP/2 with no :authority — names no host, so it
        // cannot be shown to name this one.
        Assert.False(HostGuard.IsAllowed(null, Default));
        Assert.False(HostGuard.IsAllowed("", Default));
    }

    [Fact]
    public void NonLoopbackBind_AllowsItsOwnHost()
    {
        var allowed = HostGuard.AllowedHosts("http://192.168.1.10:8787");
        Assert.True(HostGuard.IsAllowed("192.168.1.10", allowed));
        Assert.True(HostGuard.IsAllowed("127.0.0.1", allowed));  // loopback always
        Assert.False(HostGuard.IsAllowed("evil.example", allowed));
    }

    [Fact]
    public void NamedBind_AllowsThatName()
    {
        var allowed = HostGuard.AllowedHosts("http://gateway.lan:8787");
        Assert.True(HostGuard.IsAllowed("gateway.lan", allowed));
        Assert.False(HostGuard.IsAllowed("elsewhere.lan", allowed));
    }

    [Theory]
    [InlineData("http://+:8787")]
    [InlineData("http://*:8787")]
    [InlineData("http://0.0.0.0:8787")]
    public void WildcardBind_ContributesNothingBeyondLoopback(string bind)
    {
        // A wildcard names no specific host; inferring one would defeat the
        // guard. The operator adds the real name explicitly.
        var allowed = HostGuard.AllowedHosts(bind);
        Assert.True(HostGuard.IsAllowed("127.0.0.1", allowed));
        Assert.False(HostGuard.IsAllowed("0.0.0.0", allowed));
        Assert.False(HostGuard.IsAllowed("anything.example", allowed));
    }

    [Fact]
    public void UnparseableBind_StillAllowsLoopback()
    {
        var allowed = HostGuard.AllowedHosts("not a url");
        Assert.True(HostGuard.IsAllowed("localhost", allowed));
        Assert.False(HostGuard.IsAllowed("evil.example", allowed));
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Text;
using Confluente.Dashboard.Reading;
using Xunit;

namespace Confluente.Dashboard.Tests;

/// <summary>
/// Tests the dashboard's live state probe, which polls the gateway's /stats
/// endpoint to show the providers and models that are quarantined, how much
/// subscription quota is left, and what the registry holds.
/// </summary>
public class GatewayProbeTests
{
    /// <summary>Returns a canned JSON body for every request.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string> _body;

        public StubHandler(Func<string> body) => _body = body;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body(), Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public async Task ASnapshotSurvivesThePollThatReplacesIt()
    {
        // The probe once handed out its JsonDocument and disposed it on the
        // next good poll, so a request still serializing the old snapshot read
        // over a disposed pooled buffer and threw ArgumentOutOfRangeException;
        // the snapshot is now a detached JsonElement, so an old copy stays
        // readable forever.
        var counter = 0;
        var probe = new GatewayProbe(new HttpClient(new StubHandler(() => $"{{\"poll\":{++counter}}}")), "http://127.0.0.1:1", "t-token-0123456789");
        await probe.PollAsync(1, CancellationToken.None);
        var first = probe.Snapshot;
        Assert.NotNull(first);
        await probe.PollAsync(1, CancellationToken.None);
        Assert.Contains("\"poll\":1", System.Text.Json.JsonSerializer.Serialize(first));
        Assert.Contains("\"poll\":2", System.Text.Json.JsonSerializer.Serialize(probe.Snapshot));
    }

    [Fact]
    public async Task AnUnparsableBodyKeepsTheLastGoodSnapshot()
    {
        var counter = 0;
        var probe = new GatewayProbe(new HttpClient(new StubHandler(() => counter++ == 0 ? "{\"ok\":true}" : "not json")), "http://127.0.0.1:1", "t-token-0123456789");
        await probe.PollAsync(1, CancellationToken.None);
        await probe.PollAsync(1, CancellationToken.None);
        Assert.False(probe.Reachable);
        Assert.Equal("gateway sent a response the dashboard could not parse", probe.Error);
        Assert.Contains("\"ok\":true", System.Text.Json.JsonSerializer.Serialize(probe.Snapshot));
    }

    [Fact]
    public async Task AnUnconfiguredProbeReportsSoWithoutCalling()
    {
        var probe = new GatewayProbe(new HttpClient(new StubHandler(() => throw new InvalidOperationException("must not be called"))), "", "t-token-0123456789");
        await probe.PollAsync(1, CancellationToken.None);
        Assert.False(probe.Reachable);
        Assert.Equal("no gateway_url configured", probe.Error);
        Assert.Null(probe.Snapshot);
        Assert.False(probe.Configured);
    }
}

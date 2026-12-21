// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente.Dashboard.Reading;
using Xunit;

namespace Confluente.Dashboard.Tests;

/// <summary>
/// Covers the dashboard's file-replay half: the report shape the browser
/// consumes, and the memo that keeps a page of panels from re-reading the
/// ledger once per panel.
/// </summary>
public class ReportStoreTests
{
    private static readonly DateTime T0 = new(2026, 9, 26, 12, 0, 0, DateTimeKind.Utc);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Row(DateTime ts, string model = "deepseek-flash", string provider = "deepseek",
        string billing = "usage", double cost = 0.01) =>
        Ledger.Serialize(new LedgerEntry
        {
            Ts = ts.ToString("o"),
            Model = model,
            Provider = provider,
            Reason = "cheapest",
            Billing = billing,
            InputTokens = 100,
            OutputTokens = 50,
            CostActual = cost,
            CostEst = 0.02,
            LatencyMs = 1000
        });

    [Fact]
    public void ReportCarriesTheWindowAndItsSource()
    {
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[] { Row(T0), Row(T0) });

        var report = new ReportStore(dir).Report(1, T0);

        var window = (Dictionary<string, object?>)report["window"]!;
        Assert.Equal(1, window["days"]);

        // The reader has to be able to tell "no requests" from "no ledger".
        var source = (Dictionary<string, object?>)report["source"]!;
        Assert.True((bool)source["available"]!);
        Assert.Equal(1, source["request_files"]);

        var requests = (Dictionary<string, object?>)report["requests"]!;
        Assert.Equal(2, requests["total"]);
    }

    [Fact]
    public void MissingLedgerDirectoryReportsUnavailableRatherThanThrowing()
    {
        // The ordinary state of a fresh install: the gateway has not served a
        // request, so the directory does not exist yet.
        var dir = Path.Combine(Path.GetTempPath(), "confluente-none-" + Guid.NewGuid().ToString("N"));
        var store = new ReportStore(dir);

        Assert.False(store.Available);
        var report = store.Report(7, T0);
        var source = (Dictionary<string, object?>)report["source"]!;
        Assert.False((bool)source["available"]!);
        Assert.Equal(0, ((Dictionary<string, object?>)report["requests"]!)["total"]);
    }

    [Fact]
    public void WindowIsMemoizedWithinTheTtl()
    {
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[] { Row(T0) });
        var store = new ReportStore(dir, ttlSeconds: 60);

        var first = store.Window(1, T0);
        // A row appended after the first read must not appear while the memo
        // is fresh — that is what "memoized" means, and the next read past the
        // TTL picks it up.
        File.AppendAllText(Path.Combine(dir, "requests.jsonl"), Row(T0) + "\n");
        var second = store.Window(1, T0.AddSeconds(5));
        Assert.Same(first, second);

        var third = store.Window(1, T0.AddSeconds(90));
        Assert.NotSame(first, third);
        Assert.Equal(2, third.Requests["total"]);
    }

    [Fact]
    public void DifferentWindowsAreMemoizedSeparately()
    {
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[]
        {
            Row(T0),
            Row(T0.AddDays(-5)),
        });
        var store = new ReportStore(dir, ttlSeconds: 60);

        Assert.Equal(1, store.Window(1, T0).Requests["total"]);
        Assert.Equal(2, store.Window(30, T0).Requests["total"]);
    }

    [Fact]
    public void MemoExpiresWhenTheWindowRollsOverToANewDay()
    {
        // Same `days`, different `since`: a dashboard left open across midnight
        // UTC must not keep serving yesterday's window under today's label.
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[] { Row(T0) });
        var store = new ReportStore(dir, ttlSeconds: 86400);

        var before = store.Window(1, T0);
        var after = store.Window(1, T0.AddDays(1));
        Assert.NotSame(before, after);
    }

    [Fact]
    public void SubscriptionRequestsAreCountedPerProvider()
    {
        // The anthropic provider serves both subscription and API-key traffic,
        // so the billing split cannot be derived from the provider name: the
        // per-provider subscription count is what makes it honest.
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[]
        {
            Row(T0, model: "claude-sonnet-5", provider: "anthropic", billing: "subscription", cost: 0),
            Row(T0, model: "claude-sonnet-5", provider: "anthropic", billing: "usage", cost: 0.5),
            Row(T0),
        });

        var report = new ReportStore(dir).Report(1, T0);
        var providers = (List<Dictionary<string, object?>>)report["by_provider"]!;
        var anthropic = providers.Single(p => (string)p["provider"]! == "anthropic");

        Assert.Equal(2, anthropic["requests"]);
        Assert.Equal(1, anthropic["subscription_requests"]);

        var deepseek = providers.Single(p => (string)p["provider"]! == "deepseek");
        Assert.Equal(0, deepseek["subscription_requests"]);
    }

    [Fact]
    public void StaleMemoEntriesAreEvicted()
    {
        // `days` reaches the store from the query string, so without eviction
        // a caller walking ?days=1..N pins one ReplayWindow per value — none
        // of which can be served again once its TTL has passed.
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[] { Row(T0) });
        var store = new ReportStore(dir, ttlSeconds: 1);

        for (var i = 1; i <= 50; i++) store.Window(i, T0);
        Assert.Equal(50, store.MemoCount);

        // One request past the TTL sweeps every entry aged out by then.
        store.Window(1, T0.AddSeconds(30));
        Assert.Equal(1, store.MemoCount);
    }

    [Fact]
    public void ReportExposesTheBucketWidthItUsed()
    {
        // The browser labels the time axis from this: a daily bucket labelled
        // with an hour would claim a precision the bar does not have.
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[] { Row(T0) });
        var store = new ReportStore(dir, ttlSeconds: 0);

        Assert.Equal(3600, store.Report(1, T0)["bucket_seconds"]);
        Assert.Equal(86400, store.Report(90, T0)["bucket_seconds"]);
    }
}

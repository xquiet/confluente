// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Xunit;

namespace Confluente.Tests;

/// <summary>
/// Covers the process counters and the ledger/incident replay behind
/// <c>GET /stats</c> and the dashboard's report.
/// </summary>
public class MetricsTests
{
    private static readonly DateTime T0 = new(2026, 9, 26, 12, 0, 0, DateTimeKind.Utc);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-metrics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static LedgerEntry Row(DateTime ts, string model = "deepseek-flash", string provider = "deepseek",
        int latency = 1000, double? costActual = 0.01, string billing = "usage", string reason = "cheapest",
        int input = 100, int? output = 50, List<string>? failovers = null, bool classifier = false) =>
        new()
        {
            Ts = ts.ToString("o"),
            Model = model,
            Provider = provider,
            Reason = reason,
            Billing = billing,
            Classifier = classifier,
            InputTokens = input,
            OutputTokens = output,
            CostActual = costActual,
            CostEst = 0.02,
            LatencyMs = latency,
            Failovers = failovers ?? new List<string>()
        };

    // ---- process counters ----

    [Fact]
    public void CountsServedRowsByCategory()
    {
        var dir = TempDir();
        var m = new Metrics(dir, T0);

        m.RecordServed(Row(T0));
        m.RecordServed(Row(T0, classifier: true));
        m.RecordServed(Row(T0, reason: "dry-run:cheapest"));
        m.RecordServed(Row(T0, failovers: new List<string> { "glm-5.3" }));

        var snap = m.Snapshot(1, "test", T0);
        var process = (Dictionary<string, object?>)snap["process"]!;
        Assert.Equal(4L, process["served"]);
        Assert.Equal(1L, process["classifier"]);
        Assert.Equal(1L, process["dry_run"]);
        Assert.Equal(1L, process["with_failover"]);
        Assert.Equal(400L, process["input_tokens"]);
        Assert.Equal(200L, process["output_tokens"]);
    }

    [Fact]
    public void IncidentCountComesFromTheIncidentLog()
    {
        // Counted at the log rather than at each of the gateway's dozen call
        // sites, so a new site cannot raise an incident the counters miss.
        var dir = TempDir();
        var log = new IncidentLog(dir, enabled: false);
        var m = new Metrics(dir, T0, log);

        Assert.Equal(0, m.Incidents);
        log.Append(new IncidentEntry { Ts = T0.ToString("o"), Kind = "failover" });
        log.Append(new IncidentEntry { Ts = T0.ToString("o"), Kind = "upstream_error" });
        // Disabled means no file, but the events still happened and still count.
        Assert.Equal(2, m.Incidents);
        Assert.False(File.Exists(Path.Combine(dir, "incidents.jsonl")));
    }

    [Fact]
    public void LedgerAppendFeedsTheCounters()
    {
        // The wiring the gateway relies on: Ledger.OnAppend is what keeps the
        // counters and the file from disagreeing about what was served.
        var dir = TempDir();
        var ledger = new Ledger(dir);
        var m = new Metrics(dir, T0);
        ledger.OnAppend = m.RecordServed;

        ledger.Append(Row(T0));
        ledger.Append(Row(T0));

        Assert.Equal(2, m.Served);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(dir, "requests.jsonl")).Length);
    }

    // ---- percentiles ----

    [Theory]
    [InlineData(0.50, 5)]
    [InlineData(0.90, 9)]
    [InlineData(0.95, 10)]
    [InlineData(0.99, 10)]
    public void PercentileIsNearestRankOverTheSortedSample(double q, int expected)
    {
        var sorted = Enumerable.Range(1, 10).ToList();
        Assert.Equal(expected, ReplayWindow.Percentile(sorted, q));
    }

    [Fact]
    public void PercentileOfAnEmptySampleIsNullNotZero()
    {
        // A window with no rows has no p95; reporting 0 would read as "very
        // fast" rather than "nothing measured".
        Assert.Null(ReplayWindow.Percentile(new List<int>(), 0.95));
    }

    // ---- replay ----

    private static void Write(string dir, string file, IEnumerable<string> lines) =>
        File.WriteAllLines(Path.Combine(dir, file), lines);

    [Fact]
    public void ReplayAggregatesRequestsAndIncidents()
    {
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[]
        {
            Ledger.Serialize(Row(T0, latency: 100, costActual: 0.10)),
            Ledger.Serialize(Row(T0, model: "glm-5.3", provider: "zai", latency: 300, costActual: 0.20)),
            Ledger.Serialize(Row(T0, latency: 200, costActual: 0.05, billing: "subscription")),
        });
        Write(dir, "incidents.jsonl", new[]
        {
            IncidentLog.Serialize(new IncidentEntry { Ts = T0.ToString("o"), Kind = "failover", Provider = "zai" }),
            IncidentLog.Serialize(new IncidentEntry { Ts = T0.ToString("o"), Kind = "failover", Provider = "zai" }),
            IncidentLog.Serialize(new IncidentEntry { Ts = T0.ToString("o"), Kind = "upstream_error", Provider = "kimi" }),
        });

        var w = ReplayWindow.Read(dir, T0.Date, T0);

        Assert.Equal(3, w.Requests["total"]);
        Assert.Equal(1, w.Cost["subscription_rows"]);
        Assert.Equal(0.35, Convert.ToDouble(w.Cost["actual"]), 6);
        Assert.Equal(300, w.Latency["max"]);
        Assert.Equal(3, w.Incidents["total"]);

        var byKind = (Dictionary<string, int>)w.Incidents["by_kind"]!;
        Assert.Equal(2, byKind["failover"]);
        Assert.Equal(1, byKind["upstream_error"]);

        // Busiest provider first.
        Assert.Equal("deepseek", w.ByProvider[0]["provider"]);
        Assert.Equal(2, w.ByProvider[0]["requests"]);
    }

    [Fact]
    public void ReplaySkipsRowsOutsideTheWindow()
    {
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[]
        {
            Ledger.Serialize(Row(T0)),
            Ledger.Serialize(Row(T0.AddDays(-9))),
        });

        var w = ReplayWindow.Read(dir, T0.Date.AddDays(-1), T0);
        Assert.Equal(1, w.Requests["total"]);
    }

    [Fact]
    public void ReplaySkipsATornLineRatherThanFailing()
    {
        // The ledger is append-only and a process killed mid-write can leave
        // one unparseable line. That must not make the window unreadable.
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[]
        {
            Ledger.Serialize(Row(T0)),
            "{\"ts\":\"2026-09-26T12:00:00",   // torn
            Ledger.Serialize(Row(T0)),
        });

        var w = ReplayWindow.Read(dir, T0.Date, T0);
        Assert.Equal(2, w.Requests["total"]);
    }

    [Fact]
    public void ReplayOfAMissingDirectoryIsEmptyNotAnError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-absent-" + Guid.NewGuid().ToString("N"));
        var w = ReplayWindow.Read(dir, T0.Date, T0);
        Assert.Equal(0, w.Requests["total"]);
        Assert.Empty(w.ByProvider);
    }

    [Fact]
    public void DatedFileBeforeTheWindowIsNotRead()
    {
        // The window bound that keeps the replay proportional to the window
        // rather than to the retained history: a dated file whose own UTC day
        // precedes the window cannot hold an in-window row.
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[] { Ledger.Serialize(Row(T0)) });
        // A row inside the window, but in a file dated well before it. Being
        // skipped unread is the point.
        Write(dir, "requests-2026-09-01.jsonl", new[] { Ledger.Serialize(Row(T0)) });

        var w = ReplayWindow.Read(dir, T0.Date, T0);
        Assert.Equal(1, w.Requests["total"]);
    }

    [Fact]
    public void DryRunRowsAreCountedButNotTimed()
    {
        // A dry run never calls out, so its latency is not a sample of
        // anything. Including it would drag every percentile toward zero.
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[]
        {
            Ledger.Serialize(Row(T0, latency: 5000)),
            Ledger.Serialize(Row(T0, latency: 1, reason: "dry-run:cheapest")),
        });

        var w = ReplayWindow.Read(dir, T0.Date, T0);
        Assert.Equal(2, w.Requests["total"]);
        Assert.Equal(1, w.Requests["dry_run"]);
        Assert.Equal(1, w.Latency["samples"]);
        Assert.Equal(5000, w.Latency["p50"]);
    }

    // ---- time buckets ----

    [Fact]
    public void BucketsSpanTheWholeWindowIncludingEmptyOnes()
    {
        // The axis must be continuous time. Emitting only the buckets that
        // have rows would put two columns months apart side by side and read
        // as if they were adjacent.
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[] { Ledger.Serialize(Row(T0)) });

        var w = ReplayWindow.Read(dir, T0.Date, T0);
        Assert.Equal(3600, w.BucketSeconds);
        // 00:00 through 12:00 inclusive.
        Assert.Equal(13, w.ByHour.Count);
        Assert.Equal(0, w.ByHour[0]["requests"]);
        Assert.Equal(1, w.ByHour[^1]["requests"]);
    }

    [Fact]
    public void BucketWidensWithTheWindow()
    {
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[] { Ledger.Serialize(Row(T0)) });

        Assert.Equal(3600, ReplayWindow.Read(dir, T0.Date, T0).BucketSeconds);
        Assert.Equal(6 * 3600, ReplayWindow.Read(dir, T0.Date.AddDays(-6), T0).BucketSeconds);
        Assert.Equal(86400, ReplayWindow.Read(dir, T0.Date.AddDays(-60), T0).BucketSeconds);
    }

    // ---- snapshot shape ----

    [Fact]
    public void SnapshotCarriesTheWindowAndProcessCountersSeparately()
    {
        // Merging them would double-count every row written since startup:
        // those rows are in the file replay AND in the counters.
        var dir = TempDir();
        Write(dir, "requests.jsonl", new[] { Ledger.Serialize(Row(T0)), Ledger.Serialize(Row(T0)) });
        var m = new Metrics(dir, T0);
        m.RecordServed(Row(T0));

        var snap = m.Snapshot(1, "9.9.9", T0);
        Assert.Equal("9.9.9", snap["version"]);
        Assert.Equal(1L, ((Dictionary<string, object?>)snap["process"]!)["served"]);
        Assert.Equal(2, ((Dictionary<string, object?>)snap["requests"]!)["total"]);
        var window = (Dictionary<string, object?>)snap["window"]!;
        Assert.Equal(1, window["days"]);
    }

    [Fact]
    public void SnapshotSerializesWithoutADuplicateKey()
    {
        // The snapshot is a dictionary assembled by hand, so a repeated key is
        // a runtime throw rather than a compile error. Serializing it is the
        // cheapest guard against reintroducing one.
        var dir = TempDir();
        var m = new Metrics(dir, T0);
        var json = JsonSerializer.Serialize(m.Snapshot(1, "test", T0));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.TryGetProperty("incident_summary", out _));
        Assert.True(doc.RootElement.TryGetProperty("process", out _));
    }

    [Fact]
    public void WindowOfZeroDaysIsClampedToOne()
    {
        var dir = TempDir();
        var m = new Metrics(dir, T0);
        var window = (Dictionary<string, object?>)m.Snapshot(0, "test", T0)["window"]!;
        Assert.Equal(1, window["days"]);
    }
}

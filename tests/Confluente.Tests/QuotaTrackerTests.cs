// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Confluente.Providers;
using Xunit;

namespace Confluente.Tests;

public class QuotaTrackerTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static readonly DateTime T0 = new(2026, 8, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CountInWindow_RollingFiveHours()
    {
        var t = new QuotaTracker(TempDir());
        t.Record("claude-opus-5", T0);
        t.Record("claude-opus-5", T0.AddMinutes(30));
        Assert.Equal(2, t.CountInWindow("claude-opus-5", T0.AddHours(4)));
        // past the 5-hour window: the newest entry is 5h31m old
        Assert.Equal(0, t.CountInWindow("claude-opus-5", T0.AddHours(5).AddMinutes(31)));
    }

    [Fact]
    public void CountInWindow_PerModelIsolation()
    {
        var t = new QuotaTracker(TempDir());
        t.Record("claude-opus-5", T0);
        t.Record("claude-haiku-4-5", T0);
        Assert.Equal(1, t.CountInWindow("claude-opus-5", T0.AddMinutes(1)));
        Assert.Equal(1, t.CountInWindow("claude-haiku-4-5", T0.AddMinutes(1)));
    }

    [Fact]
    public void Exhausted_LimitZero_NeverBlocks()
    {
        var t = new QuotaTracker(TempDir(), 0);
        t.Record("claude-opus-5", T0);
        Assert.False(t.Exhausted("claude-opus-5", T0.AddMinutes(1)));
    }

    [Fact]
    public void Exhausted_HitsConfiguredLimit_PerModel()
    {
        var t = new QuotaTracker(TempDir(), 2);
        t.Record("claude-opus-5", T0);
        t.Record("claude-opus-5", T0.AddMinutes(1));
        t.Record("claude-haiku-4-5", T0);
        Assert.True(t.Exhausted("claude-opus-5", T0.AddMinutes(2)));
        Assert.False(t.Exhausted("claude-haiku-4-5", T0.AddMinutes(2)));
    }

    [Fact]
    public void RebuildFromLedger_CountsOnlySubscriptionEntries()
    {
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[]
        {
            // subscription entry inside the window
            $"{{\"ts\":\"{T0.AddMinutes(-10):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}",
            // usage entry — does not burn subscription quota
            $"{{\"ts\":\"{T0.AddMinutes(-20):o}\",\"model\":\"claude-opus-5\",\"billing\":\"usage\"}}",
            // no billing field — legacy line, skipped
            $"{{\"ts\":\"{T0.AddMinutes(-30):o}\",\"model\":\"claude-opus-5\"}}",
            // another subscription entry, outside the window
            $"{{\"ts\":\"{T0.AddHours(-6):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}",
            "garbage line"
        });
        var t = new QuotaTracker(dir, 0, utcNow: T0);
        Assert.Equal(1, t.CountInWindow("claude-opus-5", T0));
    }

    [Fact]
    public void RebuildFromLedger_SkipsEntriesOlderThanTheWindow()
    {
        // Only the trailing 5h can affect a count, so the replay drops the
        // rest instead of retaining the ledger's whole history (the startup
        // cost grew with the file, which never rotates).
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[]
        {
            $"{{\"ts\":\"{T0.AddHours(-100):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}",
            $"{{\"ts\":\"{T0.AddHours(-6):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}",
            $"{{\"ts\":\"{T0.AddMinutes(-1):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}"
        });
        var t = new QuotaTracker(dir, 0, utcNow: T0);
        // Only the in-window entry was retained at all: counting from a later
        // "now" cannot resurrect the old ones.
        Assert.Equal(1, t.CountInWindow("claude-opus-5", T0));
        Assert.Equal(0, t.CountInWindow("claude-opus-5", T0.AddHours(6)));
    }

    [Fact]
    public void RebuildFromLedger_ReadsThePreviousDayWhenTheWindowCrossesMidnight()
    {
        // The date-skip must be strict: a dated file whose date equals the
        // cutoff's date can still hold in-window entries (the window reaches
        // back past midnight), so it must be read, not skipped.
        var midnight = new DateTime(2026, 8, 31, 1, 0, 0, DateTimeKind.Utc); // cutoff = 08-30 20:00
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests-2026-08-30.jsonl"), new[]
        {
            $"{{\"ts\":\"{midnight.AddHours(-2):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}" // 08-30 23:00, in window
        });
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[]
        {
            $"{{\"ts\":\"{midnight.AddMinutes(-30):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}" // 08-31 00:30, in window
        });
        var t = new QuotaTracker(dir, 0, utcNow: midnight);
        Assert.Equal(2, t.CountInWindow("claude-opus-5", midnight));
    }

    [Fact]
    public void RebuildFromLedger_SkipsWholeDatedFilesBeforeTheWindow()
    {
        // A dated file strictly older than the cutoff's date cannot hold an
        // in-window entry, so it is skipped without being read. The observable
        // result is the same as filtering — nothing old is counted.
        var now = new DateTime(2026, 8, 31, 12, 0, 0, DateTimeKind.Utc); // cutoff = 08-31 07:00
        var dir = TempDir();
        File.WriteAllLines(Path.Combine(dir, "requests-2026-08-29.jsonl"), new[]
        {
            $"{{\"ts\":\"{now.AddDays(-2):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}"
        });
        File.WriteAllLines(Path.Combine(dir, "requests.jsonl"), new[]
        {
            $"{{\"ts\":\"{now.AddMinutes(-10):o}\",\"model\":\"claude-opus-5\",\"billing\":\"subscription\"}}"
        });
        var t = new QuotaTracker(dir, 0, utcNow: now);
        Assert.Equal(1, t.CountInWindow("claude-opus-5", now));
    }

    // ---- C3: the soft filter must reach the router's exclusion set ----

    [Fact]
    public void ExhaustedIds_ListsModelsAtTheLimit()
    {
        var t = new QuotaTracker(TempDir(), 2);
        string[] subs = ["claude-opus-5", "claude-haiku-4-5"];
        t.Record("claude-opus-5", T0);
        Assert.Empty(t.ExhaustedIds(subs, T0.AddMinutes(1)));
        t.Record("claude-opus-5", T0.AddMinutes(1));
        Assert.Equal(["claude-opus-5"], t.ExhaustedIds(subs, T0.AddMinutes(2)));
    }

    [Fact]
    public void ExhaustedIds_EmptyWhenNoLimitConfigured()
    {
        var t = new QuotaTracker(TempDir(), 0);
        for (var i = 0; i < 50; i++) t.Record("claude-opus-5", T0);
        Assert.Empty(t.ExhaustedIds(["claude-opus-5"], T0.AddMinutes(1)));
    }

    [Fact]
    public void ExhaustedIds_ClearsWhenTheWindowRollsPast()
    {
        var t = new QuotaTracker(TempDir(), 1);
        t.Record("claude-opus-5", T0);
        Assert.Equal(["claude-opus-5"], t.ExhaustedIds(["claude-opus-5"], T0.AddMinutes(1)));
        // 5h later the window has emptied and the model is eligible again
        Assert.Empty(t.ExhaustedIds(["claude-opus-5"], T0.AddHours(5).AddMinutes(1)));
    }

    [Fact]
    public async Task ConcurrentRecordAndRead_DoesNotThrow()
    {
        // Parallel tool calls record and read the same model's window at once.
        var t = new QuotaTracker(TempDir(), 0);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++)
            {
                t.Record("claude-opus-5", T0.AddSeconds(i));
                _ = t.CountInWindow("claude-opus-5", T0.AddSeconds(i));
                _ = t.QuarantinedIds(T0);
            }
        })));
        Assert.Equal(16_000, t.CountInWindow("claude-opus-5", T0.AddSeconds(2_000)));
    }

    [Fact]
    public void Quarantine_IsolatesModelAndHonorsRetryAfter()
    {
        var t = new QuotaTracker(TempDir());
        t.Quarantine("claude-opus-5", T0, 60);
        Assert.True(t.IsQuarantined("claude-opus-5", T0.AddSeconds(30)));
        // Haiku remains eligible after an Opus quarantine (per-model, not
        // per-provider degradation)
        Assert.False(t.IsQuarantined("claude-haiku-4-5", T0.AddSeconds(30)));
        Assert.False(t.IsQuarantined("claude-opus-5", T0.AddSeconds(61)));
        Assert.Contains("claude-opus-5", t.QuarantinedIds(T0.AddSeconds(30)));
        Assert.DoesNotContain("claude-opus-5", t.QuarantinedIds(T0.AddSeconds(61)));
    }

    [Fact]
    public void Quarantine_ZeroRetryAfter_ExpiresImmediately()
    {
        var t = new QuotaTracker(TempDir());
        t.Quarantine("claude-opus-5", T0, 0);
        Assert.False(t.IsQuarantined("claude-opus-5", T0));
    }

    // ---- real-quota filter: anthropic-ratelimit-unified-* readings ----

    private static long Unix(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();

    [Fact]
    public void Observe_Disabled_NeverBlocks()
    {
        var t = new QuotaTracker(TempDir());
        t.Observe(new NativeQuota("0.99", null, null, "rejected"), T0);
        Assert.False(t.UtilizationBlocked(T0));
        Assert.Empty(t.DrainNotices());
    }

    [Fact]
    public void Observe_FiveHourOverLimit_BlocksUntilReset()
    {
        var t = new QuotaTracker(TempDir(), utilizationLimit: 0.95);
        var reset = T0.AddHours(2);
        t.Observe(new NativeQuota("0.96", "0.40", null, "allowed_warning", Unix(reset).ToString()), T0);
        Assert.True(t.UtilizationBlocked(T0.AddHours(1)));
        Assert.False(t.UtilizationBlocked(reset.AddSeconds(1)));
        var notice = Assert.Single(t.DrainNotices());
        Assert.Contains("5h utilization 0.96", notice);
        Assert.Empty(t.DrainNotices());   // handed out once
    }

    [Fact]
    public void Observe_UnderLimit_LiftsBlock()
    {
        var t = new QuotaTracker(TempDir(), utilizationLimit: 0.95);
        t.Observe(new NativeQuota("0.97", null, null), T0);
        Assert.True(t.UtilizationBlocked(T0.AddMinutes(1)));
        t.Observe(new NativeQuota("0.10", "0.20", null), T0.AddMinutes(2));
        Assert.False(t.UtilizationBlocked(T0.AddMinutes(3)));
    }

    [Fact]
    public void Observe_NoReset_BlockExpiresForRecheck()
    {
        // No fresh header arrives while blocked, so the block must lapse on
        // its own and let one request refresh the reading.
        var t = new QuotaTracker(TempDir(), utilizationLimit: 0.95);
        t.Observe(new NativeQuota("0.99", null, null), T0);
        Assert.True(t.UtilizationBlocked(T0.AddMinutes(9)));
        Assert.False(t.UtilizationBlocked(T0 + QuotaTracker.UtilizationRecheck));
    }

    [Fact]
    public void Observe_RejectedStatus_Blocks()
    {
        var t = new QuotaTracker(TempDir(), utilizationLimit: 0.95);
        t.Observe(new NativeQuota("0.50", null, null, "rejected"), T0);
        Assert.True(t.UtilizationBlocked(T0.AddMinutes(1)));
    }

    [Fact]
    public void Observe_SevenDayOverLimit_UsesWeeklyReset()
    {
        var t = new QuotaTracker(TempDir(), utilizationLimit: 0.95);
        var reset7d = T0.AddDays(3);
        t.Observe(new NativeQuota("0.30", "0.95", null, null, Unix(T0.AddHours(1)).ToString(), Unix(reset7d).ToString()), T0);
        Assert.True(t.UtilizationBlocked(T0.AddDays(2)));
        Assert.Contains("7d utilization", Assert.Single(t.DrainNotices()));
    }

    [Fact]
    public void Observe_NoHeaders_KeepsState()
    {
        var t = new QuotaTracker(TempDir(), utilizationLimit: 0.95);
        t.Observe(new NativeQuota("0.99", null, null), T0);
        t.Observe(new NativeQuota(null, null, null), T0.AddMinutes(1));
        Assert.True(t.UtilizationBlocked(T0.AddMinutes(2)));
    }

    [Theory]
    [InlineData("0.42", 0.42)]
    [InlineData("42%", 0.42)]
    [InlineData("42", 0.42)]
    [InlineData("1", 1.0)]
    public void ParseUtilization_AcceptsFractionOrPercent(string raw, double expected) =>
        Assert.Equal(expected, QuotaTracker.ParseUtilization(raw)!.Value, 6);

    [Fact]
    public void ParseUtilization_Garbage_IsNull() =>
        Assert.Null(QuotaTracker.ParseUtilization("n/a"));

    [Fact]
    public void NewlyExhausted_AnnouncesEachTransitionOnce()
    {
        var t = new QuotaTracker(TempDir(), 1);
        Assert.Equal(new[] { "claude-opus-5" }, t.NewlyExhausted(new HashSet<string> { "claude-opus-5" }));
        Assert.Empty(t.NewlyExhausted(new HashSet<string> { "claude-opus-5" }));
        Assert.Empty(t.NewlyExhausted(new HashSet<string>()));        // eligible again
        Assert.Single(t.NewlyExhausted(new HashSet<string> { "claude-opus-5" }));
    }
}

public class LedgerTests
{
    [Fact]
    public void Sha256_KnownVector()
    {
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            Ledger.Sha256("abc"));
    }

    [Fact]
    public void Fingerprint_IsStableTruncatedSha256()
    {
        // 8 hex chars = 32 bits: enough to tell sessions apart, but not a full
        // 256-bit hash of the bearer persisted to disk.
        Assert.Equal(8, Ledger.Fingerprint("abc").Length);
        Assert.Equal(Ledger.Sha256("abc")[..8], Ledger.Fingerprint("abc"));
        Assert.Equal(Ledger.Fingerprint("abc"), Ledger.Fingerprint("abc")); // stable across calls
        Assert.NotEqual(Ledger.Fingerprint("abc"), Ledger.Fingerprint("abd"));
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-ledger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static LedgerEntry Entry() => new() { Ts = "t", Model = "m", Provider = "p" };

    [Fact]
    public void Append_WritesTheCurrentFile()
    {
        var dir = TempDir();
        var now = new DateTime(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);
        var ledger = new Ledger(dir, 0, () => now);
        ledger.Append(Entry());
        Assert.True(File.Exists(Path.Combine(dir, "requests.jsonl")));
        Assert.Single(File.ReadLines(Path.Combine(dir, "requests.jsonl")));
    }

    [Fact]
    public void Append_RollsOverWhenTheUtcDayChanges()
    {
        var dir = TempDir();
        var now = new DateTime(2026, 9, 15, 23, 0, 0, DateTimeKind.Utc);
        var ledger = new Ledger(dir, 0, () => now);
        ledger.Append(Entry());

        // The file's mtime is the real system clock, not the injected fake, so
        // pin it to the fake clock's prior day — this is what a genuine
        // midnight rollover sees: a current file last written on the 15th.
        File.SetLastWriteTimeUtc(Path.Combine(dir, "requests.jsonl"), now);

        now = new DateTime(2026, 9, 16, 0, 30, 0, DateTimeKind.Utc);
        ledger.Append(Entry());

        var dated = Path.Combine(dir, "requests-2026-09-15.jsonl");
        var current = Path.Combine(dir, "requests.jsonl");
        Assert.True(File.Exists(dated), "prior day should be rotated to a dated file");
        Assert.True(File.Exists(current), "a fresh current file should begin");
        Assert.Single(File.ReadLines(dated));
        Assert.Single(File.ReadLines(current));
    }

    [Fact]
    public void Append_MergeBranch_DoesNotDuplicateWhenDatedExists()
    {
        // The merge branch (a dated file for the current day already exists,
        // e.g. after the operator's old manual rotation) must move the current
        // file's content into the dated file and remove it — otherwise every
        // line lives in both files and the quota replay double-counts it.
        var dir = TempDir();
        var now = new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc);
        var ledger = new Ledger(dir, 0, () => now);
        LedgerEntry E(string ts) => new() { Ts = ts, Model = "m", Provider = "p" };

        ledger.Append(E("15a"));

        // Operator runs the old manual rotation mid-day.
        File.Move(Path.Combine(dir, "requests.jsonl"), Path.Combine(dir, "requests-2026-09-15.jsonl"));

        ledger.Append(E("15b")); // same day: a fresh current begins
        File.SetLastWriteTimeUtc(Path.Combine(dir, "requests.jsonl"), now); // pin mtime to the fake day

        now = new DateTime(2026, 9, 16, 8, 0, 0, DateTimeKind.Utc);
        ledger.Append(E("16a"));

        var dated = File.ReadAllLines(Path.Combine(dir, "requests-2026-09-15.jsonl"));
        var current = File.ReadAllLines(Path.Combine(dir, "requests.jsonl"));
        Assert.Equal(new[] { Ledger.Serialize(E("15a")), Ledger.Serialize(E("15b")) }, dated);
        Assert.Equal(new[] { Ledger.Serialize(E("16a")) }, current);
    }

    [Fact]
    public void Prune_DeletesFilesOlderThanRetention()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "requests-2026-08-01.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "requests-2026-09-14.jsonl"), "{}\n");
        var now = new DateTime(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);
        _ = new Ledger(dir, retentionDays: 7, utcNow: () => now);
        // 2026-08-01 is 46 days old — gone; 2026-09-14 is 2 days old — kept.
        Assert.False(File.Exists(Path.Combine(dir, "requests-2026-08-01.jsonl")));
        Assert.True(File.Exists(Path.Combine(dir, "requests-2026-09-14.jsonl")));
    }

    [Fact]
    public void Prune_RetentionZeroKeepsEverything()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "requests-2020-01-01.jsonl"), "{}\n");
        _ = new Ledger(dir, retentionDays: 0, utcNow: () => DateTime.UtcNow);
        Assert.True(File.Exists(Path.Combine(dir, "requests-2020-01-01.jsonl")));
    }

    [Fact]
    public void Prune_IgnoresForeignNames()
    {
        // Only files matching requests-YYYY-MM-DD.jsonl are pruned; a legacy
        // monthly file (or anything else) is left alone.
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "requests-2026-08.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "not-a-ledger.jsonl"), "{}\n");
        var now = new DateTime(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);
        _ = new Ledger(dir, retentionDays: 7, utcNow: () => now);
        Assert.True(File.Exists(Path.Combine(dir, "requests-2026-08.jsonl")));
        Assert.True(File.Exists(Path.Combine(dir, "not-a-ledger.jsonl")));
    }

    [Fact]
    public void TryParseDatedName_ParsesOnlyDailyNames()
    {
        Assert.True(Ledger.TryParseDatedName("requests-2026-09-15.jsonl", out var d));
        Assert.Equal(new DateTime(2026, 9, 15), d);
        Assert.False(Ledger.TryParseDatedName("requests.jsonl", out _));
        Assert.False(Ledger.TryParseDatedName("requests-2026-08.jsonl", out _));  // legacy monthly
        Assert.False(Ledger.TryParseDatedName("foreign.jsonl", out _));
    }

    [Fact]
    public void FilesNewestFirst_PutsCurrentFirstThenDatesDescending()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "requests.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "requests-2026-09-15.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "requests-2026-09-14.jsonl"), "{}\n");
        var files = Ledger.FilesNewestFirst(dir).Select(Path.GetFileName).ToList();
        Assert.Equal(
            new[] { "requests.jsonl", "requests-2026-09-15.jsonl", "requests-2026-09-14.jsonl" },
            files);
    }

}

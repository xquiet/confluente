// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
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
        var t = new QuotaTracker(dir, 0);
        Assert.Equal(1, t.CountInWindow("claude-opus-5", T0));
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
}

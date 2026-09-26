// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class FailureTrackerTests
{
    private static readonly DateTime T0 = new(2026, 9, 8, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void QuarantinesAfterLimitConsecutiveFailures()
    {
        var t = new FailureTracker(3, 60);
        t.RecordFailure("deepseek", T0);
        t.RecordFailure("deepseek", T0.AddSeconds(1));
        Assert.False(t.IsQuarantined("deepseek", T0.AddSeconds(2)));
        t.RecordFailure("deepseek", T0.AddSeconds(3));
        Assert.True(t.IsQuarantined("deepseek", T0.AddSeconds(4)));
        Assert.Contains("deepseek", t.QuarantinedProviders(T0.AddSeconds(4)));
    }

    [Fact]
    public void RecordFailureReportsWhenItBenches()
    {
        // The caller raises a quarantine incident exactly when the quarantine
        // actually tripped — the return value is that signal.
        var t = new FailureTracker(2, 60);
        Assert.False(t.RecordFailure("zai", T0));
        Assert.True(t.RecordFailure("zai", T0.AddSeconds(1)));
        Assert.False(t.RecordFailure("zai", T0.AddSeconds(2))); // streak restarts at 1
        Assert.False(t.RecordFailure("kimi", T0.AddSeconds(1))); // independent provider
    }

    [Fact]
    public void QuarantineExpiresAfterCooldown()
    {
        var t = new FailureTracker(2, 30);
        t.RecordFailure("zai", T0);
        t.RecordFailure("zai", T0.AddSeconds(1));
        Assert.True(t.IsQuarantined("zai", T0.AddSeconds(29)));
        Assert.False(t.IsQuarantined("zai", T0.AddSeconds(31)));
    }

    [Fact]
    public void SuccessResetsStreak()
    {
        var t = new FailureTracker(2, 60);
        t.RecordFailure("kimi", T0);
        t.RecordSuccess("kimi");
        t.RecordFailure("kimi", T0.AddSeconds(1));
        // streak back at 1: a second strike would quarantine, one does not
        Assert.False(t.IsQuarantined("kimi", T0.AddSeconds(2)));
    }

    [Fact]
    public void HonorsRetryAfterOverDefault()
    {
        var t = new FailureTracker(1, 60);
        t.RecordFailure("qwen", T0, retryAfterSeconds: 10);
        Assert.True(t.IsQuarantined("qwen", T0.AddSeconds(9)));
        Assert.False(t.IsQuarantined("qwen", T0.AddSeconds(11)));
    }

    [Fact]
    public void LimitZeroDisablesTracking()
    {
        var t = new FailureTracker(0, 60);
        t.RecordFailure("openrouter", T0);
        t.RecordFailure("openrouter", T0);
        Assert.False(t.IsQuarantined("openrouter", T0));
        Assert.Empty(t.QuarantinedProviders(T0));
    }

    [Fact]
    public void StreaksArePerProvider()
    {
        var t = new FailureTracker(2, 60);
        t.RecordFailure("deepseek", T0);
        t.RecordFailure("zai", T0);
        Assert.False(t.IsQuarantined("deepseek", T0.AddSeconds(1)));
        Assert.False(t.IsQuarantined("zai", T0.AddSeconds(1)));
        t.RecordFailure("zai", T0.AddSeconds(2));
        Assert.True(t.IsQuarantined("zai", T0.AddSeconds(3)));
        Assert.False(t.IsQuarantined("deepseek", T0.AddSeconds(3)));
    }

    [Fact]
    public void QuarantineProviderBenchesImmediately_EvenWithLimitZero()
    {
        var t = new FailureTracker(0, 60);
        t.QuarantineProvider("deepseek", T0, 1800);
        Assert.True(t.IsQuarantined("deepseek", T0.AddSeconds(1)));
        Assert.Contains("deepseek", t.QuarantinedProviders(T0.AddSeconds(1)));
        Assert.False(t.IsQuarantined("deepseek", T0.AddSeconds(1801)));
    }

    [Fact]
    public void SuccessDoesNotLiftExhaustionQuarantine()
    {
        var t = new FailureTracker(3, 60);
        t.QuarantineProvider("zai", T0, 1800);
        t.RecordSuccess("zai");
        Assert.True(t.IsQuarantined("zai", T0.AddSeconds(60)));
    }

    [Fact]
    public void QuarantineProviderClearsPendingStrikes()
    {
        var t = new FailureTracker(2, 60);
        t.RecordFailure("kimi", T0);
        t.QuarantineProvider("kimi", T0, 5);
        // expiry resets fully — no leftover strike would re-bench instantly
        t.RecordFailure("kimi", T0.AddSeconds(6));
        Assert.False(t.IsQuarantined("kimi", T0.AddSeconds(7)));
    }
}

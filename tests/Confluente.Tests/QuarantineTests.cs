// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class QuarantineTests
{
    private static readonly DateTime T0 = new(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void BenchThenExpire()
    {
        var q = new Quarantine();
        q.Bench("deepseek", T0, 60);
        Assert.True(q.IsBenched("deepseek", T0.AddSeconds(59)));
        Assert.False(q.IsBenched("deepseek", T0.AddSeconds(61)));
        Assert.Contains("deepseek", q.Benched(T0.AddSeconds(30)));
        Assert.Empty(q.Benched(T0.AddSeconds(61)));
    }

    [Fact]
    public void UnknownKeyIsNotBenched()
    {
        var q = new Quarantine();
        Assert.False(q.IsBenched("never-seen", T0));
    }

    [Fact]
    public void BenchExtendsButNeverShortens()
    {
        var q = new Quarantine();
        q.Bench("zai", T0, 1800);          // credit exhaustion: long bench
        q.Bench("zai", T0, 60);            // a transient failure lands after it
        // the short cooldown must not release the account-empty bench early
        Assert.True(q.IsBenched("zai", T0.AddSeconds(300)));
        q.Bench("zai", T0, 3600);          // a longer one does extend it
        Assert.True(q.IsBenched("zai", T0.AddSeconds(1900)));
    }

    [Fact]
    public void ZeroSecondsBenchesNobody()
    {
        // No floor here on purpose: the callers disagree about what zero
        // means, so each clamps its own input (QuotaTracker honors a
        // Retry-After: 0 as "no wait"; FailureTracker always wants a cooldown).
        var q = new Quarantine();
        q.Bench("kimi", T0, 0);
        Assert.False(q.IsBenched("kimi", T0));
    }

    [Fact]
    public void ClearLiftsTheBench()
    {
        var q = new Quarantine();
        q.Bench("kimi", T0, 600);
        q.Clear("kimi");
        Assert.False(q.IsBenched("kimi", T0.AddSeconds(1)));
    }

    [Fact]
    public void BenchedPrunesExpiredEntries()
    {
        var q = new Quarantine();
        q.Bench("a", T0, 10);
        q.Bench("b", T0, 3600);
        Assert.Equal(2, q.Benched(T0).Count);
        // "a" has expired: it is gone from the live set, "b" survives
        var live = q.Benched(T0.AddSeconds(30));
        Assert.Equal(["b"], live);
        // pruning must not resurrect or lose the survivor
        Assert.True(q.IsBenched("b", T0.AddSeconds(31)));
    }

    // ---- C1/C2: these deadlock or throw against a plain Dictionary ----

    [Fact]
    public async Task ConcurrentBenchAndEnumerate_DoesNotThrow()
    {
        // Reproduces the crash the trackers had: Claude Code fires parallel
        // tool calls and subagents, so one request benching a provider while
        // another enumerates the set threw "Collection was modified".
        var q = new Quarantine();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var writer = Task.Run(() =>
        {
            for (var i = 0; !cts.IsCancellationRequested && i < 200_000; i++)
                q.Bench("provider-" + (i % 64), T0, 3600);
        });
        var reader = Task.Run(() =>
        {
            while (!writer.IsCompleted)
                _ = q.Benched(T0.AddSeconds(1)).Count;
        });
        await Task.WhenAll(writer, reader);   // an exception on either fails here
        Assert.True(q.IsBenched("provider-1", T0.AddSeconds(1)));
    }

    [Fact]
    public async Task ConcurrentBenchAndProbe_KeepsEveryKey()
    {
        var q = new Quarantine();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++)
                q.Bench($"w{worker}-{i}", T0, 3600);
        })));
        // A racy dictionary can silently drop writes during a resize.
        Assert.Equal(16_000, q.Benched(T0.AddSeconds(1)).Count);
    }
}

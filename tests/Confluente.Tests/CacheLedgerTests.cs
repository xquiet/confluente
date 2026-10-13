// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Confluente.Providers;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class CacheLedgerTests
{
    private static JsonElement Parse(string s) => JsonDocument.Parse(s).RootElement;

    private static AnthropicRequest Req(string first = "hello", string system = "sys") => new()
    {
        Model = "auto",
        MaxTokens = 64,
        System = JsonSerializer.SerializeToElement(system),
        Messages = new List<AnthropicMessage>
        {
            new() { Role = "user", Content = JsonSerializer.SerializeToElement(first) }
        }
    };

    [Fact]
    public void OpenAiCachedTokensNestedDetails()
    {
        var u = Parse("""{"prompt_tokens":900,"prompt_tokens_details":{"cached_tokens":640}}""");
        Assert.Equal(640, OpenAiWire.ReadCachedTokens(u));
    }

    [Fact]
    public void OpenAiCachedTokensDeepSeekFlat()
    {
        var u = Parse("""{"prompt_tokens":900,"prompt_cache_hit_tokens":512,"prompt_cache_miss_tokens":388}""");
        Assert.Equal(512, OpenAiWire.ReadCachedTokens(u));
    }

    [Fact]
    public void OpenAiCachedTokensAbsentIsNullNotZero()
    {
        Assert.Null(OpenAiWire.ReadCachedTokens(Parse("""{"prompt_tokens":900}""")));
    }

    [Fact]
    public void ParseChunkAndCompletionCarryCachedTokens()
    {
        var chunk = OpenAiWire.ParseChunk(
            """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2,"prompt_cache_hit_tokens":8}}""");
        Assert.Equal(8, chunk.CachedTokens);
        var done = OpenAiWire.ParseCompletion(
            """{"choices":[{"message":{"content":"x"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"prompt_tokens_details":{"cached_tokens":4}}}""");
        Assert.Equal(4, done.CachedTokens);
    }

    [Fact]
    public void AnthropicMessageStartCacheCounters()
    {
        var c = NativeRelay.ReadEventCache("message_start",
            """{"type":"message_start","message":{"usage":{"input_tokens":2,"cache_read_input_tokens":150000,"cache_creation_input_tokens":300}}}""");
        Assert.Equal(150000, c.Read);
        Assert.Equal(300, c.Write);
    }

    [Fact]
    public void AnthropicOtherEventsAndBadDataAreEmpty()
    {
        Assert.Equal(default, NativeRelay.ReadEventCache("ping", "{}"));
        Assert.Equal(default, NativeRelay.ReadEventCache("message_start", "not json"));
    }

    [Fact]
    public void AnthropicCompletionCacheCounters()
    {
        var c = NativeRelay.ReadCompletionCache(
            """{"usage":{"input_tokens":2,"output_tokens":5,"cache_read_input_tokens":1000}}""");
        Assert.Equal(1000, c.Read);
        Assert.Null(c.Write);
    }

    [Fact]
    public void LedgerRowSerializesNewFieldsAndKeepsSchema()
    {
        var json = Parse(Ledger.Serialize(new LedgerEntry
        {
            CacheReadTokens = 900, CacheWriteTokens = 0, Session = "ab12cd34", SwitchedFrom = "claude-opus-5"
        }));
        Assert.Equal(900, json.GetProperty("cache_read_tokens").GetInt32());
        Assert.Equal(0, json.GetProperty("cache_write_tokens").GetInt32());
        Assert.Equal("ab12cd34", json.GetProperty("session").GetString());
        Assert.Equal("claude-opus-5", json.GetProperty("switched_from").GetString());
        Assert.Equal(1, json.GetProperty("schema").GetInt32());
    }

    [Fact]
    public void SessionKeyStableAcrossTurnsAndDistinctAcrossConversations()
    {
        var a = SessionTracker.Key(Req(), "tok");
        var again = Req();
        again.Messages.Add(new() { Role = "assistant", Content = JsonSerializer.SerializeToElement("later turn") });
        Assert.Equal(a, SessionTracker.Key(again, "tok"));
        Assert.NotEqual(a, SessionTracker.Key(Req(first: "other"), "tok"));
        Assert.NotEqual(a, SessionTracker.Key(Req(), "someone-else"));
        Assert.Equal(8, a!.Length);
    }

    [Fact]
    public void SessionKeyNullWithoutMessages()
    {
        var r = Req();
        r.Messages.Clear();
        Assert.Null(SessionTracker.Key(r, "tok"));
    }

    [Fact]
    public void TrackerReportsSwitchOnlyOnChangeWithinTtl()
    {
        var now = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
        var t = new SessionTracker(ttl: TimeSpan.FromMinutes(5), utcNow: () => now);
        Assert.Null(t.Record("s", "a"));                 // new session
        Assert.Null(t.Record("s", "a"));                 // stayed
        Assert.Equal("a", t.Record("s", "b"));           // handoff
        now += TimeSpan.FromMinutes(6);
        Assert.Null(t.Record("s", "c"));                 // previous too old to matter
        Assert.Null(t.Record(null, "x"));                // no session
    }

    [Fact]
    public void TrackerEvictsOldestPastCapacity()
    {
        var now = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
        var t = new SessionTracker(capacity: 4, utcNow: () => now);
        for (var i = 0; i < 10; i++) { now += TimeSpan.FromSeconds(1); t.Record("s" + i, "a"); }
        Assert.Null(t.Record("s0", "b"));                // evicted, so no switch reported
        Assert.Equal("a", t.Record("s9", "b"));          // recent one survives
    }

    [Fact]
    public void CachedTokensBillAtHitRate()
    {
        // GLM-5.3-flash shape: 37 uncached + 2752 cached, $0.15 miss / $0.03 hit / $0.50 out.
        var cost = Pricing.Cost(0.15, 0.50, 0.03, 37, 2752, 3);
        Assert.Equal(0.15 * 37 / 1e6 + 0.03 * 2752 / 1e6 + 0.50 * 3 / 1e6, cost, 12);
        Assert.True(cost < Pricing.Cost(0.15, 0.50, 2789, 3));
    }

    [Fact]
    public void NoPublishedHitRateMeansNoInventedDiscount()
    {
        Assert.Equal(Pricing.Cost(0.15, 0.50, 2789, 3), Pricing.Cost(0.15, 0.50, null, 37, 2752, 3), 12);
    }

    [Fact]
    public void HitRateFollowsTheTier()
    {
        var e = new PriceEntry
        {
            CostIn = 0.30, CostOut = 1.2, CacheHitIn = 0.006, OffPeakIn = 0.15, OffPeakOut = 0.6, OffPeakCacheHitIn = 0.003,
            PeakWindowsUtc = new() { new PeakWindowDef { Start = 1, End = 4, Days = "weekdays" } }
        };
        var peak = new DateTime(2026, 10, 14, 2, 0, 0, DateTimeKind.Utc);      // Wednesday 02:00
        var off = new DateTime(2026, 10, 14, 14, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0.006, e.CacheHitRateAt(peak));
        Assert.Equal(0.003, e.CacheHitRateAt(off));
        Assert.Null(new PriceEntry { CostIn = 1, CostOut = 1 }.CacheHitRateAt(off));
    }
}

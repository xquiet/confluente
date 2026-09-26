// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Xunit;

namespace Confluente.Tests;

public class LedgerEntryTests
{
    private static JsonElement Line(LedgerEntry e) =>
        JsonDocument.Parse(Ledger.Serialize(e)).RootElement;

    [Fact]
    public void SerializesSnakeCase()
    {
        var json = Line(new LedgerEntry
        {
            Ts = "2026-09-15T12:00:00.0000000Z",
            Model = "glm-5.3",
            Provider = "zai",
            InputTokens = 1200,
            OutputTokens = 40,
            LatencyMs = 950
        });
        Assert.Equal("glm-5.3", json.GetProperty("model").GetString());
        Assert.Equal(1200, json.GetProperty("input_tokens").GetInt32());
        Assert.Equal(40, json.GetProperty("output_tokens").GetInt32());
        Assert.Equal(950, json.GetProperty("latency_ms").GetInt32());
        Assert.Equal("2026-09-15T12:00:00.0000000Z", json.GetProperty("ts").GetString());
    }

    [Fact]
    public void QuotaTrackerLoadBearingFieldsArePresent()
    {
        // The startup replay keys off exactly these three; renaming one
        // silently empties the rolling subscription window.
        var json = Line(new LedgerEntry { Ts = "t", Model = "claude-opus-5", Billing = "subscription" });
        Assert.Equal("t", json.GetProperty("ts").GetString());
        Assert.Equal("claude-opus-5", json.GetProperty("model").GetString());
        Assert.Equal("subscription", json.GetProperty("billing").GetString());
    }

    [Fact]
    public void RequestIdSerializesAndDoesNotBumpSchema()
    {
        // A nullable addition: old rows (and old readers) keep working at
        // schema 1, the new field simply appears where it was set.
        var json = Line(new LedgerEntry { RequestId = "ab12cd34" });
        Assert.Equal("ab12cd34", json.GetProperty("request_id").GetString());
        Assert.Equal(1, json.GetProperty("schema").GetInt32());
    }

    // ---- D3: one schema, every field always present ----

    [Fact]
    public void NullFieldsAreWrittenExplicitly()
    {
        // The dry-run row used to omit auth/auth_fp/unified_* entirely, so a
        // consumer could not tell "not applicable" from "provider sent none".
        var json = Line(new LedgerEntry());
        foreach (var name in new[]
        {
            "auth", "auth_fp", "output_tokens", "cost_actual", "request_id",
            "unified_5h_utilization", "unified_7d_utilization", "unified_overage_status"
        })
        {
            Assert.True(json.TryGetProperty(name, out var v), $"missing field: {name}");
            Assert.Equal(JsonValueKind.Null, v.ValueKind);
        }
    }

    [Fact]
    public void EveryRowCarriesTheSchemaVersion()
    {
        Assert.Equal(LedgerEntry.SchemaVersion, Line(new LedgerEntry()).GetProperty("schema").GetInt32());
    }

    [Fact]
    public void UnifiedQuotaFieldsKeepTheirHistoricalNames()
    {
        // SnakeCaseLower renders Unified5hUtilization as "unified5h_utilization",
        // dropping the underscore before the digit — which would silently
        // rename a field the hand-written rows wrote as "unified_5h_utilization"
        // and break any reader of an existing ledger. The names are pinned.
        var json = Line(new LedgerEntry
        {
            Unified5hUtilization = "12%",
            Unified7dUtilization = "34%",
            UnifiedOverageStatus = "none"
        });
        Assert.Equal("12%", json.GetProperty("unified_5h_utilization").GetString());
        Assert.Equal("34%", json.GetProperty("unified_7d_utilization").GetString());
        Assert.Equal("none", json.GetProperty("unified_overage_status").GetString());
        Assert.False(json.TryGetProperty("unified5h_utilization", out _));
    }

    [Fact]
    public void FailoversDefaultsToAnEmptyArray()
    {
        var failovers = Line(new LedgerEntry()).GetProperty("failovers");
        Assert.Equal(JsonValueKind.Array, failovers.ValueKind);
        Assert.Equal(0, failovers.GetArrayLength());
    }

    // ---- D1/D2: measured vs estimated must be distinguishable ----

    [Fact]
    public void TokensEstimatedFlagDistinguishesMeasuredRows()
    {
        Assert.True(Line(new LedgerEntry { TokensEstimated = true }).GetProperty("tokens_estimated").GetBoolean());
        Assert.False(Line(new LedgerEntry { TokensEstimated = false }).GetProperty("tokens_estimated").GetBoolean());
    }

    [Fact]
    public void OutputTokensNullIsNotZero()
    {
        // "the provider reported nothing" and "the model generated nothing"
        // are different facts and must not collapse into 0.
        Assert.Equal(JsonValueKind.Null, Line(new LedgerEntry { OutputTokens = null }).GetProperty("output_tokens").ValueKind);
        Assert.Equal(0, Line(new LedgerEntry { OutputTokens = 0 }).GetProperty("output_tokens").GetInt32());
    }
}

public class PricingTests
{
    [Fact]
    public void CostIsPerMillionTokens()
    {
        // 1M input at $2/MTok + 1M output at $8/MTok
        Assert.Equal(10.0, Pricing.Cost(2.0, 8.0, 1_000_000, 1_000_000), 10);
        Assert.Equal(0.0, Pricing.Cost(2.0, 8.0, 0, 0));
    }

    [Fact]
    public void EstimateAndActualUseTheSameFormula()
    {
        // The whole point of the shared helper: the routing estimate prices
        // max_tokens, the ledger prices what was generated, and the only
        // difference between them is the output count.
        const double rateIn = 0.44, rateOut = 1.32;
        var estimate = Pricing.Cost(rateIn, rateOut, 10_000, 8192);  // max_tokens ceiling
        var actual = Pricing.Cost(rateIn, rateOut, 10_000, 40);      // what was generated

        Assert.True(actual < estimate);
        // Same input leg either way; only the output leg differs.
        Assert.Equal(estimate - rateOut * 8192 / 1_000_000, actual - rateOut * 40 / 1_000_000, 12);
    }

    [Fact]
    public void CeilingOverstatesSpendByOrdersOfMagnitude()
    {
        // D1's concrete claim: a request allowed 8192 output tokens that
        // generated 40 was being billed in the ledger as if it produced 8192.
        var estimate = Pricing.Cost(0.44, 1.32, 1_000, 8192);
        var actual = Pricing.Cost(0.44, 1.32, 1_000, 40);
        Assert.True(estimate > actual * 5, $"estimate {estimate} vs actual {actual}");
    }
}

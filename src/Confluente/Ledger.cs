// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Confluente;

/// <summary>
/// One served request, as written to <c>requests.jsonl</c>.
/// </summary>
/// <remarks>
/// The schema is declared once here rather than spelled out at each call site.
/// It used to be three hand-written anonymous objects that had already drifted
/// — the dry-run row was missing <c>auth</c>, <c>auth_fp</c> and the three
/// <c>unified_*</c> fields — leaving a consumer unable to tell "absent because
/// dry-run" from "absent because the provider sent no quota header". Every
/// field is now always present, null where it does not apply, and carries a
/// <see cref="SchemaVersion"/> so a reader can tell what to expect.
/// <para>
/// <see cref="QuotaTracker"/> replays this file on startup to rebuild its
/// rolling subscription-usage windows, so <see cref="Ts"/>,
/// <see cref="Model"/> and <see cref="Billing"/> are load-bearing, not merely
/// informational.
/// </para>
/// </remarks>
public sealed class LedgerEntry
{
    /// <summary>
    /// Schema version of this row. Bump when a field changes meaning; adding
    /// a nullable field does not require it.
    /// </summary>
    public const int SchemaVersion = 1;

    /// <summary>Row schema version — see <see cref="SchemaVersion"/>.</summary>
    public int Schema { get; init; } = SchemaVersion;

    /// <summary>Round-trip UTC timestamp ("o") of the ledger write.</summary>
    public string Ts { get; init; } = "";

    /// <summary>Registry model id that served the request.</summary>
    public string Model { get; init; } = "";

    /// <summary>Provider that served it.</summary>
    public string Provider { get; init; } = "";

    /// <summary>
    /// Routing reason: <c>cheapest</c>, <c>forced</c>, <c>forced-failover</c>,
    /// or one of those prefixed <c>dry-run:</c>.
    /// </summary>
    public string Reason { get; init; } = "";

    /// <summary>True for a permission-classifier request (<c>query_source: auto_mode</c>).</summary>
    public bool Classifier { get; init; }

    /// <summary><c>subscription</c> or <c>usage</c>. Load-bearing: the quota replay reads it.</summary>
    public string Billing { get; init; } = "usage";

    /// <summary>
    /// Which credential reached upstream: <c>passthrough</c>, <c>key_file</c>
    /// or <c>key_env</c>. Null on the dry-run path, which resolves no key.
    /// </summary>
    public string? Auth { get; init; }

    /// <summary>
    /// SHA-256 of the passthrough OAuth bearer, when one was forwarded; null
    /// otherwise. Never the raw token.
    /// </summary>
    public string? AuthFp { get; init; }

    /// <summary>
    /// Input tokens: the upstream's own count when it reported one, else the
    /// <see cref="Translator.EstimateInputTokens"/> heuristic. See
    /// <see cref="TokensEstimated"/> to tell which.
    /// </summary>
    public int InputTokens { get; init; }

    /// <summary>
    /// Output tokens as reported by the upstream, or null when it reported
    /// none — distinct from a genuine zero.
    /// </summary>
    public int? OutputTokens { get; init; }

    /// <summary>
    /// True when <see cref="InputTokens"/> is the local estimate because the
    /// provider reported no prompt count. Without this flag, estimated and
    /// measured rows are indistinguishable, which is what made calibrating the
    /// estimator impossible.
    /// </summary>
    public bool TokensEstimated { get; init; }

    /// <summary>
    /// Cost the router ranked on, in USD: the estimate computed before the
    /// call from estimated input tokens and the <c>max_tokens</c> ceiling.
    /// Kept because it is the number the routing decision was made on, and
    /// auditing that decision needs it.
    /// </summary>
    public double CostEst { get; init; }

    /// <summary>
    /// Cost of what actually happened, in USD, priced from
    /// <see cref="InputTokens"/> and <see cref="OutputTokens"/> at the same
    /// tier the estimate used. Null when the upstream reported no usage at
    /// all, or on the dry-run path — never silently zero. Zero for
    /// subscription-billed requests, whose marginal cost really is nil.
    /// </summary>
    /// <remarks>
    /// This is the field to sum for real spend. <see cref="CostEst"/> bills
    /// the <c>max_tokens</c> ceiling rather than what was generated, so
    /// summing it overstates spend by whatever the average
    /// ceiling-to-actual ratio happens to be.
    /// </remarks>
    public double? CostActual { get; init; }

    /// <summary>Rate tier that priced the request: <c>flat</c>, <c>peak</c> or <c>off-peak</c>.</summary>
    public string PriceTier { get; init; } = "flat";

    /// <summary>Model ids abandoned before this one served the request.</summary>
    public List<string> Failovers { get; init; } = new();

    // Pinned explicitly: the snake_case policy renders these as
    // "unified5h_utilization", dropping the underscore before the digit, which
    // would silently rename a field the previous hand-written rows already
    // wrote as "unified_5h_utilization".
    /// <summary>Anthropic's rolling 5-hour utilization header, when sent.</summary>
    [JsonPropertyName("unified_5h_utilization")]
    public string? Unified5hUtilization { get; init; }

    /// <summary>Anthropic's rolling 7-day utilization header, when sent.</summary>
    [JsonPropertyName("unified_7d_utilization")]
    public string? Unified7dUtilization { get; init; }

    /// <summary>Anthropic's overage-status header, when sent.</summary>
    public string? UnifiedOverageStatus { get; init; }

    /// <summary>Wall-clock milliseconds from request start to ledger write.</summary>
    public int LatencyMs { get; init; }
}

/// <summary>
/// Append-only request ledger: one JSON line per served request, written to
/// <c>requests.jsonl</c> in the configured ledger directory.
/// </summary>
public sealed class Ledger
{
    // snake_case, and nulls written explicitly: a consumer should see
    // "output_tokens": null rather than have to guess why a key is absent.
    private static readonly JsonSerializerOptions LineFormat = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly string _dir;
    private readonly object _lock = new();

    /// <summary>
    /// Opens the ledger directory, creating it if needed.
    /// </summary>
    /// <param name="dir">Absolute path of the ledger directory.</param>
    public Ledger(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    /// <summary>
    /// Serializes <paramref name="entry"/> as one JSON line and appends it.
    /// Thread-safe.
    /// </summary>
    public void Append(LedgerEntry entry)
    {
        lock (_lock)
            File.AppendAllText(Path.Combine(_dir, "requests.jsonl"), Serialize(entry) + "\n");
    }

    /// <summary>
    /// The exact JSON line <see cref="Append"/> would write, without writing
    /// it — the seam the schema tests assert against.
    /// </summary>
    public static string Serialize(LedgerEntry entry) => JsonSerializer.Serialize(entry, LineFormat);

    /// <summary>
    /// Lowercase hex SHA-256 of <paramref name="value"/>.
    /// </summary>
    /// <remarks>
    /// Passthrough bearer tokens are recorded as fingerprints only — the raw
    /// value never reaches a log (same invariant as provider keys).
    /// </remarks>
    public static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

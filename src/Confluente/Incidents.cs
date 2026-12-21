// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente.Logging;
using Microsoft.Extensions.Logging;

namespace Confluente;

/// <summary>
/// One operational issue, as written to <c>incidents.jsonl</c> — everything
/// that went wrong and is worth counting: upstream errors, failovers,
/// quarantines, rejected requests. Complements <see cref="LedgerEntry"/>, which
/// records only requests that were served.
/// </summary>
/// <remarks>
/// Kinds: <c>upstream_error</c>, <c>transport_error</c>, <c>failover</c>,
/// <c>credit_exhausted</c>, <c>provider_quarantined</c>,
/// <c>model_quarantined</c>, <c>no_candidate</c>, <c>no_key</c>,
/// <c>auth_rejected</c>, <c>bad_request</c>, <c>concurrency_rejected</c>,
/// <c>host_rejected</c>. A client disconnect is deliberately not an issue —
/// Esc during a stream is normal client behaviour, not a gateway problem.
/// </remarks>
public sealed class IncidentEntry
{
    /// <summary>
    /// Schema version of this row. Bump when a field changes meaning; adding
    /// a nullable field does not require it.
    /// </summary>
    public const int SchemaVersion = 1;

    /// <summary>Row schema version — see <see cref="SchemaVersion"/>.</summary>
    public int Schema { get; init; } = SchemaVersion;

    /// <summary>Round-trip UTC timestamp ("o") of the write.</summary>
    public string Ts { get; init; } = "";

    /// <summary>Issue kind — see the class remark.</summary>
    public string Kind { get; init; } = "";

    /// <summary>Provider involved; null when the request never reached one.</summary>
    public string? Provider { get; init; }

    /// <summary>Registry model id involved; null when no route was chosen.</summary>
    public string? Model { get; init; }

    /// <summary>Upstream or gateway HTTP status that triggered the issue.</summary>
    public int? Status { get; init; }

    /// <summary>Upstream's <c>Retry-After</c> seconds, when sent.</summary>
    public int? RetryAfterSeconds { get; init; }

    /// <summary>Bench length for the quarantine kinds, in seconds.</summary>
    public int? CooldownSeconds { get; init; }

    /// <summary>Short scrubbed reason — never a request body, never key material.</summary>
    public string? Detail { get; init; }

    /// <summary>True when the failing request was a permission-classifier call.</summary>
    public bool Classifier { get; init; }

    /// <summary>0-based attempt index within the request.</summary>
    public int? Attempt { get; init; }

    /// <summary>Model ids already abandoned when the issue was raised.</summary>
    public List<string> Failovers { get; init; } = new();

    /// <summary>Request correlation id; null for events outside any request.</summary>
    public string? RequestId { get; init; }
}

/// <summary>
/// Append-only issue log: one JSON line per incident, written to
/// <c>incidents.jsonl</c> with the same rotation and retention rules as the
/// request ledger. Writing an incident must never fail a request — a full
/// disk or a lost directory is itself a problem to surface, not a reason to
/// drop an otherwise valid response — so append errors are swallowed and
/// counted in <see cref="WriteFailures"/>.
/// </summary>
public sealed class IncidentLog
{
    private readonly JsonlLog _log;
    private readonly bool _enabled;
    private readonly ILogger? _logger;
    private long _writeFailures;
    private long _appended;

    /// <summary>
    /// Opens the incident log in <paramref name="dir"/>.
    /// </summary>
    /// <param name="dir">Ledger directory (absolute).</param>
    /// <param name="retentionDays">
    /// Days of rotated files to keep; <c>0</c> disables pruning.
    /// </param>
    /// <param name="enabled">
    /// When false, appends are no-ops (config <c>incidents: false</c>).
    /// </param>
    /// <param name="utcNow">Clock override for tests; defaults to <see cref="DateTime.UtcNow"/>.</param>
    /// <param name="logger">
    /// <see cref="LogCategories.Incidents"/> logger. Every incident is raised
    /// on it as a structured warning — independently of
    /// <paramref name="enabled"/>, so a deployment can ship incidents to
    /// syslog or the journal and keep none on disk.
    /// </param>
    public IncidentLog(string dir, int retentionDays = 0, bool enabled = true, Func<DateTime>? utcNow = null,
        ILogger? logger = null)
    {
        _enabled = enabled;
        _logger = logger;
        _log = new JsonlLog(dir, "incidents", retentionDays, utcNow);
    }

    /// <summary>Incident writes lost to an I/O error since start.</summary>
    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    /// <summary>
    /// Incidents raised since start, counted whether or not the row reached
    /// disk — the count is of events, not of successful writes, and it is
    /// bumped even when <c>incidents: false</c> keeps the file empty. This is
    /// the single source <see cref="Metrics"/> reads, so a new call site
    /// cannot add an incident the counters miss.
    /// </summary>
    public long Appended => Interlocked.Read(ref _appended);

    /// <summary>
    /// Serializes and appends <paramref name="entry"/> — a no-op when
    /// disabled. Swallows I/O failures and counts them: an incident write is
    /// bookkeeping, never a reason to fail the request it describes.
    /// </summary>
    public void Append(IncidentEntry entry)
    {
        Interlocked.Increment(ref _appended);
        _logger?.Warn(Describe(entry),
            ("kind", entry.Kind), ("provider", entry.Provider), ("model", entry.Model),
            ("status", entry.Status), ("retry_after_seconds", entry.RetryAfterSeconds),
            ("cooldown_seconds", entry.CooldownSeconds), ("detail", entry.Detail),
            ("classifier", entry.Classifier ? true : null), ("attempt", entry.Attempt),
            ("failovers", entry.Failovers.Count > 0 ? string.Join(",", entry.Failovers) : null),
            ("request_id", entry.RequestId));
        if (!_enabled) return;
        try { _log.Append(Serialize(entry)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _writeFailures);
        }
    }

    /// <summary>
    /// One-line prose for an incident event: kind, where, status, detail —
    /// e.g. <c>incident failover: deepseek/deepseek-v4-flash 500 [ab12cd34]</c>.
    /// </summary>
    public static string Describe(IncidentEntry e)
    {
        var where = e.Provider is null ? "" : e.Model is null ? " " + e.Provider : $" {e.Provider}/{e.Model}";
        var status = e.Status is int s ? " " + s : "";
        var detail = string.IsNullOrEmpty(e.Detail) ? "" : " — " + e.Detail;
        var id = e.RequestId is null ? "" : $" [{e.RequestId}]";
        return $"incident {e.Kind}:{where}{status}{detail}{id}";
    }

    /// <summary>The exact JSON line <see cref="Append"/> would write — test seam.</summary>
    public static string Serialize(IncidentEntry entry) => JsonSerializer.Serialize(entry, Ledger.LineFormat);

    /// <summary>
    /// The incident files, newest first — see <see cref="Ledger.FilesNewestFirst"/>.
    /// </summary>
    public static IEnumerable<string> FilesNewestFirst(string dir) => JsonlLog.FilesNewestFirst(dir, "incidents");

    /// <summary>Parses the date out of an <c>incidents-YYYY-MM-DD.jsonl</c> name.</summary>
    public static bool TryParseDatedName(string fileName, out DateTime date) =>
        JsonlLog.TryParseDatedName("incidents", fileName, out date);
}

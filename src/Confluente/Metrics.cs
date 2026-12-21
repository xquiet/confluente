// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;

namespace Confluente;

/// <summary>
/// Process-lifetime counters for served requests and raised incidents, plus
/// the bounded ledger/incident replay that turns them into the
/// <c>GET /stats</c> snapshot.
/// </summary>
/// <remarks>
/// Two sources, deliberately kept apart in the snapshot rather than merged:
/// <list type="bullet">
/// <item><description><b>Process counters</b> — in memory since start.
/// Authoritative for "since this process came up", free to read, lost on
/// restart. Honest about that, because <c>started_at</c> says when the count
/// began.</description></item>
/// <item><description><b>File replay</b> — a bounded window over
/// <c>requests.jsonl</c> and <c>incidents.jsonl</c>. Survives a restart, which
/// is what makes "what happened today" answerable at all.</description></item>
/// </list>
/// Merging them would double-count every row written since startup, so the
/// snapshot reports the window and labels the counters separately.
/// <para>
/// Nothing here may fail a request. <see cref="RecordServed"/> only touches
/// <see cref="Interlocked"/> scalars, and the replay runs on the operator's
/// <c>/stats</c> call, never on the request path.
/// </para>
/// </remarks>
public sealed class Metrics
{
    private readonly string _ledgerDir;
    private readonly IncidentLog? _incidents;
    private long _served;
    private long _classifier;
    private long _dryRun;
    private long _withFailover;
    private long _inputTokens;
    private long _outputTokens;

    /// <summary>
    /// Creates the counters over a ledger directory.
    /// </summary>
    /// <param name="ledgerDir">
    /// Absolute path of the directory holding <c>requests.jsonl</c> and
    /// <c>incidents.jsonl</c> — the same directory the ledger writes to.
    /// </param>
    /// <param name="startedAt">
    /// Process start, reported as <c>started_at</c>; defaults to now.
    /// </param>
    /// <param name="incidents">
    /// The incident log, read for its own raised count. Taken from there
    /// rather than counted here because every one of the gateway's incident
    /// call sites already funnels through it — a counter of our own would
    /// need a matching call at each, and would drift the first time one was
    /// added without it.
    /// </param>
    public Metrics(string ledgerDir, DateTime? startedAt = null, IncidentLog? incidents = null)
    {
        _ledgerDir = ledgerDir;
        _incidents = incidents;
        StartedAt = startedAt ?? DateTime.UtcNow;
    }

    /// <summary>UTC time the counters began — the process start.</summary>
    public DateTime StartedAt { get; }

    /// <summary>Requests served since start, dry runs included.</summary>
    public long Served => Interlocked.Read(ref _served);

    /// <summary>Incidents raised since start, as the incident log counted them.</summary>
    public long Incidents => _incidents?.Appended ?? 0;

    /// <summary>Incident rows lost to an I/O error since start.</summary>
    public long IncidentWriteFailures => _incidents?.WriteFailures ?? 0;

    /// <summary>
    /// Counts one served request. Called from the same site that appends the
    /// ledger row, so the counters and the file cannot disagree about what was
    /// served.
    /// </summary>
    public void RecordServed(LedgerEntry e)
    {
        Interlocked.Increment(ref _served);
        if (e.Classifier) Interlocked.Increment(ref _classifier);
        // The dry-run path prefixes its reason rather than carrying a flag.
        if (e.Reason.StartsWith("dry-run", StringComparison.Ordinal)) Interlocked.Increment(ref _dryRun);
        if (e.Failovers.Count > 0) Interlocked.Increment(ref _withFailover);
        Interlocked.Add(ref _inputTokens, e.InputTokens);
        Interlocked.Add(ref _outputTokens, e.OutputTokens ?? 0);
    }

    /// <summary>
    /// Builds the <c>GET /stats</c> payload: process counters, plus aggregates
    /// replayed from the ledger and incident files over the trailing
    /// <paramref name="days"/>.
    /// </summary>
    /// <param name="days">Window length in days, clamped to at least 1.</param>
    /// <param name="version">Gateway version string.</param>
    /// <param name="now">Clock override for tests; defaults to now.</param>
    public Dictionary<string, object?> Snapshot(int days, string version, DateTime? now = null)
    {
        var utcNow = now ?? DateTime.UtcNow;
        days = Math.Max(1, days);
        var since = utcNow.Date.AddDays(-(days - 1));
        var window = ReplayWindow.Read(_ledgerDir, since, utcNow);

        return new Dictionary<string, object?>
        {
            ["version"] = version,
            ["started_at"] = StartedAt.ToString("o"),
            ["uptime_seconds"] = (int)(utcNow - StartedAt).TotalSeconds,
            ["now"] = utcNow.ToString("o"),
            ["window"] = new Dictionary<string, object?>
            {
                ["since"] = since.ToString("o"),
                ["days"] = days
            },
            // Labelled, not merged with the window: rows written before this
            // process started are in the window but not in these counters.
            ["process"] = new Dictionary<string, object?>
            {
                ["served"] = Served,
                ["classifier"] = Interlocked.Read(ref _classifier),
                ["dry_run"] = Interlocked.Read(ref _dryRun),
                ["with_failover"] = Interlocked.Read(ref _withFailover),
                ["incidents"] = Incidents,
                ["incident_write_failures"] = IncidentWriteFailures,
                ["input_tokens"] = Interlocked.Read(ref _inputTokens),
                ["output_tokens"] = Interlocked.Read(ref _outputTokens)
            },
            ["requests"] = window.Requests,
            ["latency_ms"] = window.Latency,
            ["tokens"] = window.Tokens,
            ["cost_usd"] = window.Cost,
            ["by_provider"] = window.ByProvider,
            ["by_model"] = window.ByModel,
            ["by_hour"] = window.ByHour,
            ["bucket_seconds"] = window.BucketSeconds,
            ["incident_summary"] = window.Incidents,
            ["recent"] = window.Recent
        };
    }
}

/// <summary>
/// One pass over the ledger and incident files for a trailing window, reduced
/// to the aggregates <c>GET /stats</c> and the dashboard report.
/// </summary>
/// <remarks>
/// Rotation names each file for its own UTC day, so a dated file older than
/// the window cannot hold an in-window row: it is skipped without being read,
/// and because the files arrive newest-first the first such file ends the
/// walk. That keeps the cost proportional to the window, not to the retained
/// history — the same bound <see cref="QuotaTracker"/>'s startup replay uses.
/// <para>
/// A line that will not parse is skipped rather than fatal: the ledger is
/// append-only and a process killed mid-write can leave one torn line, which
/// must not make the whole window unreadable.
/// </para>
/// </remarks>
public sealed class ReplayWindow
{
    /// <summary>Request counts over the window.</summary>
    public Dictionary<string, object?> Requests { get; private set; } = new();

    /// <summary>Latency percentiles in milliseconds, exact over the window's rows.</summary>
    public Dictionary<string, object?> Latency { get; private set; } = new();

    /// <summary>Token totals over the window.</summary>
    public Dictionary<string, object?> Tokens { get; private set; } = new();

    /// <summary>Cost totals in USD over the window.</summary>
    public Dictionary<string, object?> Cost { get; private set; } = new();

    /// <summary>Per-provider breakdown, busiest first.</summary>
    public List<Dictionary<string, object?>> ByProvider { get; private set; } = new();

    /// <summary>Per-model breakdown, busiest first.</summary>
    public List<Dictionary<string, object?>> ByModel { get; private set; } = new();

    /// <summary>
    /// Time buckets across the whole window, oldest first, including the
    /// empty ones — a continuous axis, not a list of the buckets that
    /// happened to have rows. <see cref="BucketSeconds"/> says how wide each
    /// one is.
    /// </summary>
    public List<Dictionary<string, object?>> ByHour { get; private set; } = new();

    /// <summary>
    /// Width of one <see cref="ByHour"/> bucket in seconds: an hour for a
    /// short window, widening to six hours and then a day so a long window
    /// does not produce thousands of columns.
    /// </summary>
    public int BucketSeconds { get; private set; } = 3600;

    /// <summary>Incident counts by kind and by provider.</summary>
    public Dictionary<string, object?> Incidents { get; private set; } = new();

    /// <summary>The most recent rows, newest first — served requests and incidents interleaved.</summary>
    public List<Dictionary<string, object?>> Recent { get; private set; } = new();

    /// <summary>How many recent rows <see cref="Recent"/> carries.</summary>
    public const int RecentLimit = 100;

    /// <summary>
    /// Reads and reduces the window.
    /// </summary>
    /// <param name="ledgerDir">Directory holding the JSONL files.</param>
    /// <param name="since">Inclusive UTC lower bound.</param>
    /// <param name="now">Upper bound of the window, for the time axis.</param>
    public static ReplayWindow Read(string ledgerDir, DateTime since, DateTime now)
    {
        var w = new ReplayWindow();
        var agg = new Aggregator(since, now);

        foreach (var row in ReadRows(Ledger.FilesNewestFirst(ledgerDir), "requests", since))
            agg.AddRequest(row);
        foreach (var row in ReadRows(IncidentLog.FilesNewestFirst(ledgerDir), "incidents", since))
            agg.AddIncident(row);

        agg.Finish(w);
        return w;
    }

    // Walks the files newest-first, stopping at the first dated file whose own
    // UTC day precedes the window. Yields parsed roots; unparseable lines are
    // skipped.
    private static IEnumerable<JsonElement> ReadRows(IEnumerable<string> files, string baseName, DateTime since)
    {
        // The listing itself enumerates the directory, so a ledger directory
        // that does not exist yet throws here rather than at the first read.
        // A gateway that has not served a request is the ordinary case on a
        // fresh install, and it must read as an empty window, not an error.
        List<string> listed;
        try { listed = files.ToList(); }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var file in listed)
        {
            if (JsonlLog.TryParseDatedName(baseName, Path.GetFileName(file), out var fileDate)
                && fileDate < since.Date)
                yield break;

            IEnumerable<string> lines;
            try { lines = File.ReadLines(file); }
            // A file pruned or rotated between the listing and the read is not
            // an error: the window simply does not include it.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (JsonException) { continue; }
                if (root.ValueKind == JsonValueKind.Object) yield return root;
            }
        }
    }

    // Mutable reduction state, kept out of the public surface.
    private sealed class Aggregator(DateTime since, DateTime now)
    {
        private readonly List<int> _latencies = new();
        private readonly Dictionary<string, Bucket> _providers = new();
        private readonly Dictionary<string, Bucket> _models = new();
        private readonly Dictionary<string, int> _incidentKinds = new();
        private readonly Dictionary<string, int> _incidentProviders = new();
        // Requests per provider that the ledger marked subscription-billed.
        // Kept per provider rather than as one total because the split the
        // dashboard draws needs to know which provider's requests were free.
        private readonly Dictionary<string, int> _subscriptionByProvider = new();
        private readonly Dictionary<DateTime, HourBucket> _hours = new();
        private readonly List<(DateTime Ts, Dictionary<string, object?> Row)> _recent = new();
        private int _total, _classifier, _dryRun, _withFailover, _streaming, _estimatedRows, _subscriptionRows;
        private long _inputTokens, _outputTokens, _cacheRead, _cacheWrite;
        private double _costActual, _costEstimated;
        private int _incidentTotal;

        private sealed class Bucket
        {
            public int Requests;
            public int Failovers;
            public double Cost;
            public long InputTokens;
            public long OutputTokens;
            public readonly List<int> Latencies = new();
            public string? Provider;
            public DateTime LastSeen;
        }

        private sealed class HourBucket
        {
            public int Requests;
            public double Cost;
            public int Incidents;
            public long InputTokens;
            public long OutputTokens;
        }

        public void AddRequest(JsonElement row)
        {
            if (!TryTs(row, since, out var ts)) return;
            var model = Str(row, "model") ?? "";
            var provider = Str(row, "provider") ?? "";
            var reason = Str(row, "reason") ?? "";
            var latency = Int(row, "latency_ms") ?? 0;
            var inTok = Int(row, "input_tokens") ?? 0;
            var outTok = Int(row, "output_tokens") ?? 0;
            var costActual = Dbl(row, "cost_actual");
            var costEst = Dbl(row, "cost_est") ?? 0;
            var failovers = Arr(row, "failovers");
            var isDryRun = reason.StartsWith("dry-run", StringComparison.Ordinal);

            _total++;
            if (Bool(row, "classifier")) _classifier++;
            if (isDryRun) _dryRun++;
            if (failovers.Count > 0) _withFailover++;
            if (Bool(row, "tokens_estimated")) _estimatedRows++;
            if (Str(row, "billing") == "subscription")
            {
                _subscriptionRows++;
                if (provider.Length > 0)
                    _subscriptionByProvider[provider] = _subscriptionByProvider.GetValueOrDefault(provider) + 1;
            }
            // output_tokens null means the upstream reported none, which only
            // happens on a non-streaming reply; a streaming relay always
            // closes with a count.
            if (row.TryGetProperty("output_tokens", out var ot) && ot.ValueKind != JsonValueKind.Null) _streaming++;

            _inputTokens += inTok;
            _outputTokens += outTok;
            _cacheRead += Int(row, "cache_read_tokens") ?? 0;
            _cacheWrite += Int(row, "cache_write_tokens") ?? 0;
            _costActual += costActual ?? 0;
            _costEstimated += costEst;
            // A dry run measures no latency worth ranking: it never called out.
            if (!isDryRun) _latencies.Add(latency);

            if (provider.Length > 0) Tally(_providers, provider, null, latency, costActual ?? 0, inTok, outTok, failovers.Count, ts, isDryRun);
            if (model.Length > 0) Tally(_models, model, provider, latency, costActual ?? 0, inTok, outTok, failovers.Count, ts, isDryRun);

            var hour = BucketStart(ts);
            var hb = _hours.TryGetValue(hour, out var h) ? h : _hours[hour] = new HourBucket();
            hb.Requests++;
            hb.Cost += costActual ?? 0;
            hb.InputTokens += inTok;
            hb.OutputTokens += outTok;

            Remember(ts, new Dictionary<string, object?>
            {
                ["type"] = "request",
                ["ts"] = ts.ToString("o"),
                ["model"] = model,
                ["provider"] = provider,
                ["reason"] = reason,
                ["billing"] = Str(row, "billing"),
                ["classifier"] = Bool(row, "classifier"),
                ["latency_ms"] = latency,
                ["input_tokens"] = inTok,
                ["output_tokens"] = row.TryGetProperty("output_tokens", out var o) && o.ValueKind != JsonValueKind.Null ? outTok : null,
                ["cache_read_tokens"] = Int(row, "cache_read_tokens"),
                ["cost_actual"] = costActual,
                ["cost_est"] = costEst,
                ["price_tier"] = Str(row, "price_tier"),
                ["failovers"] = failovers,
                ["session"] = Str(row, "session"),
                ["switched_from"] = Str(row, "switched_from"),
                ["request_id"] = Str(row, "request_id")
            });
        }

        public void AddIncident(JsonElement row)
        {
            if (!TryTs(row, since, out var ts)) return;
            var kind = Str(row, "kind") ?? "unknown";
            var provider = Str(row, "provider");

            _incidentTotal++;
            _incidentKinds[kind] = _incidentKinds.GetValueOrDefault(kind) + 1;
            if (!string.IsNullOrEmpty(provider))
                _incidentProviders[provider] = _incidentProviders.GetValueOrDefault(provider) + 1;

            var hour = BucketStart(ts);
            var hb = _hours.TryGetValue(hour, out var h) ? h : _hours[hour] = new HourBucket();
            hb.Incidents++;

            Remember(ts, new Dictionary<string, object?>
            {
                ["type"] = "incident",
                ["ts"] = ts.ToString("o"),
                ["kind"] = kind,
                ["provider"] = provider,
                ["model"] = Str(row, "model"),
                ["status"] = Int(row, "status"),
                ["retry_after_seconds"] = Int(row, "retry_after_seconds"),
                ["cooldown_seconds"] = Int(row, "cooldown_seconds"),
                ["detail"] = Str(row, "detail"),
                ["classifier"] = Bool(row, "classifier"),
                ["attempt"] = Int(row, "attempt"),
                ["failovers"] = Arr(row, "failovers"),
                ["request_id"] = Str(row, "request_id")
            });
        }

        public void Finish(ReplayWindow w)
        {
            _latencies.Sort();
            w.Requests = new Dictionary<string, object?>
            {
                ["total"] = _total,
                ["classifier"] = _classifier,
                ["dry_run"] = _dryRun,
                ["streaming"] = _streaming,
                ["with_failover"] = _withFailover
            };
            w.Latency = new Dictionary<string, object?>
            {
                ["samples"] = _latencies.Count,
                ["p50"] = Percentile(_latencies, 0.50),
                ["p90"] = Percentile(_latencies, 0.90),
                ["p95"] = Percentile(_latencies, 0.95),
                ["p99"] = Percentile(_latencies, 0.99),
                ["max"] = _latencies.Count > 0 ? _latencies[^1] : null
            };
            w.Tokens = new Dictionary<string, object?>
            {
                ["input"] = _inputTokens,
                ["output"] = _outputTokens,
                ["cache_read"] = _cacheRead,
                ["cache_write"] = _cacheWrite,
                ["input_estimated_rows"] = _estimatedRows
            };
            w.Cost = new Dictionary<string, object?>
            {
                ["actual"] = Math.Round(_costActual, 6),
                ["estimated"] = Math.Round(_costEstimated, 6),
                ["subscription_rows"] = _subscriptionRows
            };
            w.ByProvider = Rank(_providers, "provider");
            w.ByModel = Rank(_models, "model");
            var empty = new HourBucket();
            w.BucketSeconds = (int)BucketSize.TotalSeconds;
            w.ByHour = AllBuckets().Select(at =>
            {
                var b = _hours.TryGetValue(at, out var found) ? found : empty;
                return new Dictionary<string, object?>
                {
                    ["hour"] = at.ToString("o"),
                    ["requests"] = b.Requests,
                    ["incidents"] = b.Incidents,
                    ["cost_usd"] = Math.Round(b.Cost, 6),
                    ["input_tokens"] = b.InputTokens,
                    ["output_tokens"] = b.OutputTokens
                };
            }).ToList();
            w.Incidents = new Dictionary<string, object?>
            {
                ["total"] = _incidentTotal,
                ["by_kind"] = _incidentKinds.OrderByDescending(kv => kv.Value)
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
                ["by_provider"] = _incidentProviders.OrderByDescending(kv => kv.Value)
                    .ToDictionary(kv => kv.Key, kv => kv.Value)
            };
            w.Recent = _recent.OrderByDescending(r => r.Ts).Take(RecentLimit).Select(r => r.Row).ToList();
        }

        private void Remember(DateTime ts, Dictionary<string, object?> row)
        {
            _recent.Add((ts, row));
            // Trim well above the limit rather than on every add: the files are
            // walked newest-first, so an early trim would be sorting the same
            // head repeatedly.
            if (_recent.Count > RecentLimit * 8)
            {
                var kept = _recent.OrderByDescending(r => r.Ts).Take(RecentLimit).ToList();
                _recent.Clear();
                _recent.AddRange(kept);
            }
        }

        private static void Tally(Dictionary<string, Bucket> into, string key, string? provider, int latency,
            double cost, int inTok, int outTok, int failovers, DateTime ts, bool isDryRun)
        {
            var b = into.TryGetValue(key, out var found) ? found : into[key] = new Bucket();
            b.Requests++;
            b.Cost += cost;
            b.InputTokens += inTok;
            b.OutputTokens += outTok;
            if (failovers > 0) b.Failovers++;
            if (!isDryRun) b.Latencies.Add(latency);
            if (provider is not null) b.Provider = provider;
            if (ts > b.LastSeen) b.LastSeen = ts;
        }

        private List<Dictionary<string, object?>> Rank(Dictionary<string, Bucket> buckets, string keyName) =>
            buckets.OrderByDescending(kv => kv.Value.Requests).Select(kv =>
            {
                var b = kv.Value;
                b.Latencies.Sort();
                var row = new Dictionary<string, object?>
                {
                    [keyName] = kv.Key,
                    ["requests"] = b.Requests,
                    ["with_failover"] = b.Failovers,
                    ["cost_usd"] = Math.Round(b.Cost, 6),
                    ["input_tokens"] = b.InputTokens,
                    ["output_tokens"] = b.OutputTokens,
                    ["latency_p50_ms"] = Percentile(b.Latencies, 0.50),
                    ["latency_p95_ms"] = Percentile(b.Latencies, 0.95),
                    ["last_seen"] = b.LastSeen == default ? null : b.LastSeen.ToString("o"),
                    ["subscription_requests"] = keyName == "provider"
                        ? _subscriptionByProvider.GetValueOrDefault(kv.Key) : 0
                };
                if (b.Provider is not null) row["provider"] = b.Provider;
                return row;
            }).ToList();

        // Bucket width, chosen from the window length so the axis stays
        // readable: hours for a day or two, days once the window is long
        // enough that 24 columns per day would be unreadable anyway.
        private TimeSpan BucketSize =>
            (now - since).TotalDays <= 2 ? TimeSpan.FromHours(1)
            : (now - since).TotalDays <= 14 ? TimeSpan.FromHours(6)
            : TimeSpan.FromDays(1);

        private DateTime BucketStart(DateTime ts)
        {
            var size = BucketSize;
            if (size >= TimeSpan.FromDays(1)) return ts.Date;
            var hours = (int)size.TotalHours;
            return new DateTime(ts.Year, ts.Month, ts.Day, ts.Hour / hours * hours, 0, 0, DateTimeKind.Utc);
        }

        // Every bucket across the window, including the empty ones. Without
        // this the chart plots only buckets that happened to have rows, so two
        // adjacent columns can be months apart while looking adjacent — the
        // axis would be a list of events, not a timeline.
        private IEnumerable<DateTime> AllBuckets()
        {
            var size = BucketSize;
            var at = BucketStart(since);
            var end = BucketStart(now);
            // Guard against a pathological window producing an unbounded axis.
            for (var n = 0; at <= end && n < 4000; n++, at = at.Add(size))
                yield return at;
        }
    }

    /// <summary>
    /// Nearest-rank percentile over an already-sorted sample; null when empty.
    /// Exact, not estimated — the window is a bounded number of rows, so there
    /// is no reason to reach for a reservoir.
    /// </summary>
    /// <param name="sorted">Ascending samples.</param>
    /// <param name="q">Quantile in 0..1.</param>
    public static int? Percentile(List<int> sorted, double q)
    {
        if (sorted.Count == 0) return null;
        var rank = (int)Math.Ceiling(q * sorted.Count) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }

    private static bool TryTs(JsonElement row, DateTime since, out DateTime ts)
    {
        ts = default;
        return row.TryGetProperty("ts", out var t)
            && DateTime.TryParse(t.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal
                | System.Globalization.DateTimeStyles.AssumeUniversal, out ts)
            && ts >= since;
    }

    private static string? Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static double? Dbl(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static bool Bool(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> Arr(JsonElement row, string name)
    {
        var list = new List<string>();
        if (row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string s) list.Add(s);
        return list;
    }
}

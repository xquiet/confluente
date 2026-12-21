// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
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
    /// A truncated SHA-256 of the passthrough OAuth bearer (8 hex chars, 32
    /// bits), when one was forwarded; null otherwise. Never the raw token.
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

    /// <summary>
    /// Per-request correlation id (8 hex chars): joins this row to the console
    /// line and to the incident rows the same request raised. A nullable
    /// addition, so <see cref="SchemaVersion"/> stays put.
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// Prompt tokens the upstream served from its prefix cache (Anthropic
    /// <c>cache_read_input_tokens</c>, OpenAI <c>cached_tokens</c>, DeepSeek
    /// <c>prompt_cache_hit_tokens</c>). Null when the provider reports none —
    /// distinct from a reported zero. Nullable addition: schema stays 1.
    /// </summary>
    public int? CacheReadTokens { get; init; }

    /// <summary>
    /// Prompt tokens this request wrote to the upstream cache (Anthropic
    /// <c>cache_creation_input_tokens</c>). Null when not reported.
    /// </summary>
    public int? CacheWriteTokens { get; init; }

    /// <summary>
    /// Conversation digest (8 hex chars, from <see cref="SessionTracker.Key"/>):
    /// groups the rows of one session without recording any content. Null for
    /// classifier rows and dry runs.
    /// </summary>
    public string? Session { get; init; }

    /// <summary>
    /// The model that served this session's previous request, when it differs
    /// from <see cref="Model"/> and was recent enough for its cache to matter;
    /// null when the session stayed put or is new. Marks a handoff.
    /// </summary>
    public string? SwitchedFrom { get; init; }

    /// <summary>
    /// Prompt tokens the router presumed warm in this model's cache when it
    /// picked it (session affinity); 0 when affinity was off or did not apply.
    /// Compare with <see cref="CacheReadTokens"/> to see whether the belief held.
    /// </summary>
    public int WarmTokens { get; init; }
}

/// <summary>
/// One append-only line log on disk: a current file plus dated rotations
/// (<c>&lt;base&gt;.jsonl</c> and <c>&lt;base&gt;-YYYY-MM-DD.jsonl</c>; the
/// text log sink uses the same rules with <c>.log</c>).
/// Extracted from what used to live inside <see cref="Ledger"/> so the
/// incident log reuses the exact same rotation, pruning and file-mode rules
/// instead of carrying a copy that would drift.
/// </summary>
/// <remarks>
/// The current file rolls over when its last write fell on a prior UTC day.
/// The last-write time is what a new entry would collide with, so it is the
/// correct rollover signal — and unlike a day-of-write field it survives a
/// restart, since the file on disk records when it was actually written.
/// </remarks>
public sealed class JsonlLog
{
    private const string DefaultExtension = ".jsonl";

    private readonly string _dir;
    private readonly string _baseName;
    private readonly string _extension;
    private readonly string _currentName;
    private readonly string _datedPrefix;
    private readonly int _retentionDays;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new();

    /// <summary>
    /// Opens the log directory, creating it if needed, and prunes rotated
    /// files past their retention.
    /// </summary>
    /// <param name="dir">Absolute path of the log directory.</param>
    /// <param name="baseName">File base name without extension, e.g. <c>requests</c>.</param>
    /// <param name="retentionDays">
    /// Days of rotated files to keep; <c>0</c> disables pruning.
    /// </param>
    /// <param name="utcNow">Clock override for tests; defaults to <see cref="DateTime.UtcNow"/>.</param>
    /// <param name="extension">File extension including the dot; <c>.jsonl</c> by default.</param>
    /// <param name="restrictDir">
    /// Set the directory owner-only. True for the ledger directory the
    /// gateway owns; false for a directory the user named for a text log,
    /// whose mode is theirs to choose (the files are still 0600).
    /// </param>
    public JsonlLog(string dir, string baseName, int retentionDays = 0, Func<DateTime>? utcNow = null,
        string extension = DefaultExtension, bool restrictDir = true)
    {
        _dir = dir;
        _baseName = baseName;
        _extension = extension;
        _currentName = baseName + extension;
        _datedPrefix = baseName + "-";
        _retentionDays = retentionDays;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        Directory.CreateDirectory(dir);
        // These files record costs, bearer fingerprints and error details —
        // owner-only, not the umask default, so other local users cannot read
        // them.
        if (restrictDir && OperatingSystem.IsLinux())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Prune();
    }

    /// <summary>
    /// Appends one line, rotating the current file to a dated name first when
    /// the UTC day has rolled over. Thread-safe.
    /// </summary>
    public void Append(string line)
    {
        lock (_lock)
        {
            Rotate();
            var path = Path.Combine(_dir, _currentName);
            File.AppendAllText(path, line + "\n");
            // Owner-only file as well: the directory mode already shields it,
            // but a file copied out of the directory must not take readable
            // history with it.
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private void Rotate()
    {
        var current = Path.Combine(_dir, _currentName);
        if (!File.Exists(current)) return;
        var lastWrite = File.GetLastWriteTimeUtc(current);
        var day = Day(lastWrite);
        var today = Day(_utcNow());
        if (day == today) return;

        var dated = Path.Combine(_dir, _datedPrefix + day + _extension);
        if (File.Exists(dated))
        {
            // A dated file for that day already exists (e.g. a manual rotation
            // earlier): append rather than clobber. The current file must be
            // removed after its content is moved, or every line would live in
            // both files and the startup replay would double-count it.
            File.AppendAllText(dated, File.ReadAllText(current));
            File.Delete(current);
        }
        else
            File.Move(current, dated);
        Prune();
    }

    private void Prune()
    {
        if (_retentionDays <= 0) return;
        var cutoff = _utcNow().Date.AddDays(-_retentionDays);
        foreach (var file in Directory.EnumerateFiles(_dir, _datedPrefix + "*" + _extension))
        {
            if (TryParseDatedName(_baseName, Path.GetFileName(file), out var date, _extension) && date < cutoff)
                File.Delete(file);
        }
    }

    /// <summary>
    /// Parses the date out of a <c>&lt;baseName&gt;-YYYY-MM-DD.jsonl</c> file
    /// name. Returns false for anything else — the current file, a legacy
    /// monthly <c>requests-YYYY-MM.jsonl</c>, or a foreign name — so callers
    /// read it in full rather than skip it.
    /// </summary>
    public static bool TryParseDatedName(string baseName, string fileName, out DateTime date,
        string extension = DefaultExtension)
    {
        date = default;
        if (!fileName.EndsWith(extension, StringComparison.Ordinal)) return false;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (!stem.StartsWith(baseName + "-", StringComparison.Ordinal)) return false;
        var middle = stem.Substring(baseName.Length + 1);
        return DateTime.TryParseExact(middle, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    /// <summary>
    /// The log files, newest first: the current file followed by dated files
    /// in descending order. The current file has no date and is always newest;
    /// ISO dates sort correctly as strings.
    /// </summary>
    public static IEnumerable<string> FilesNewestFirst(string dir, string baseName)
    {
        var current = Path.Combine(dir, baseName + DefaultExtension);
        if (File.Exists(current)) yield return current;
        foreach (var file in Directory.EnumerateFiles(dir, baseName + "-*" + DefaultExtension)
                     .OrderByDescending(f => f, StringComparer.Ordinal))
            yield return file;
    }

    private static string Day(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// Append-only request ledger: one JSON line per served request, written to
/// <c>requests.jsonl</c> in the configured ledger directory. Rotation,
/// pruning and file modes live in <see cref="JsonlLog"/>.
/// </summary>
/// <remarks>
/// Files older than <see cref="GatewaySettings.LedgerRetentionDays"/> are
/// pruned at startup and on each rollover.
/// </remarks>
public sealed class Ledger
{
    // snake_case, and nulls written explicitly: a consumer should see
    // "output_tokens": null rather than have to guess why a key is absent.
    // Shared with the incident log so both files read alike.
    internal static readonly JsonSerializerOptions LineFormat = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly JsonlLog _log;

    /// <summary>
    /// Opens the ledger directory, creating it if needed, and prunes rotated
    /// files past their retention.
    /// </summary>
    /// <param name="dir">Absolute path of the ledger directory.</param>
    /// <param name="retentionDays">
    /// Days of rotated files to keep; <c>0</c> disables pruning.
    /// </param>
    /// <param name="utcNow">Clock override for tests; defaults to <see cref="DateTime.UtcNow"/>.</param>
    public Ledger(string dir, int retentionDays = 0, Func<DateTime>? utcNow = null)
    {
        _log = new JsonlLog(dir, "requests", retentionDays, utcNow);
    }

    /// <summary>
    /// Called with each row as it is appended. <see cref="Metrics"/> subscribes
    /// so its process counters count exactly what reached the file.
    /// </summary>
    /// <remarks>
    /// An observer here rather than a counter call at each write site: the
    /// gateway appends rows from three paths (dry run, classifier, served
    /// request), and a fourth added later would silently go uncounted. The
    /// callback runs inside the append, so it must not throw and must not
    /// block — <see cref="Metrics.RecordServed"/> only touches interlocked
    /// scalars.
    /// </remarks>
    public Action<LedgerEntry>? OnAppend { get; set; }

    /// <summary>
    /// Serializes <paramref name="entry"/> as one JSON line and appends it to
    /// the current file, rotating it to a dated file first when the UTC day
    /// has rolled over. Thread-safe.
    /// </summary>
    public void Append(LedgerEntry entry)
    {
        _log.Append(Serialize(entry));
        OnAppend?.Invoke(entry);
    }

    /// <summary>
    /// The ledger files, newest first: the current <c>requests.jsonl</c>
    /// followed by dated files in descending order.
    /// </summary>
    public static IEnumerable<string> FilesNewestFirst(string dir) => JsonlLog.FilesNewestFirst(dir, "requests");

    /// <summary>
    /// Parses the date out of a <c>requests-YYYY-MM-DD.jsonl</c> file name.
    /// Returns false for anything else — the current file, a legacy monthly
    /// <c>requests-YYYY-MM.jsonl</c>, or a foreign name — so callers read it
    /// in full rather than skip it.
    /// </summary>
    public static bool TryParseDatedName(string fileName, out DateTime date) =>
        JsonlLog.TryParseDatedName("requests", fileName, out date);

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

    /// <summary>
    /// First 8 hex characters of <see cref="Sha256"/> — a stable per-session
    /// identifier with 32 bits of entropy, enough to tell two sessions apart
    /// in the ledger without persisting a full 256-bit hash of the bearer.
    /// </summary>
    public static string Fingerprint(string value) => Sha256(value)[..8];
}

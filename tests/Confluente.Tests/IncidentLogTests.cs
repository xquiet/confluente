// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Xunit;

namespace Confluente.Tests;

public class IncidentLogTests
{
    private static readonly DateTime T0 = new(2026, 9, 26, 12, 0, 0, DateTimeKind.Utc);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-incidents-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static JsonElement Line(IncidentEntry e) =>
        JsonDocument.Parse(IncidentLog.Serialize(e)).RootElement;

    [Fact]
    public void SerializesSnakeCaseWithExplicitNulls()
    {
        var json = Line(new IncidentEntry
        {
            Ts = "2026-09-26T12:00:00.0000000Z",
            Kind = "upstream_error",
            Provider = "zai",
            Model = "glm-5.3",
            Status = 429,
            RetryAfterSeconds = 60,
            RequestId = "ab12cd34"
        });
        Assert.Equal("upstream_error", json.GetProperty("kind").GetString());
        Assert.Equal("zai", json.GetProperty("provider").GetString());
        Assert.Equal("glm-5.3", json.GetProperty("model").GetString());
        Assert.Equal(429, json.GetProperty("status").GetInt32());
        Assert.Equal(60, json.GetProperty("retry_after_seconds").GetInt32());
        Assert.Equal("ab12cd34", json.GetProperty("request_id").GetString());
        Assert.Equal(IncidentEntry.SchemaVersion, json.GetProperty("schema").GetInt32());
        // Same invariant as the ledger: nulls are written, never omitted, so a
        // consumer cannot mistake "not applicable" for "provider sent none".
        foreach (var name in new[] { "cooldown_seconds", "detail" })
        {
            Assert.True(json.TryGetProperty(name, out var v), $"missing field: {name}");
            Assert.Equal(JsonValueKind.Null, v.ValueKind);
        }
    }

    [Fact]
    public void AppendWritesOneLinePerIncident()
    {
        var dir = TempDir();
        var log = new IncidentLog(dir, 0, enabled: true, () => T0);
        var a = new IncidentEntry { Ts = "t1", Kind = "failover", Provider = "deepseek" };
        var b = new IncidentEntry { Ts = "t2", Kind = "upstream_error", Provider = "deepseek", Status = 500 };
        log.Append(a);
        // Rotation keys on the file's real mtime: pin it to the fake clock's
        // day, or on any other date the second append rotates the first line
        // away to a dated file.
        File.SetLastWriteTimeUtc(Path.Combine(dir, "incidents.jsonl"), T0);
        log.Append(b);

        var lines = File.ReadAllLines(Path.Combine(dir, "incidents.jsonl"));
        Assert.Equal(new[] { IncidentLog.Serialize(a), IncidentLog.Serialize(b) }, lines);
        Assert.Equal(0, log.WriteFailures);
    }

    [Fact]
    public void RotatesToDatedFileAtMidnight()
    {
        var dir = TempDir();
        var now = T0;
        var log = new IncidentLog(dir, 0, utcNow: () => now);
        log.Append(new IncidentEntry { Ts = "26a", Kind = "failover" });
        // Pin the file mtime to the fake clock's day — what a genuine
        // midnight rollover sees.
        File.SetLastWriteTimeUtc(Path.Combine(dir, "incidents.jsonl"), now);

        now = new DateTime(2026, 9, 27, 0, 30, 0, DateTimeKind.Utc);
        log.Append(new IncidentEntry { Ts = "27a", Kind = "failover" });

        var dated = Path.Combine(dir, "incidents-2026-09-26.jsonl");
        var current = Path.Combine(dir, "incidents.jsonl");
        Assert.True(File.Exists(dated), "prior day should rotate to a dated file");
        Assert.True(File.Exists(current), "a fresh current file should begin");
        Assert.Single(File.ReadLines(dated));
        Assert.Single(File.ReadLines(current));
    }

    [Fact]
    public void PrunesFilesOlderThanRetention()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "incidents-2026-08-01.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "incidents-2026-09-25.jsonl"), "{}\n");
        _ = new IncidentLog(dir, retentionDays: 7, utcNow: () => T0);
        // 2026-08-01 is 56 days old — gone; 2026-09-25 is 1 day old — kept.
        Assert.False(File.Exists(Path.Combine(dir, "incidents-2026-08-01.jsonl")));
        Assert.True(File.Exists(Path.Combine(dir, "incidents-2026-09-25.jsonl")));
    }

    [Fact]
    public void DisabledWritesNothing()
    {
        var dir = TempDir();
        var log = new IncidentLog(dir, 0, enabled: false, utcNow: () => T0);
        log.Append(new IncidentEntry { Ts = "t", Kind = "failover" });
        Assert.False(File.Exists(Path.Combine(dir, "incidents.jsonl")));
        Assert.Equal(0, log.WriteFailures);
    }

    [Fact]
    public void WriteFailureIsSwallowedAndCounted()
    {
        // The incident write is bookkeeping: a lost directory (full disk,
        // manual cleanup) must never fail the request it describes.
        var dir = TempDir();
        var log = new IncidentLog(dir, 0, utcNow: () => T0);
        Directory.Delete(dir, recursive: true);
        log.Append(new IncidentEntry { Ts = "t", Kind = "failover" });
        Assert.Equal(1, log.WriteFailures);
    }

    [Fact]
    public void DatedNameParsingIsBaseNameSpecific()
    {
        Assert.True(IncidentLog.TryParseDatedName("incidents-2026-09-26.jsonl", out var d));
        Assert.Equal(new DateTime(2026, 9, 26), d);
        Assert.False(IncidentLog.TryParseDatedName("incidents.jsonl", out _));
        Assert.False(IncidentLog.TryParseDatedName("requests-2026-09-26.jsonl", out _));
        Assert.False(IncidentLog.TryParseDatedName("foreign.jsonl", out _));
    }

    [Fact]
    public void FilesNewestFirstOrdersCurrentThenDatedDescending()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "incidents.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "incidents-2026-09-24.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "incidents-2026-09-25.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(dir, "requests.jsonl"), "{}\n"); // foreign base — ignored
        var files = IncidentLog.FilesNewestFirst(dir).Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "incidents.jsonl", "incidents-2026-09-25.jsonl", "incidents-2026-09-24.jsonl" }, files);
    }

    [Fact]
    public void FilesAreOwnerOnly()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = TempDir();
        var log = new IncidentLog(dir, 0, utcNow: () => T0);
        log.Append(new IncidentEntry { Ts = "t", Kind = "failover" });
        var mode = File.GetUnixFileMode(Path.Combine(dir, "incidents.jsonl"));
        const UnixFileMode groupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        Assert.Equal(UnixFileMode.None, mode & groupOrOther);
    }
}

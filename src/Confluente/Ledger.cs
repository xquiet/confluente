using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Confluente;

// Minimal M0 ledger: one JSONL line per request. /stats and drift
// reconciliation arrive with the price store (M1/M2).
public sealed class Ledger
{
    private readonly string _dir;
    private readonly object _lock = new();

    public Ledger(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    public void Append(object entry)
    {
        lock (_lock)
            File.AppendAllText(Path.Combine(_dir, "requests.jsonl"), JsonSerializer.Serialize(entry) + "\n");
    }

    // Passthrough bearer tokens are recorded as fingerprints only — the raw
    // value never reaches a log (same invariant as provider keys).
    public static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

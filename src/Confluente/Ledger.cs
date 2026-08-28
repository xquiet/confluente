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
}

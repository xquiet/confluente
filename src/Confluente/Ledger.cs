// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Confluente;

/// <summary>
/// Append-only request ledger: one JSON line per served request, written to
/// <c>requests.jsonl</c> in the configured ledger directory.
/// </summary>
/// <remarks>
/// Minimal M0 implementation — <c>/stats</c> and drift reconciliation arrive
/// with the price store (M1/M2). <see cref="QuotaTracker"/> replays this file
/// on startup to rebuild its rolling subscription-usage windows, so the
/// <c>billing</c>, <c>model</c> and <c>ts</c> fields are load-bearing.
/// </remarks>
public sealed class Ledger
{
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
    /// Thread-safe. Callers pass an anonymous object carrying the routing
    /// decision, token counts, cost estimate and latency of one request.
    /// </summary>
    public void Append(object entry)
    {
        lock (_lock)
            File.AppendAllText(Path.Combine(_dir, "requests.jsonl"), JsonSerializer.Serialize(entry) + "\n");
    }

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

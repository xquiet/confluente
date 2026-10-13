// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Text.Json;
using Confluente.Wire;

namespace Confluente;

/// <summary>
/// Recognizes "the same conversation" across requests without reading it, and
/// remembers which model served it last.
/// </summary>
/// <remarks>
/// Claude Code is stateless on the wire — every call re-sends the whole
/// history — so a conversation is identified by what never changes in it: the
/// system prompt and the first message, plus the caller's credential
/// fingerprint to keep two users apart. Only a truncated hash is derived and
/// kept; no content is stored, which preserves the routing invariant that the
/// gateway never acts on what the user typed.
/// <para>
/// Today this feeds the ledger (<c>session</c>, <c>switched_from</c>) so
/// model handoffs and their re-prefill cost can be measured. It is the base
/// the affinity table of <c>plans/context-handoff.md</c> builds on.
/// </para>
/// </remarks>
public sealed class SessionTracker
{
    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNow;
    private readonly ConcurrentDictionary<string, (string Model, DateTime Ts)> _last = new();

    /// <param name="capacity">Max sessions remembered; the oldest are evicted past it.</param>
    /// <param name="ttl">How long a session's last model is remembered.</param>
    /// <param name="utcNow">Clock override for tests.</param>
    public SessionTracker(int capacity = 256, TimeSpan? ttl = null, Func<DateTime>? utcNow = null)
    {
        _capacity = Math.Max(1, capacity);
        _ttl = ttl ?? TimeSpan.FromMinutes(30);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Derives the session digest (8 hex chars) for a request, or null when
    /// there is no stable prefix to hash (no messages).
    /// </summary>
    /// <param name="req">The incoming request.</param>
    /// <param name="credential">The caller's bearer or token; hashed, never kept.</param>
    public static string? Key(AnthropicRequest req, string? credential)
    {
        if (req.Messages.Count == 0) return null;
        var system = req.System is JsonElement s ? s.GetRawText() : "";
        var first = req.Messages[0].Content.GetRawText();
        return Ledger.Fingerprint(string.Join('\u001f', Ledger.Fingerprint(credential ?? ""), system, first));
    }

    /// <summary>
    /// Records that <paramref name="model"/> served <paramref name="session"/>
    /// and returns the model that served it before, when that was a
    /// different one still inside the TTL; null otherwise.
    /// </summary>
    public string? Record(string? session, string model)
    {
        if (session == null) return null;
        var now = _utcNow();
        string? previous = null;
        if (_last.TryGetValue(session, out var prev) && now - prev.Ts <= _ttl && prev.Model != model)
            previous = prev.Model;
        _last[session] = (model, now);
        if (_last.Count > _capacity) Evict(now);
        return previous;
    }

    private void Evict(DateTime now)
    {
        foreach (var kv in _last.OrderBy(k => k.Value.Ts).Take(_last.Count - _capacity + _capacity / 8))
            _last.TryRemove(kv.Key, out _);
    }
}

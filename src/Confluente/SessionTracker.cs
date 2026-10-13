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
    private const int ModelsPerSession = 4;

    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new();
    // Per session: the models that recently served it, newest first, each
    // with when and how large a prompt (tokens) it last processed.
    private readonly Dictionary<string, List<(string Model, DateTime Ts, int PromptTokens)>> _sessions = new();

    /// <param name="capacity">Max sessions remembered; the oldest are evicted past it.</param>
    /// <param name="ttl">How long a session's last model is remembered for <c>switched_from</c>.</param>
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
    /// a prompt of <paramref name="promptTokens"/> tokens, and returns the
    /// model that served the session before when that was a different one
    /// still inside the TTL; null otherwise.
    /// </summary>
    /// <param name="session">Session digest; null is ignored.</param>
    /// <param name="model">Registry id that just served the request.</param>
    /// <param name="promptTokens">
    /// The whole prompt that model processed (cached part included) — the
    /// prefix its provider cache now holds.
    /// </param>
    public string? Record(string? session, string model, int promptTokens = 0)
    {
        if (session == null) return null;
        var now = _utcNow();
        lock (_lock)
        {
            string? previous = null;
            if (!_sessions.TryGetValue(session, out var list))
                _sessions[session] = list = new();
            else if (list.Count > 0 && now - list[0].Ts <= _ttl && list[0].Model != model)
                previous = list[0].Model;
            list.RemoveAll(e => e.Model == model);
            list.Insert(0, (model, now, promptTokens));
            if (list.Count > ModelsPerSession) list.RemoveRange(ModelsPerSession, list.Count - ModelsPerSession);
            if (_sessions.Count > _capacity) Evict();
            return previous;
        }
    }

    /// <summary>
    /// The models whose provider cache for this session is probably still
    /// warm: those that served it within <paramref name="warmFor"/>, with the
    /// prompt size each processed. Empty for an unknown session.
    /// </summary>
    public Dictionary<string, int> Warm(string? session, TimeSpan warmFor)
    {
        var result = new Dictionary<string, int>();
        if (session == null) return result;
        var now = _utcNow();
        lock (_lock)
        {
            if (!_sessions.TryGetValue(session, out var list)) return result;
            foreach (var e in list)
                if (now - e.Ts <= warmFor && e.PromptTokens > 0) result[e.Model] = e.PromptTokens;
        }
        return result;
    }

    // Caller holds the lock. Drops the least recently served sessions, with a
    // little headroom so eviction is not paid on every insert.
    private void Evict()
    {
        var drop = _sessions.Count - _capacity + Math.Max(1, _capacity / 8);
        foreach (var k in _sessions.OrderBy(kv => kv.Value[0].Ts).Take(drop).Select(kv => kv.Key).ToList())
            _sessions.Remove(k);
    }
}

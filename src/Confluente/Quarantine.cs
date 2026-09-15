// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;

namespace Confluente;

/// <summary>
/// A set of keys benched until a deadline, safe for concurrent use.
/// </summary>
/// <remarks>
/// Both trackers need the same thing — "is this model/provider benched right
/// now, and which ones are?" — and both are touched from several requests at
/// once: Claude Code issues parallel tool calls, subagents and background
/// classifier calls that all land on <c>/v1/messages</c> together. A plain
/// <see cref="Dictionary{TKey,TValue}"/> written during another request's
/// enumeration throws <see cref="InvalidOperationException"/> at best and
/// corrupts its bucket chain at worst, so the storage is a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> and every operation goes
/// through this one type.
/// </remarks>
public sealed class Quarantine
{
    private readonly ConcurrentDictionary<string, DateTime> _until = new();

    /// <summary>
    /// Benches <paramref name="key"/> until <paramref name="seconds"/> after
    /// <paramref name="now"/>, extending an existing deadline but never
    /// shortening one — two concurrent failures should not let the shorter
    /// cooldown win.
    /// </summary>
    /// <remarks>
    /// <paramref name="seconds"/> is not floored here: whether zero (or
    /// negative) means "not quarantined at all" or "quarantined for a nominal
    /// instant" differs between callers — <see cref="QuotaTracker"/> treats a
    /// <c>Retry-After: 0</c> as no quarantine, while <see cref="FailureTracker"/>
    /// always wants a real cooldown — so each floors its own input before
    /// calling.
    /// </remarks>
    /// <param name="key">Model id or provider name.</param>
    /// <param name="now">Current UTC time.</param>
    /// <param name="seconds">Cooldown length in seconds.</param>
    public void Bench(string key, DateTime now, int seconds)
    {
        var deadline = now.AddSeconds(seconds);
        _until.AddOrUpdate(key, deadline, (_, existing) => existing > deadline ? existing : deadline);
    }

    /// <summary>True while <paramref name="key"/> is still benched.</summary>
    public bool IsBenched(string key, DateTime now) =>
        _until.TryGetValue(key, out var until) && now < until;

    /// <summary>
    /// The currently benched keys. Entries whose deadline has passed are
    /// dropped as a side effect, so the map cannot grow without bound across a
    /// long-running process.
    /// </summary>
    public HashSet<string> Benched(DateTime now)
    {
        var live = new HashSet<string>();
        foreach (var (key, until) in _until)
        {
            if (now < until) live.Add(key);
            // Remove only the exact expired value: a concurrent Bench may have
            // pushed the deadline out between the read and here.
            else _until.TryRemove(new KeyValuePair<string, DateTime>(key, until));
        }
        return live;
    }

    /// <summary>
    /// Lifts the bench on <paramref name="key"/>, if any.
    /// </summary>
    public void Clear(string key) => _until.TryRemove(key, out _);
}

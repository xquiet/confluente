// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;

namespace Confluente;

/// <summary>
/// Provider-level failure quarantine. After a provider answers N consecutive
/// upstream errors, the router skips every model it serves until the cooldown
/// elapses.
/// </summary>
/// <remarks>
/// Complements the per-model 429 quarantine in <see cref="QuotaTracker"/>,
/// which is keyed on a model throttling itself. This one catches a provider
/// that is broadly sick — an outage, a revoked key, a bad endpoint — where
/// retrying each of its models in turn would just burn requests. A success
/// resets the streak; the cooldown honors <c>Retry-After</c> when the upstream
/// sent one. State is runtime-only and dies with the process.
/// <para>
/// Concurrency: several requests run at once, so the strike counter is a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> and the bench is a
/// <see cref="Quarantine"/>. Strikes are counted under a lock because
/// "increment, and bench on the N-th" must be one atomic decision — two
/// requests failing together would otherwise both read N-1 and neither bench.
/// </para>
/// </remarks>
public sealed class FailureTracker
{
    private readonly int _limit;
    private readonly int _quarantineSeconds;
    private readonly object _strikeLock = new();
    private readonly ConcurrentDictionary<string, int> _consecutive = new();
    private readonly Quarantine _quarantine = new();

    /// <summary>
    /// Creates the tracker.
    /// </summary>
    /// <param name="limit">
    /// Consecutive upstream errors tolerated per provider before quarantine.
    /// <c>0</c> disables tracking entirely.
    /// </param>
    /// <param name="quarantineSeconds">
    /// Cooldown length when the upstream sent no <c>Retry-After</c>.
    /// </param>
    public FailureTracker(int limit, int quarantineSeconds = 60)
    {
        _limit = limit;
        _quarantineSeconds = Math.Max(1, quarantineSeconds);
    }

    /// <summary>
    /// Counts one upstream error against <paramref name="provider"/>. The
    /// <c>limit</c>-th consecutive error benches the provider for the
    /// cooldown — <paramref name="retryAfterSeconds"/> when given, else the
    /// configured default. Returns true when this call benched the provider,
    /// so the caller can raise a quarantine incident exactly when the
    /// quarantine actually tripped.
    /// </summary>
    public bool RecordFailure(string provider, DateTime now, int? retryAfterSeconds = null)
    {
        if (_limit <= 0) return false;
        // "count this strike, and bench on the N-th" is one decision: without
        // the lock two simultaneous failures both read N-1 and neither benches.
        lock (_strikeLock)
        {
            var n = _consecutive.GetValueOrDefault(provider) + 1;
            if (n >= _limit)
            {
                _consecutive.TryRemove(provider, out _);
                // A provider bench is always a real cooldown, even if the
                // upstream sent Retry-After: 0.
                _quarantine.Bench(provider, now, Math.Max(1, retryAfterSeconds ?? _quarantineSeconds));
                return true;
            }
            _consecutive[provider] = n;
            return false;
        }
    }

    /// <summary>
    /// Resets the provider's error streak after a request it served.
    /// </summary>
    public void RecordSuccess(string provider)
    {
        if (_limit <= 0) return;
        _consecutive.TryRemove(provider, out _);
    }

    /// <summary>
    /// Benches the provider immediately for <paramref name="seconds"/>,
    /// bypassing the consecutive-strike limit. Used for credit/token-quota
    /// exhaustion: a single 402 proves the account is empty, so waiting for
    /// <c>limit</c> strikes would only waste failover attempts. Unlike a
    /// strike-built quarantine, a success cannot lift it — only the expiry
    /// can (key rotation re-arms the provider automatically when it elapses).
    /// Deliberately ignores <c>_limit == 0</c>: exhaustion is governed by
    /// <see cref="GatewaySettings.CreditExhaustionSeconds"/>, not the strike
    /// settings.
    /// </summary>
    public void QuarantineProvider(string provider, DateTime now, int seconds)
    {
        lock (_strikeLock)
        {
            _consecutive.TryRemove(provider, out _);
            _quarantine.Bench(provider, now, Math.Max(1, seconds));
        }
    }

    /// <summary>True while <paramref name="provider"/> is benched.</summary>
    public bool IsQuarantined(string provider, DateTime now) =>
        _quarantine.IsBenched(provider, now);

    /// <summary>
    /// The currently quarantined provider names — merged with the per-model
    /// exclusion set before the router runs.
    /// </summary>
    public HashSet<string> QuarantinedProviders(DateTime now) => _quarantine.Benched(now);
}

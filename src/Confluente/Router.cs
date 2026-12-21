// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente.Wire;

namespace Confluente;

/// <summary>
/// The outcome of one routing decision: which model and provider will serve
/// the request, why, and what it is expected to cost.
/// </summary>
public sealed class RouteResult
{
    /// <summary>The selected model.</summary>
    public ModelDef Model { get; init; } = null!;

    /// <summary>The provider that serves <see cref="Model"/>.</summary>
    public ProviderDef Provider { get; init; } = null!;

    /// <summary>
    /// Why this model was chosen: <c>forced</c> (explicit model in the request
    /// body, or a global pin), <c>cheapest</c> (the two-driver ranking),
    /// <c>affinity</c> (the ranking, where a warm session cache changed the
    /// winner), or <c>forced-failover</c> (a forced route whose provider failed over).
    /// Recorded in the ledger.
    /// </summary>
    public string Reason { get; init; } = "";

    /// <summary>
    /// Estimated cost in USD for this request, at the rate in force at routing
    /// time. Zero for subscription-billed requests — the subscription is
    /// already paid, so the marginal cost is nil.
    /// </summary>
    public double Cost { get; init; }

    /// <summary>Estimated prompt tokens, as fed to the cost calculation.</summary>
    public int EstPromptTokens { get; init; }

    /// <summary>
    /// Which rate tier priced this request: <c>flat</c>, <c>peak</c> or
    /// <c>off-peak</c>.
    /// </summary>
    public string PriceTier { get; init; } = "flat";

    /// <summary>
    /// Input rate ($/MTok) at <see cref="PriceTier"/> — the pay-as-you-go rate
    /// even when <see cref="Billing"/> is <c>subscription</c>, so the ledger
    /// can price the request's real token counts once they are known
    /// (<see cref="Pricing.Cost(double, double, int, int)"/>) without re-consulting the price store at a
    /// possibly different clock reading.
    /// </summary>
    public double RateCostIn { get; init; }

    /// <summary>Output rate ($/MTok) at <see cref="PriceTier"/>. See <see cref="RateCostIn"/>.</summary>
    public double RateCostOut { get; init; }

    /// <summary>
    /// Cache-hit input rate ($/MTok) at <see cref="PriceTier"/>, or null when
    /// the provider publishes none. Used only by the after-the-fact cost;
    /// ranking still prices every candidate at the miss rate.
    /// </summary>
    public double? RateCacheHitIn { get; init; }

    /// <summary>
    /// Prompt tokens the router presumed warm in the chosen model's provider
    /// cache when it priced this request (session affinity); 0 when affinity
    /// did not apply. Recorded in the ledger so the belief can be checked
    /// against the measured <c>cache_read_tokens</c>.
    /// </summary>
    public int WarmTokens { get; init; }

    /// <summary>
    /// True when this is a Claude Code permission-classifier request
    /// (<c>query_source: auto_mode</c>), which takes the buffered-verdict path.
    /// </summary>
    public bool Classifier { get; init; }

    /// <summary>
    /// How this request bills: <c>subscription</c> or <c>usage</c>.
    /// </summary>
    public string Billing { get; init; } = "usage";
}

/// <summary>
/// Derives the capability tags a request requires.
/// </summary>
/// <remarks>
/// Derivation reads request <b>structure</b> only (spec §4.3) — tool count,
/// schema shape, presence of <c>thinking</c>, presence of image blocks. It
/// never inspects prompt content. This is a hard invariant: content-based
/// routing would make the gateway's decisions depend on what the user typed.
/// Complexity estimators feed this in M3.
/// </remarks>
public static class Capabilities
{
    /// <summary>
    /// Returns the distinct capability tags <paramref name="r"/> requires. A
    /// model is eligible only if its <see cref="ModelDef.Caps"/> contains all
    /// of them.
    /// </summary>
    public static List<string> Derive(AnthropicRequest r)
    {
        var tags = new List<string>();
        var hasTools = r.Tools is { Count: > 0 };
        if (hasTools)
        {
            // reliable tier implies the basic tier: emit only the strictest one
            if (r.Tools!.Count >= 3 || r.Tools.Any(t => IsComplexSchema(t.InputSchema)))
                tags.Add("tool-use:reliable");
            else
                tags.Add("tool-use:basic");
        }
        if (r.Thinking != null) tags.Add("thinking");
        if (HasImageBlocks(r)) tags.Add("vision");
        return tags.Distinct().ToList();
    }

    /// <summary>
    /// True when a tool's JSON schema is complex enough to demand the reliable
    /// tool-use tier: it uses <c>anyOf</c>/<c>allOf</c>/<c>oneOf</c>, or nests
    /// objects or arrays of objects.
    /// </summary>
    public static bool IsComplexSchema(JsonElement schema) => Walk(schema, 0);

    private static bool Walk(JsonElement el, int depth)
    {
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (el.TryGetProperty("anyOf", out _) || el.TryGetProperty("allOf", out _) || el.TryGetProperty("oneOf", out _))
            return true;
        if (el.TryGetProperty("properties", out var props))
        {
            if (depth >= 1) return true; // nested object property
            foreach (var p in props.EnumerateObject())
                if (Walk(p.Value, depth + 1)) return true;
        }
        if (el.TryGetProperty("items", out var items) && Walk(items, depth + 1))
            return true;
        return false;
    }

    private static bool HasImageBlocks(AnthropicRequest r) =>
        r.Messages.Any(m => m.Content.ValueKind == JsonValueKind.Array
            && m.Content.EnumerateArray().Any(b => b.TryGetProperty("type", out var t) && t.GetString() == "image"));
}

/// <summary>
/// The two-driver router: capability (a binary filter), then cost (a scalar
/// rank). Nothing else.
/// </summary>
/// <remarks>
/// Cost uses the time-aware rate from the price store (peak / off-peak / flat),
/// divided by the model's quality weight — a preference knob, not price data.
/// Health and key state are filters applied by the request handler, never here.
/// Forcing a model bypasses both drivers by design (spec §4.3), including a
/// model with <see cref="ModelDef.AutoEligible"/> false — that flag only
/// removes a model from the ranked candidate list.
/// </remarks>
public static class Router
{
    /// <summary>
    /// Picks the model that serves this request.
    /// </summary>
    /// <param name="req">The incoming Anthropic Messages request.</param>
    /// <param name="cfg">The loaded configuration (registry and providers).</param>
    /// <param name="prices">The price store, consulted at <paramref name="utcNow"/>.</param>
    /// <param name="pin">
    /// Global pin from the <c>force</c> CLI or <c>default_model</c>; null or
    /// <c>auto</c> to run the two-driver selection.
    /// </param>
    /// <param name="estPromptTokens">Estimated prompt tokens, for cost and context sizing.</param>
    /// <param name="diag">
    /// On a null return, a human-readable reason the caller surfaces as a 529
    /// body — no candidate satisfied the filters, or no price data existed.
    /// </param>
    /// <param name="utcNow">Clock override for tests; defaults to now.</param>
    /// <param name="classifier">
    /// True for permission-classifier requests, which additionally require the
    /// reliable tool-use tier.
    /// </param>
    /// <param name="exclude">Model ids to skip — the 429-quarantined set.</param>
    /// <param name="excludeProviders">
    /// Provider names to skip entirely — provider-quarantined after repeated
    /// upstream errors, plus the provider that just failed this request on a
    /// failover attempt. Null skips none.
    /// </param>
    /// <param name="subscriptionZeroCost">
    /// When true, subscription-eligible models rank at zero cost.
    /// </param>
    /// <param name="classifierSkipSubscription">
    /// When true (default), classifier requests never take the subscription
    /// path, so frequent tiny calls do not burn quota.
    /// </param>
    /// <param name="forcedFallsBack">
    /// When true (failover re-routes only), a forced route whose model or
    /// provider is excluded falls through to the ranked candidates instead of
    /// returning it — reason <c>forced-failover</c>. When false (first
    /// attempt), forced routes bypass all exclusions by design (spec §4.3).
    /// </param>
    /// <param name="warm">
    /// Session affinity: model id to the prompt tokens its provider cache
    /// probably still holds for this conversation. A candidate listed here is
    /// ranked with that part of the prompt at its cache-hit rate (only when
    /// the estimate reaches <paramref name="warmMinTokens"/>). Null or empty
    /// disables it. Applies after every filter, so an unhealthy or
    /// incapable model never survives on warmth, and never to a forced route.
    /// </param>
    /// <param name="warmMinTokens">Smallest estimated prompt for which <paramref name="warm"/> applies.</param>
    /// <returns>The chosen route, or null when nothing qualifies.</returns>
    public static RouteResult? Route(AnthropicRequest req, AppConfig cfg, PriceStore prices, string? pin,
        int estPromptTokens, out string diag, DateTime? utcNow = null, bool classifier = false,
        HashSet<string>? exclude = null, HashSet<string>? excludeProviders = null,
        bool subscriptionZeroCost = false, bool classifierSkipSubscription = true,
        bool forcedFallsBack = false, IReadOnlyDictionary<string, int>? warm = null, int warmMinTokens = 0)
    {
        diag = "";
        var now = utcNow ?? DateTime.UtcNow;
        // The subscription is already paid: a subscription-billed model costs
        // zero at the margin. Classifiers skip the subscription by default
        // (tiny frequent calls shouldn't burn quota).
        bool SubBilled(ModelDef m) =>
            m.Subscription && subscriptionZeroCost && !(classifier && classifierSkipSubscription);

        // Excluded by the failover state: 429-quarantined model, or benched /
        // just-failed provider.
        bool Excluded(ModelDef m) =>
            (exclude != null && exclude.Contains(m.Id)) ||
            (excludeProviders != null && excludeProviders.Contains(m.Provider));

        // forced: concrete registered model in the request body (/model in
        // Claude Code). On a failover re-route (forcedFallsBack) an exhausted
        // forced route falls through to the two-driver ranking instead — the
        // job must still get done; the ledger records reason forced-failover.
        var forcedSkipped = false;
        var concrete = cfg.Models.FirstOrDefault(m => m.Id == req.Model);
        if (concrete != null && cfg.Providers.TryGetValue(concrete.Provider, out var cp))
        {
            if (!(forcedFallsBack && Excluded(concrete)))
                return Make(req, concrete, cp, prices, estPromptTokens, "forced", now, classifier, SubBilled(concrete));
            forcedSkipped = true;
        }

        // forced: global pin (force CLI / default_model)
        if (!string.IsNullOrEmpty(pin) && pin != "auto")
        {
            var pinned = cfg.Models.FirstOrDefault(m => m.Id == pin);
            if (pinned != null && cfg.Providers.TryGetValue(pinned.Provider, out var pp))
            {
                if (!(forcedFallsBack && Excluded(pinned)))
                    return Make(req, pinned, pp, prices, estPromptTokens, "forced", now, classifier, SubBilled(pinned));
                forcedSkipped = true;
            }
            else
            {
                diag = $"pin '{pin}' matches no configured model";
                return null;
            }
        }

        var required = Capabilities.Derive(req);
        // Classifier requests (query_source: auto_mode) must produce a
        // parseable verdict tag — the client fails closed on anything else.
        // Cheap speed-tier models mangle the format; require the reliable
        // tool-use tier when no explicit model is pinned.
        if (classifier) required.Add("tool-use:reliable");
        var needCtx = estPromptTokens + req.MaxTokens;
        var candidates = cfg.Models
            .Where(m => !m.Disabled)
            .Where(m => m.AutoEligible)
            .Where(m => m.Context >= needCtx)
            .Where(m => required.All(m.Caps.Contains))
            .Where(m => cfg.Providers.ContainsKey(m.Provider))
            .Where(m => exclude == null || !exclude.Contains(m.Id))
            .Where(m => excludeProviders == null || !excludeProviders.Contains(m.Provider))
            .ToList();
        if (candidates.Count == 0)
        {
            diag = $"no model satisfies derived requirements [{string.Join(", ", required)}] " +
                   $"with context >= {needCtx} tokens";
            return null;
        }

        var useWarm = warm is { Count: > 0 } && estPromptTokens >= warmMinTokens;
        var ranked = candidates
            .Select(m =>
            {
                var subBilled = SubBilled(m);
                var hasEntry = prices.Entries.TryGetValue(m.Id, out var e);
                var rate = hasEntry
                    ? e!.RateAt(now)
                    : (CostIn: double.MaxValue, CostOut: double.MaxValue, Tier: "flat");
                // Real cost (ledger/RouteResult) vs quality-adjusted score (rank).
                // Quality floor keeps a 0/negative weight from exploding the score.
                var q = m.Quality > 0.01 ? m.Quality : 0.01;
                var plain = subBilled ? 0.0
                    : rate.CostIn == double.MaxValue ? double.MaxValue
                    : Pricing.Cost(rate.CostIn, rate.CostOut, estPromptTokens, req.MaxTokens);
                // Session affinity: the warm part of the prompt bills at the
                // cache-hit rate. Only models that actually published one get
                // the discount; the rest stay at the miss rate.
                var warmTokens = 0;
                var cost = plain;
                if (useWarm && !subBilled && plain != double.MaxValue
                    && warm!.TryGetValue(m.Id, out var w) && w > 0
                    && e!.CacheHitRateAt(now) is double hit)
                {
                    warmTokens = Math.Min(w, estPromptTokens);
                    cost = Pricing.Cost(rate.CostIn, rate.CostOut, hit,
                        estPromptTokens - warmTokens, warmTokens, req.MaxTokens);
                }
                return (Model: m, Billed: subBilled, Tier: rate.Tier, RateIn: rate.CostIn, RateOut: rate.CostOut,
                    Real: cost, Score: cost == double.MaxValue ? double.MaxValue : cost / q,
                    PlainScore: plain == double.MaxValue ? double.MaxValue : plain / q, Warm: warmTokens);
            })
            .ToList();
        // At equal score a subscription-billed model loses to one that
        // bills nothing: both cost 0 at the margin, but only the
        // subscription draws down a shared quota. In practice this is a
        // $0 local model tying the zero-cost claude-* entries. After that,
        // a warm model beats a cold one, then the larger context wins.
        var best = ranked
            .OrderBy(x => x.Score)
            .ThenBy(x => x.Billed)
            .ThenByDescending(x => x.Warm)
            .ThenByDescending(x => x.Model.Context)
            .First();
        // Did warmth change the outcome? Rank again without it.
        var affinityDecided = best.Warm > 0 && ranked
            .OrderBy(x => x.PlainScore)
            .ThenBy(x => x.Billed)
            .ThenByDescending(x => x.Model.Context)
            .First().Model.Id != best.Model.Id;
        if (best.Score == double.MaxValue)
        {
            diag = "no price data for any candidate model";
            return null;
        }
        return new RouteResult
        {
            Model = best.Model,
            Provider = cfg.Providers[best.Model.Provider],
            Reason = forcedSkipped ? "forced-failover" : affinityDecided ? "affinity" : "cheapest",
            Cost = best.Real,
            EstPromptTokens = estPromptTokens,
            PriceTier = best.Tier,
            RateCostIn = best.RateIn == double.MaxValue ? 0 : best.RateIn,
            RateCostOut = best.RateOut == double.MaxValue ? 0 : best.RateOut,
            RateCacheHitIn = prices.Entries.TryGetValue(best.Model.Id, out var bestEntry) ? bestEntry.CacheHitRateAt(now) : null,
            Classifier = classifier,
            Billing = best.Billed ? "subscription" : "usage",
            WarmTokens = best.Warm
        };
    }

    // Result for a forced route: no filtering, no ranking, but the cost
    // estimate and price tier are still computed for the ledger.
    private static RouteResult Make(AnthropicRequest req, ModelDef m, ProviderDef p, PriceStore prices,
        int estPromptTokens, string reason, DateTime now, bool classifier = false, bool subBilled = false)
    {
        var rate = prices.Entries.TryGetValue(m.Id, out var e)
            ? e.RateAt(now)
            : (CostIn: 0.0, CostOut: 0.0, Tier: "flat");
        var cost = subBilled ? 0.0 : Pricing.Cost(rate.CostIn, rate.CostOut, estPromptTokens, req.MaxTokens);
        return new RouteResult
        {
            Model = m,
            Provider = p,
            Reason = reason,
            Cost = cost,
            EstPromptTokens = estPromptTokens,
            PriceTier = rate.Tier,
            RateCostIn = rate.CostIn,
            RateCostOut = rate.CostOut,
            RateCacheHitIn = e?.CacheHitRateAt(now),
            Classifier = classifier,
            Billing = subBilled ? "subscription" : "usage"
        };
    }
}

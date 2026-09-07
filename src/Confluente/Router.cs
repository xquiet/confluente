using System.Text.Json;
using Confluente.Wire;

namespace Confluente;

public sealed class RouteResult
{
    public ModelDef Model { get; init; } = null!;
    public ProviderDef Provider { get; init; } = null!;
    public string Reason { get; init; } = "";
    public double Cost { get; init; }
    public int EstPromptTokens { get; init; }
    public string PriceTier { get; init; } = "flat";
    public bool Classifier { get; init; }
    // subscription | usage — how this request bills
    public string Billing { get; init; } = "usage";
}

// Capability derivation from request STRUCTURE only (spec §4.3) — never from
// prompt content. Complexity estimators feed this in M3.
public static class Capabilities
{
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

// Exactly two drivers: capability (binary filter), then cost (scalar rank).
// Cost uses the time-aware rate from the price store (peak/off-peak/flat),
// divided by the model's quality weight — a preference knob, not price data.
// Health/key state are filters in the handler, never here. Forcing bypasses
// both drivers by design (spec §4.3).
public static class Router
{
    public static RouteResult? Route(AnthropicRequest req, AppConfig cfg, PriceStore prices, string? pin,
        int estPromptTokens, out string diag, DateTime? utcNow = null, bool classifier = false,
        HashSet<string>? exclude = null, bool subscriptionZeroCost = false, bool classifierSkipSubscription = true)
    {
        diag = "";
        var now = utcNow ?? DateTime.UtcNow;
        // The subscription is already paid: a subscription-billed model costs
        // zero at the margin. Classifiers skip the subscription by default
        // (tiny frequent calls shouldn't burn quota).
        bool SubBilled(ModelDef m) =>
            m.Subscription && subscriptionZeroCost && !(classifier && classifierSkipSubscription);

        // forced: concrete registered model in the request body (/model in Claude Code)
        var concrete = cfg.Models.FirstOrDefault(m => m.Id == req.Model);
        if (concrete != null && cfg.Providers.TryGetValue(concrete.Provider, out var cp))
            return Make(req, concrete, cp, prices, estPromptTokens, "forced", now, classifier, SubBilled(concrete));

        // forced: global pin (force CLI / default_model)
        if (!string.IsNullOrEmpty(pin) && pin != "auto")
        {
            var pinned = cfg.Models.FirstOrDefault(m => m.Id == pin);
            if (pinned != null && cfg.Providers.TryGetValue(pinned.Provider, out var pp))
                return Make(req, pinned, pp, prices, estPromptTokens, "forced", now, classifier, SubBilled(pinned));
            diag = $"pin '{pin}' matches no configured model";
            return null;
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
            .Where(m => m.Context >= needCtx)
            .Where(m => required.All(m.Caps.Contains))
            .Where(m => cfg.Providers.ContainsKey(m.Provider))
            .Where(m => exclude == null || !exclude.Contains(m.Id))
            .ToList();
        if (candidates.Count == 0)
        {
            diag = $"no model satisfies derived requirements [{string.Join(", ", required)}] " +
                   $"with context >= {needCtx} tokens";
            return null;
        }

        var best = candidates
            .Select(m =>
            {
                var subBilled = SubBilled(m);
                var rate = prices.Entries.TryGetValue(m.Id, out var e)
                    ? e.RateAt(now)
                    : (CostIn: double.MaxValue, CostOut: double.MaxValue, Tier: "flat");
                // Real cost (ledger/RouteResult) vs quality-adjusted score (rank).
                // Quality floor keeps a 0/negative weight from exploding the score.
                var q = m.Quality > 0.01 ? m.Quality : 0.01;
                var cost = subBilled ? 0.0
                    : rate.CostIn == double.MaxValue ? double.MaxValue
                    : rate.CostIn * estPromptTokens / 1_000_000 + rate.CostOut * req.MaxTokens / 1_000_000;
                return (Model: m, Billed: subBilled, Tier: rate.Tier,
                    Real: cost, Score: cost == double.MaxValue ? double.MaxValue : cost / q);
            })
            .OrderBy(x => x.Score)
            .ThenByDescending(x => x.Model.Context)
            .First();
        if (best.Score == double.MaxValue)
        {
            diag = "no price data for any candidate model";
            return null;
        }
        return new RouteResult
        {
            Model = best.Model,
            Provider = cfg.Providers[best.Model.Provider],
            Reason = "cheapest",
            Cost = best.Real,
            EstPromptTokens = estPromptTokens,
            PriceTier = best.Tier,
            Classifier = classifier,
            Billing = best.Billed ? "subscription" : "usage"
        };
    }

    private static RouteResult Make(AnthropicRequest req, ModelDef m, ProviderDef p, PriceStore prices,
        int estPromptTokens, string reason, DateTime now, bool classifier = false, bool subBilled = false)
    {
        var rate = prices.Entries.TryGetValue(m.Id, out var e)
            ? e.RateAt(now)
            : (CostIn: 0.0, CostOut: 0.0, Tier: "flat");
        var cost = subBilled ? 0.0 : rate.CostIn * estPromptTokens / 1_000_000 + rate.CostOut * req.MaxTokens / 1_000_000;
        return new RouteResult
        {
            Model = m,
            Provider = p,
            Reason = reason,
            Cost = cost,
            EstPromptTokens = estPromptTokens,
            PriceTier = rate.Tier,
            Classifier = classifier,
            Billing = subBilled ? "subscription" : "usage"
        };
    }
}

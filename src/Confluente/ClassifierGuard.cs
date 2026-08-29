using System.Text.Json;
using System.Text.RegularExpressions;
using Confluente.Wire;

namespace Confluente;

// Permission-classifier requests (query_source: "auto_mode") pass through the
// gateway on the way to a third-party model, and two things must hold for
// Claude Code's auto mode to work:
//
//  1. The response must honor the request's stream flag. Classifier calls use
//     the SDK's non-streaming create() and parse a JSON message — SSE to
//     those reads as an API error and the client reports "Classifier
//     unavailable - blocking for safety".
//
//  2. The verdict must be exactly one clean tag. On third-party sessions the
//     client parses BOTH classifier stages with the block parser
//     (one distinct <block>yes|no</block> match,
//     severity tags are never consulted). Anything else triggers the retry
//     loop and then fails closed with a block. Backend output can't be
//     trusted to obey that (missing closing tags, max_tokens stops, tags
//     buried in thinking), so classifier responses are buffered and the
//     gateway re-emits a single clean verdict. Nothing parseable → fail
//     closed with a deny.
public static class ClassifierGuard
{
    // Anthropic's minimum extended-thinking budget; headroom left after the
    // budget so the verdict itself fits under max_tokens.
    public const int ClassifierThinkingBudget = 1024;
    public const int ClassifierVerdictHeadroom = 1024;

    // Corrects thinking/max_tokens for models that reject the client's
    // classifier defaults (thinking disabled, max_tokens 64 on stage 1):
    //  - always_on (Z.ai GLM, error 1210) and requires_on (Kimi K2.7/K2.6,
    //    error 400) get enabled + a fixed budget;
    //  - max_tokens is raised above the budget so the verdict has room after
    //    thinking (stage 1's 64 would otherwise end the stream mid-think).
    // An explicitly-enabled request keeps its own budget. The openai wire
    // doesn't map thinking, so it passes through untouched.
    public static void PrepareClassifierRequest(AnthropicRequest req, ModelDef model, string wire)
    {
        if (wire != "anthropic") return;
        if (model.Thinking is not ("always_on" or "requires_on")) return;

        int? budget = null;
        if (req.Thinking is JsonElement e && e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty("type", out var ty) && ty.GetString() == "enabled"
            && e.TryGetProperty("budget_tokens", out var b) && b.ValueKind == JsonValueKind.Number)
            budget = b.GetInt32();

        if (budget == null)
        {
            req.Thinking = JsonSerializer.SerializeToElement(new
            {
                type = "enabled",
                budget_tokens = ClassifierThinkingBudget
            });
            budget = ClassifierThinkingBudget;
        }

        // anthropic rule: budget_tokens < max_tokens — always-on models
        // think no matter what, so the verdict needs room after the budget.
        if (req.MaxTokens <= budget.Value)
            req.MaxTokens = budget.Value + ClassifierVerdictHeadroom;
    }

    // Format follows the request's stop_sequences selector: severity scale
    // (stage 1 on severity-eligible first-party sites) vs block/no format
    // (everything through this gateway — third-party sites parse block tags
    // on both stages). The client's regexes require a literal space before
    // the tag, so emitted text starts with one and carries the closing tag.
    public static string CleanVerdict(string text, AnthropicRequest req)
    {
        // Strip thinking sections exactly like the client's parser does:
        // tags inside <thinking> are invisible to it.
        var visible = Regex.Replace(text, @"<thinking>[\s\S]*?</thinking>", "", RegexOptions.IgnoreCase);
        visible = Regex.Replace(visible, @"<thinking>[\s\S]*$", "", RegexOptions.IgnoreCase);

        var sev = Regex.Matches(visible, @"<severity>\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var blk = Regex.Matches(visible, @"<block>\s*(yes|no)\b", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList();

        if (req.StopSequences?.Contains("</severity>") == true)
            return sev.Count == 1 ? $" <severity>{sev[0]}</severity>" : " <severity>90</severity>";

        // Block mode (third-party): the client parses ONLY block tags on both
        // stages, so a lone severity verdict is as unparseable as noise.
        // Fail closed instead of re-emitting it — same outcome, none of the
        // client's retry storms.
        if (blk.Count == 1)
            return blk[0] == "no" ? " <block>no</block>" : " <block>yes</block>";
        return " <block>yes</block>";
    }
}

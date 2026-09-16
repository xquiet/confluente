// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using System.Text.RegularExpressions;
using Confluente.Wire;

namespace Confluente;

/// <summary>
/// Makes third-party models usable as Claude Code permission classifiers.
/// </summary>
/// <remarks>
/// Permission-classifier requests (<c>query_source: "auto_mode"</c>) pass
/// through the gateway on the way to a third-party model, and two things must
/// hold for Claude Code's auto mode to work:
/// <list type="number">
/// <item><description>The response must honor the request's <c>stream</c>
/// flag. Classifier calls use the SDK's non-streaming <c>create()</c> and
/// parse a JSON message — answering those with SSE reads as an API error, and
/// the client reports "Classifier unavailable - blocking for
/// safety".</description></item>
/// <item><description>The verdict must be exactly one clean tag. On
/// third-party sessions the client parses BOTH classifier stages with the
/// block parser (one distinct
/// <c>&lt;block&gt;yes|no&lt;/block&gt;</c> match; severity tags are never
/// consulted). Anything else triggers the retry loop and then fails closed
/// with a block. Backend output cannot be trusted to obey that — missing
/// closing tags, <c>max_tokens</c> stops, tags buried in thinking — so
/// classifier responses are buffered and the gateway re-emits a single clean
/// verdict. Nothing parseable means failing closed with a
/// deny.</description></item>
/// </list>
/// </remarks>
public static class ClassifierGuard
{
    /// <summary>Anthropic's minimum extended-thinking budget, in tokens.</summary>
    public const int ClassifierThinkingBudget = 1024;

    /// <summary>
    /// Tokens left above the thinking budget so the verdict itself fits under
    /// <c>max_tokens</c>.
    /// </summary>
    public const int ClassifierVerdictHeadroom = 1024;

    /// <summary>
    /// Rewrites <c>thinking</c> and <c>max_tokens</c> for models that engage
    /// thinking no matter what, so the client's classifier defaults
    /// (thinking disabled, <c>max_tokens</c> 64 on stage 1) cannot starve the
    /// verdict of output room.
    /// </summary>
    /// <remarks>
    /// Models marked <c>always_on</c> (Z.ai GLM — since Sep 2026 a 200 with a
    /// thinking block, previously error 1210) or <c>requires_on</c> (Kimi
    /// K2.7/K2.6, error 400) get thinking enabled with a fixed budget, and
    /// <c>max_tokens</c> raised above that budget so the verdict has room
    /// after thinking — stage 1's 64 would otherwise end the stream mid-think.
    /// A request that already enabled thinking keeps its own budget. The
    /// <c>openai</c> wire does not map thinking, so it passes through
    /// untouched.
    /// <para>
    /// The result is a <em>copy</em> when anything changes, and the caller's
    /// request otherwise: the caller replays the same request on a failover
    /// re-route, and re-deriving capabilities from a mutated one would add a
    /// phantom <c>thinking</c> tag and a raised <c>max_tokens</c>.
    /// </para>
    /// </remarks>
    /// <param name="req">The classifier request; never mutated.</param>
    /// <param name="model">The routed model, for its thinking policy.</param>
    /// <param name="wire">The provider's wire protocol.</param>
    /// <returns>The request to send: a prepared copy, or <paramref name="req"/> unchanged.</returns>
    public static AnthropicRequest PrepareClassifierRequest(AnthropicRequest req, ModelDef model, string wire)
    {
        if (wire != "anthropic") return req;
        if (model.Thinking is not ("always_on" or "requires_on")) return req;

        int? budget = null;
        if (req.Thinking is JsonElement e && e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty("type", out var ty) && ty.GetString() == "enabled"
            && e.TryGetProperty("budget_tokens", out var b) && b.ValueKind == JsonValueKind.Number)
            budget = b.GetInt32();

        var prepared = req.Clone();
        if (budget == null)
        {
            prepared.Thinking = JsonSerializer.SerializeToElement(new
            {
                type = "enabled",
                budget_tokens = ClassifierThinkingBudget
            });
            budget = ClassifierThinkingBudget;
        }

        // anthropic rule: budget_tokens < max_tokens — always-on models
        // think no matter what, so the verdict needs room after the budget.
        if (prepared.MaxTokens <= budget.Value)
            prepared.MaxTokens = budget.Value + ClassifierVerdictHeadroom;
        return prepared;
    }

    /// <summary>
    /// Reduces buffered backend output to exactly one verdict tag the client
    /// can parse, failing closed when the output is ambiguous.
    /// </summary>
    /// <remarks>
    /// The format follows the request's <c>stop_sequences</c> selector:
    /// the severity scale (stage 1 on severity-eligible first-party sites)
    /// versus the block/no format (everything through this gateway —
    /// third-party sites parse block tags on both stages). The client's regexes
    /// require a literal space before the tag, so the emitted text starts with
    /// one and carries the closing tag.
    /// </remarks>
    /// <param name="text">The accumulated visible text from the backend.</param>
    /// <param name="req">The classifier request, for its tag selector.</param>
    /// <returns>
    /// A single verdict tag. Anything unparseable — zero matches, or several
    /// conflicting ones — yields a deny.
    /// </returns>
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

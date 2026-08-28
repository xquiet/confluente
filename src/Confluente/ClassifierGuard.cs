using System.Text.RegularExpressions;
using Confluente.Wire;

namespace Confluente;

// Verdict sanitizer for Claude Code permission-classifier requests
// (query_source: "auto_mode"). The client parses plain-text tags out of the
// stream with strict rules — the severity parser needs EXACTLY one match of
// ` <severity>\s*(\d+(?:\.\d+)?)` and stop_reason end_turn/stop_sequence;
// any extra tag, a missing space, or a max_tokens stop fails parsing and the
// client reports "could not evaluate". Backend output can't be trusted to
// obey that, so classifier responses are buffered and the gateway re-emits a
// single clean verdict extracted from the backend text. Nothing parseable →
// fail closed with a deny.
public static class ClassifierGuard
{
    // Format follows the request's stop_sequences selector: severity scale
    // (stage 1, severity-eligible sites) vs block/no format. The client's
    // regexes require a literal space before the tag, so emitted text starts
    // with one and carries the closing tag.
    public static string CleanVerdict(string text, AnthropicRequest req)
    {
        var severityMode = req.StopSequences?.Contains("</severity>") == true;
        var sev = Regex.Matches(text, @"<severity>\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var blk = Regex.Matches(text, @"<block>\s*(yes|no)\b", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList();

        if (severityMode)
            return sev.Count == 1 ? $" <severity>{sev[0]}</severity>" : " <severity>90</severity>";

        // Block selector (stage 2 / block-format sites): prefer an explicit
        // block verdict, accept a lone severity verdict, else fail closed.
        if (blk.Count == 1)
            return blk[0] == "no" ? " <block>no</block>" : " <block>yes</block>";
        if (sev.Count == 1)
            return $" <severity>{sev[0]}</severity>";
        return " <block>yes</block>";
    }
}

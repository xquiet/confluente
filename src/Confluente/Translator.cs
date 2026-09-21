// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente.Wire;

namespace Confluente;

/// <summary>
/// Format conversion between the Anthropic Messages API the gateway speaks to
/// clients and the OpenAI Chat Completions API most providers speak upstream.
/// </summary>
/// <remarks>
/// The <c>anthropic</c> wire needs none of this — those requests are relayed
/// near-verbatim by <c>AnthropicNativeClient</c>. Everything here exists for
/// the <c>openai</c> wire.
/// </remarks>
public static class Translator
{
    // ---- Anthropic Messages → OpenAI Chat Completions ----

    /// <summary>
    /// Converts an Anthropic Messages request into an OpenAI Chat Completions
    /// request for <paramref name="model"/>.
    /// </summary>
    /// <remarks>
    /// Structural differences handled here: Anthropic's system prompt (a
    /// string or an array of blocks) becomes a leading <c>system</c> message;
    /// an assistant turn carrying both text and <c>tool_use</c> blocks splits
    /// into two messages, because the OpenAI shape puts tool calls in their own
    /// field; and <c>tool_result</c> blocks inside a user turn become separate
    /// <c>tool</c>-role messages. Assistant <c>thinking</c> blocks travel as
    /// <c>reasoning_content</c> on the tool-call message — thinking-mode
    /// providers (DeepSeek) reject its absence.
    /// </remarks>
    public static ChatRequest ToChat(AnthropicRequest r, string model)
    {
        var req = new ChatRequest
        {
            Model = model,
            MaxTokens = r.MaxTokens,
            Stream = r.Stream == true,
            Stop = r.StopSequences
        };
        var msgs = new List<ChatMessage>();
        var sys = SystemText(r.System);
        if (!string.IsNullOrEmpty(sys))
            msgs.Add(new ChatMessage { Role = "system", Content = JsonSerializer.SerializeToElement(sys) });

        foreach (var m in r.Messages)
        {
            if (m.Content.ValueKind == JsonValueKind.String)
            {
                msgs.Add(new ChatMessage { Role = m.Role, Content = m.Content });
                continue;
            }
            if (m.Role == "assistant")
            {
                string? text = null;
                string? reasoning = null;
                var calls = new List<ToolCall>();
                foreach (var b in m.Content.EnumerateArray())
                {
                    var type = b.GetProperty("type").GetString();
                    if (type == "text")
                        text = b.GetProperty("text").GetString();
                    else if (type == "thinking")
                    {
                        var t = b.TryGetProperty("thinking", out var th) && th.ValueKind == JsonValueKind.String
                            ? th.GetString() : null;
                        if (!string.IsNullOrEmpty(t))
                            reasoning = reasoning == null ? t : reasoning + "\n" + t;
                    }
                    else if (type == "tool_use")
                        calls.Add(new ToolCall
                        {
                            Id = b.GetProperty("id").GetString() ?? "",
                            Function = new FunctionCall
                            {
                                Name = b.GetProperty("name").GetString() ?? "",
                                Arguments = b.GetProperty("input").GetRawText()
                            }
                        });
                }
                if (text != null)
                    msgs.Add(new ChatMessage { Role = "assistant", Content = JsonSerializer.SerializeToElement(text) });
                if (calls.Count > 0)
                    msgs.Add(new ChatMessage
                    {
                        Role = "assistant",
                        Content = null,
                        ToolCalls = calls,
                        // DeepSeek thinking mode refuses a tool-call turn replayed
                        // without its reasoning ("The `reasoning_content` in the
                        // thinking mode must be passed back to the API")
                        ReasoningContent = reasoning
                    });
            }
            else // user message, possibly carrying tool_result blocks
            {
                foreach (var b in m.Content.EnumerateArray())
                {
                    var type = b.GetProperty("type").GetString();
                    if (type == "text")
                        msgs.Add(new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement(b.GetProperty("text").GetString() ?? "") });
                    else if (type == "tool_result")
                    {
                        var c = b.GetProperty("content");
                        var content = c.ValueKind == JsonValueKind.String ? c.GetString() : c.GetRawText();
                        msgs.Add(new ChatMessage
                        {
                            Role = "tool",
                            Content = JsonSerializer.SerializeToElement(content),
                            ToolCallId = b.GetProperty("tool_use_id").GetString()
                        });
                    }
                }
            }
        }
        req.Messages = msgs;

        if (r.Tools is { Count: > 0 })
            req.Tools = r.Tools.Select(t => new OpenAiTool
            {
                Function = new FunctionDef
                {
                    Name = t.Name,
                    Description = t.Description,
                    Parameters = SanitizeSchema(t.InputSchema)
                }
            }).ToList();
        req.ToolChoice = MapToolChoice(r.ToolChoice);
        return req;
    }

    // system arrives as a bare string or an array of content blocks;
    // OpenAI-compat providers take a single string, so join text blocks.
    private static string? SystemText(JsonElement? system)
    {
        if (system == null) return null;
        if (system.Value.ValueKind == JsonValueKind.String) return system.Value.GetString();
        if (system.Value.ValueKind != JsonValueKind.Array) return null;
        var parts = new List<string>();
        foreach (var b in system.Value.EnumerateArray())
            if (b.TryGetProperty("type", out var t) && t.GetString() == "text"
                && b.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                parts.Add(txt.GetString() ?? "");
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    private static object? MapToolChoice(JsonElement? tc)
    {
        if (tc == null) return null;
        var t = tc.Value.GetProperty("type").GetString();
        return t switch
        {
            "auto" => "auto",
            "any" => "required",
            "none" => "none",
            "tool" => new { type = "function", function = new { name = tc.Value.GetProperty("name").GetString() } },
            _ => null
        };
    }

    // ---- tool schema sanitization for OpenAI-compat providers ----

    /// <summary>
    /// Rewrites every JSON Schema <c>pattern</c> under <paramref name="schema"/>
    /// into the regex subset all OpenAI-compat providers accept.
    /// </summary>
    /// <remarks>
    /// Anthropic clients ship ECMA-flavored patterns — lookaheads, Unicode
    /// property classes (<c>\p{Cc}</c>), bare <c>[</c> inside classes, octal
    /// escapes — that stricter upstream validators (DeepSeek reported "is not a
    /// &quot;regex&quot;") refuse to compile. Schemas without any tool-supplied
    /// pattern come back byte-identical. A tool that arrived with no
    /// <c>input_schema</c> at all gets the empty parameter object, since the
    /// default <see cref="JsonElement"/> cannot be written to the wire.
    /// </remarks>
    public static JsonElement SanitizeSchema(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Undefined ? EmptySchema
        : HasPattern(schema) ? RewriteSchemaNode(schema) : schema;

    // {"type":"object","properties":{}} — an OpenAI-shaped no-argument tool
    private static readonly JsonElement EmptySchema =
        JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });

    /// <summary>
    /// True when any node under <paramref name="node"/> carries a string
    /// <c>pattern</c> — the gate both legs use to skip rewriting a schema that
    /// would come back byte-identical.
    /// </summary>
    public static bool HasPattern(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in node.EnumerateObject())
                if ((p.Name == "pattern" && p.Value.ValueKind == JsonValueKind.String)
                    || HasPattern(p.Value))
                    return true;
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                if (HasPattern(item))
                    return true;
        }
        return false;
    }

    private static JsonElement RewriteSchemaNode(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new Dictionary<string, JsonElement>();
                foreach (var p in node.EnumerateObject())
                {
                    if (p.Name == "pattern" && p.Value.ValueKind == JsonValueKind.String)
                    {
                        var clean = SanitizePattern(p.Value.GetString() ?? "");
                        if (clean != null)
                            obj[p.Name] = JsonSerializer.SerializeToElement(clean);
                        // else: no portable spelling — the pattern is dropped
                        continue;
                    }
                    obj[p.Name] = RewriteSchemaNode(p.Value);
                }
                return JsonSerializer.SerializeToElement(obj);
            }
            case JsonValueKind.Array:
            {
                var arr = new List<JsonElement>();
                foreach (var item in node.EnumerateArray())
                    arr.Add(RewriteSchemaNode(item));
                return JsonSerializer.SerializeToElement(arr);
            }
            default:
                return node;
        }
    }

    /// <summary>
    /// Rewrites one regex into the lowest-common-denominator subset (RE2-flavored:
    /// no lookaround, no <c>\p{…}</c>, no <c>\uXXXX</c>) that every upstream
    /// validator compiles. Returns null when the pattern cannot be expressed in
    /// that subset and must be dropped from the schema — the model still sees the
    /// description, and the client enforces the pattern on its side.
    /// </summary>
    /// <remarks>
    /// Lookaround groups are removed outright (a naming hint the model infers
    /// anyway); <c>\p{Cc}</c> expands to literal <c>\xNN</c> ranges while the
    /// remaining property classes (<c>Cf</c>/<c>Zl</c>/<c>Zp</c>) and above-ASCII
    /// code points have no portable spelling and widen to nothing. A final
    /// compile check guarantees the output is a valid regex.
    /// </remarks>
    public static string? SanitizePattern(string pattern)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            if (i + 2 < pattern.Length && pattern[i] == '(' && pattern[i + 1] == '?'
                && pattern[i + 2] is '=' or '!')
            {
                i = SkipGroup(pattern, i);
                continue;
            }
            sb.Append(pattern[i]);
        }
        var s = sb.ToString();

        // RE2-only forms; nothing portable to map them to
        if (s.Contains(@"\x{", StringComparison.Ordinal))
            return null;

        if (s.Contains(@"\p{", StringComparison.Ordinal) || s.Contains(@"\P{", StringComparison.Ordinal))
        {
            var sb2 = new System.Text.StringBuilder();
            for (var i = 0; i < s.Length; i++)
            {
                if (i + 2 < s.Length && s[i] == '\\' && s[i + 1] is 'p' or 'P' && s[i + 2] == '{')
                {
                    var end = s.IndexOf('}', i + 3);
                    if (end > i + 3 && UnicodePropertyRanges.TryGetValue(s[(i + 3)..end], out var ranges))
                    {
                        sb2.Append(ranges);
                        i = end;
                        continue;
                    }
                    return null; // unknown property class: no portable spelling
                }
                sb2.Append(s[i]);
            }
            s = sb2.ToString();
        }

        // \uXXXX survives JSON decoding as literal text; RE2 wants \xHH for the
        // ASCII range and offers no portable form above it
        if (s.Contains(@"\u", StringComparison.Ordinal))
        {
            var sb3 = new System.Text.StringBuilder();
            for (var i = 0; i < s.Length; i++)
            {
                if (i + 5 < s.Length && s[i] == '\\' && s[i + 1] == 'u' && IsHex4(s, i + 2))
                {
                    var cp = Convert.ToInt32(s.Substring(i + 2, 4), 16);
                    if (cp > 0xFF) return null;
                    sb3.Append(@"\x").Append(cp.ToString("X2"));
                    i += 5;
                    continue;
                }
                sb3.Append(s[i]);
            }
            s = sb3.ToString();
        }

        s = EscapeBracketInClass(s);

        // Octal escapes. DeepSeek's validator rejects them outright ("is not a
        // \"regex\""), and Claude Code ships ^[^\0]*$ on the Artifact tool, so
        // every session carrying that tool 400s. \0 is a character (NUL) and
        // spells portably as \xHH; \1..\9 is a backreference in ECMA and has
        // no portable form, so the pattern is dropped.
        if (s.Contains('\\', StringComparison.Ordinal))
        {
            var sb4 = new System.Text.StringBuilder();
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\' || i + 1 >= s.Length)
                {
                    sb4.Append(s[i]);
                    continue;
                }
                var next = s[i + 1];
                if (next is '\\' or 'x')
                {
                    sb4.Append(s[i]).Append(next); // \\ stays one literal backslash
                    i++;
                    continue;
                }
                if (next is >= '1' and <= '9')
                    return null; // backreference — no portable spelling
                if (next == '0')
                {
                    var digits = 1;
                    while (digits < 3 && i + 1 + digits < s.Length && s[i + 1 + digits] is >= '0' and <= '7')
                        digits++;
                    sb4.Append(@"\x").Append(Convert.ToInt32(s.Substring(i + 1, digits), 8).ToString("X2"));
                    i += digits;
                    continue;
                }
                sb4.Append(s[i]);
            }
            s = sb4.ToString();
        }

        try { _ = new System.Text.RegularExpressions.Regex(s); }
        catch (ArgumentException)
        {
            return null; // never ship a pattern upstream can't compile
        }
        return s;
    }

    // RE2/Go rejects a bare '[' inside a character class ("missing closing ]")
    // where ECMA and Python treat it as a literal — escape it. A ']' directly
    // after '[' or '[^' is likewise a literal under RE2 semantics, so it does
    // not close the class.
    private static string EscapeBracketInClass(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        var inClass = false;
        var justOpened = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                sb.Append(c).Append(s[i + 1]);
                // The escape is a character of its own, so the class is no
                // longer freshly opened: a following ']' closes it. Without
                // this, ^[^\0]*$ escaped that ']' and the class never closed,
                // which failed the compile check and dropped the pattern.
                justOpened = false;
                i++;
                continue;
            }
            if (!inClass)
            {
                if (c == '[')
                {
                    inClass = true;
                    justOpened = true;
                }
                sb.Append(c);
                continue;
            }
            if (c == '[')
            {
                sb.Append(@"\[");
                justOpened = false;
            }
            else if (c == ']')
            {
                if (justOpened) sb.Append(@"\]"); // literal ] — engines disagree on []…
                else { sb.Append(c); inClass = false; }
                justOpened = false;
            }
            else
            {
                if (c != '^' || !justOpened) justOpened = false; // [^ keeps it open
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static bool IsHex4(string s, int start) =>
        start + 4 <= s.Length && s.Substring(start, 4).All(Uri.IsHexDigit);

    // Property classes seen in Anthropic client schemas, mapped to what the
    // common regex subset accepts inside a character class. Cc is fully
    // ASCII-expressible; the rest match only non-ASCII code points, so they
    // widen to nothing rather than break the pattern.
    private static readonly Dictionary<string, string> UnicodePropertyRanges = new()
    {
        ["Cc"] = @"\x00-\x1f\x7f-\x9f",
        ["Cf"] = "",
        ["Zl"] = "",
        ["Zp"] = "",
    };

    // Returns the index of the ')' closing the group opened at
    // <paramref name="open"/>; escaped characters and parens inside a
    // character class do not count. Unbalanced input drops the rest.
    private static int SkipGroup(string pattern, int open)
    {
        var depth = 0;
        var inClass = false;
        for (var i = open; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) { i++; continue; }
            if (inClass)
            {
                if (c == ']') inClass = false;
                continue;
            }
            if (c == '[') inClass = true;
            else if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return pattern.Length - 1;
    }

    // ---- token estimate (M0 heuristic; SharpToken calibration comes with the price store) ----

    // A tool sent with no input_schema leaves the property at its default
    // (ValueKind.Undefined), on which GetRawText() throws.
    private static int SchemaLength(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Undefined ? 0 : schema.GetRawText().Length;

    /// <summary>
    /// Estimates the prompt size in tokens, counting system text, message
    /// content and tool schemas at roughly four characters per token.
    /// </summary>
    /// <remarks>
    /// A deliberate heuristic, used for cost ranking and the context-window
    /// filter before any upstream call exists to report real usage. The ledger
    /// records the upstream's own count whenever it sends one. Never returns
    /// less than 1.
    /// </remarks>
    public static int EstimateInputTokens(AnthropicRequest r)
    {
        var chars = (SystemText(r.System)?.Length ?? 0)
            + r.Messages.Sum(m => m.Content.ToString().Length)
            + (r.Tools?.Sum(t => SchemaLength(t.InputSchema) + t.Name.Length + (t.Description?.Length ?? 0)) ?? 0);
        return Math.Max(1, chars / 4);
    }

    // ---- stop reason mapping ----

    /// <summary>
    /// Maps an OpenAI <c>finish_reason</c> to the Anthropic <c>stop_reason</c>
    /// vocabulary. Unknown values become <c>end_turn</c>.
    /// </summary>
    public static string MapStopReason(string? finishReason) => finishReason switch
    {
        "tool_calls" => "tool_use",
        "length" => "max_tokens",
        _ => "end_turn"
    };

    // ---- non-streaming anthropic-wire completion → visible text ----

    /// <summary>
    /// Concatenates the text blocks of a non-streaming Anthropic Messages
    /// response. Thinking blocks are excluded — they are invisible to the
    /// client's verdict parser. Unparseable JSON yields an empty string.
    /// </summary>
    public static string ExtractCompletionText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var sb = new System.Text.StringBuilder();
            if (doc.RootElement.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in content.EnumerateArray())
                    if (b.TryGetProperty("type", out var t) && t.GetString() == "text"
                        && b.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                        sb.Append(txt.GetString());
            }
            return sb.ToString();
        }
        catch (JsonException)
        {
            return "";
        }
    }

    // ---- non-streaming completion → Anthropic message JSON ----

    /// <summary>
    /// Renders an OpenAI-shaped completion as an Anthropic <c>message</c> JSON
    /// object, with a synthesized message id and the given input-token count.
    /// Tool-call arguments that fail to parse degrade to an empty object
    /// rather than failing the response.
    /// </summary>
    public static string ComposeCompletionJson(ChatMessageOut m, string model, int inputTokens)
    {
        var content = new List<object>();
        if (!string.IsNullOrEmpty(m.ReasoningContent))
            content.Add(new ThinkingBlock("thinking", m.ReasoningContent, ""));
        if (m.Content is { Length: > 0 } t)
            content.Add(new TextBlock("text", t));
        if (m.ToolCalls != null)
        {
            foreach (var tc in m.ToolCalls)
            {
                JsonElement input;
                try
                {
                    input = JsonDocument.Parse(string.IsNullOrEmpty(tc.Function.Arguments) ? "{}" : tc.Function.Arguments).RootElement.Clone();
                }
                catch (JsonException)
                {
                    input = JsonDocument.Parse("{}").RootElement.Clone();
                }
                content.Add(new ToolUseBlock("tool_use", tc.Id, tc.Function.Name, input));
            }
        }
        var msg = new
        {
            id = "msg_" + Guid.NewGuid().ToString("N")[..24],
            type = "message",
            role = "assistant",
            model,
            content,
            stop_reason = MapStopReason(m.FinishReason),
            stop_sequence = (string?)null,
            usage = new UsageInfo(inputTokens, m.CompletionTokens ?? 0)
        };
        return JsonSerializer.Serialize(msg, Json.Snake);
    }
}

// ---- streaming relay: OpenAI SSE chunks → Anthropic SSE events ----

/// <summary>
/// Translates a stream of OpenAI SSE chunks into the Anthropic SSE event
/// sequence Claude Code expects.
/// </summary>
/// <remarks>
/// The two formats disagree on structure: OpenAI streams flat deltas, while
/// Anthropic streams explicitly opened and closed indexed content blocks. This
/// class holds the block bookkeeping — it assigns indices as text and tool
/// calls first appear, and closes every block it opened. Call
/// <see cref="StartAsync"/> once, <see cref="ChunkAsync"/> per upstream chunk,
/// and <see cref="FinishAsync"/> once at the end; that order produces a valid
/// event sequence.
/// </remarks>
public sealed class StreamRelay
{
    private sealed class ToolBlockState
    {
        public int BlockIndex;
        public string Id = "";
        public string Name = "";
    }

    private readonly string _model;
    private readonly string _messageId;
    private readonly Func<string, string, CancellationToken, Task> _emit;
    private readonly Dictionary<int, ToolBlockState> _tools = new();
    private readonly List<int> _open = new();
    private int _nextIndex;
    private int _textIndex = -1;
    private int _reasoningIndex = -1;

    /// <summary>
    /// Creates a relay that emits events for <paramref name="model"/>.
    /// </summary>
    /// <param name="model">Model id to report to the client (the registry id,
    /// not the upstream's own).</param>
    /// <param name="emit">
    /// Callback receiving (event name, JSON data, cancellation token) — in
    /// practice an <c>SseWriter</c>.
    /// </param>
    /// <param name="messageId">Message id override for tests; generated when null.</param>
    public StreamRelay(string model, Func<string, string, CancellationToken, Task> emit, string? messageId = null)
    {
        _model = model;
        _emit = emit;
        _messageId = messageId ?? "msg_" + Guid.NewGuid().ToString("N")[..24];
    }

    /// <summary>
    /// Emits <c>message_start</c>, opening the response.
    /// </summary>
    /// <param name="inputTokens">Prompt tokens to report in the initial usage block.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(int inputTokens, CancellationToken ct)
    {
        var ev = new MessageStartEvent("message_start", new MsgStartMessage(
            _messageId, "message", "assistant", _model,
            null, null, new List<object>(), new UsageInfo(inputTokens, 1)));
        await _emit("message_start", JsonSerializer.Serialize(ev, Json.Snake), ct);
    }

    /// <summary>
    /// Translates one upstream chunk, opening content blocks the first time
    /// reasoning, text or a given tool call appears and emitting the matching
    /// deltas. A thinking block stays open while <c>reasoning</c> deltas flow
    /// and is signed and closed the moment answer content arrives.
    /// </summary>
    public async Task ChunkAsync(StreamChunk c, CancellationToken ct)
    {
        if (c.ReasoningDelta is { Length: > 0 } reasoning)
        {
            if (_textIndex >= 0)
            {
                // interleaved thinking: park the text block, resume with a new one
                await CloseBlockAsync(_textIndex, ct);
                _textIndex = -1;
            }
            if (_reasoningIndex < 0)
            {
                _reasoningIndex = _nextIndex++;
                _open.Add(_reasoningIndex);
                var start = new BlockStartEvent("content_block_start", _reasoningIndex,
                    new ThinkingBlockStart("thinking", ""));
                await _emit("content_block_start", JsonSerializer.Serialize(start, Json.Snake), ct);
            }
            var rd = new DeltaEvent("content_block_delta", _reasoningIndex,
                new ThinkingDelta("thinking_delta", reasoning));
            await _emit("content_block_delta", JsonSerializer.Serialize(rd, Json.Snake), ct);
        }
        if (c.TextDelta is { Length: > 0 } text)
        {
            await SealThinkingAsync(ct);
            if (_textIndex < 0)
            {
                _textIndex = _nextIndex++;
                _open.Add(_textIndex);
                var start = new BlockStartEvent("content_block_start", _textIndex, new TextBlock("text", ""));
                await _emit("content_block_start", JsonSerializer.Serialize(start, Json.Snake), ct);
            }
            var d = new DeltaEvent("content_block_delta", _textIndex, new TextDelta("text_delta", text));
            await _emit("content_block_delta", JsonSerializer.Serialize(d, Json.Snake), ct);
        }
        if (c.ToolDeltas.Count > 0)
            await SealThinkingAsync(ct);
        foreach (var td in c.ToolDeltas)
        {
            if (!_tools.TryGetValue(td.Index, out var st))
            {
                // OpenAI-compat providers send id + name in the first fragment of a tool call.
                st = new ToolBlockState
                {
                    BlockIndex = _nextIndex++,
                    Id = td.Id ?? "toolu_" + Guid.NewGuid().ToString("N")[..8],
                    Name = td.Name ?? ""
                };
                _tools[td.Index] = st;
                _open.Add(st.BlockIndex);
                var start = new BlockStartEvent("content_block_start", st.BlockIndex,
                    new ToolUseBlock("tool_use", st.Id, st.Name, new object()));
                await _emit("content_block_start", JsonSerializer.Serialize(start, Json.Snake), ct);
            }
            if (td.Arguments is { Length: > 0 } args)
            {
                var d = new DeltaEvent("content_block_delta", st.BlockIndex, new InputJsonDelta("input_json_delta", args));
                await _emit("content_block_delta", JsonSerializer.Serialize(d, Json.Snake), ct);
            }
        }
    }

    // Anthropic thinking blocks close with a signature delta before the stop;
    // no upstream exists to verify one, so the placeholder travels empty.
    private async Task SealThinkingAsync(CancellationToken ct)
    {
        if (_reasoningIndex < 0) return;
        var sd = new DeltaEvent("content_block_delta", _reasoningIndex,
            new SignatureDelta("signature_delta", ""));
        await _emit("content_block_delta", JsonSerializer.Serialize(sd, Json.Snake), ct);
        await CloseBlockAsync(_reasoningIndex, ct);
        _reasoningIndex = -1;
    }

    private async Task CloseBlockAsync(int index, CancellationToken ct)
    {
        _open.Remove(index);
        var ev = new BlockStopEvent("content_block_stop", index);
        await _emit("content_block_stop", JsonSerializer.Serialize(ev, Json.Snake), ct);
    }

    /// <summary>
    /// Closes every block this relay opened, then emits
    /// <c>message_delta</c> (stop reason and output usage) and
    /// <c>message_stop</c>.
    /// </summary>
    /// <param name="finishReason">
    /// The upstream's OpenAI finish reason; mapped through
    /// <see cref="Translator.MapStopReason"/>. Pass an empty string to force
    /// <c>end_turn</c>, as the classifier path does.
    /// </param>
    /// <param name="outputTokens">Completion tokens to report.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task FinishAsync(string? finishReason, int outputTokens, CancellationToken ct)
    {
        foreach (var idx in _open)
        {
            var ev = new BlockStopEvent("content_block_stop", idx);
            await _emit("content_block_stop", JsonSerializer.Serialize(ev, Json.Snake), ct);
        }
        var md = new MessageDeltaEvent("message_delta",
            new MessageDeltaPayload(Translator.MapStopReason(finishReason), null),
            new UsageOut(outputTokens));
        await _emit("message_delta", JsonSerializer.Serialize(md, Json.Snake), ct);
        var ms = new MessageStopEvent("message_stop");
        await _emit("message_stop", JsonSerializer.Serialize(ms, Json.Snake), ct);
    }
}

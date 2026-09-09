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
    /// <c>tool</c>-role messages.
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
                var calls = new List<ToolCall>();
                foreach (var b in m.Content.EnumerateArray())
                {
                    var type = b.GetProperty("type").GetString();
                    if (type == "text")
                        text = b.GetProperty("text").GetString();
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
                    msgs.Add(new ChatMessage { Role = "assistant", Content = null, ToolCalls = calls });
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
    /// Anthropic clients ship ECMA-flavored patterns — lookaheads and Unicode
    /// property classes (<c>\p{Cc}</c>) — that stricter upstream validators
    /// (DeepSeek reported "is not a &quot;regex&quot;") refuse to compile.
    /// Schemas without either construct pass through untouched.
    /// </remarks>
    public static JsonElement SanitizeSchema(JsonElement schema)
    {
        var raw = schema.GetRawText();
        if (!raw.Contains(@"\p{", StringComparison.Ordinal)
            && !raw.Contains("(?!", StringComparison.Ordinal)
            && !raw.Contains("(?=", StringComparison.Ordinal))
            return schema;
        return RewriteSchemaNode(schema);
    }

    private static JsonElement RewriteSchemaNode(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new Dictionary<string, JsonElement>();
                foreach (var p in node.EnumerateObject())
                    obj[p.Name] = p.Name == "pattern" && p.Value.ValueKind == JsonValueKind.String
                        ? JsonSerializer.SerializeToElement(SanitizePattern(p.Value.GetString() ?? ""))
                        : RewriteSchemaNode(p.Value);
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
    /// Drops zero-width lookahead groups (<c>(?!…)</c>, <c>(?=…)</c>) — a
    /// naming-convention hint the model infers from the description anyway —
    /// and expands Unicode property classes to literal code-point ranges,
    /// which Python-flavored regex engines compile.
    /// </summary>
    public static string SanitizePattern(string pattern)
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

        if (!s.Contains(@"\p{", StringComparison.Ordinal))
            return s;

        var sb2 = new System.Text.StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (i + 2 < s.Length && s[i] == '\\' && s[i + 1] == 'p' && s[i + 2] == '{')
            {
                var end = s.IndexOf('}', i + 3);
                if (end > i + 3 && UnicodePropertyRanges.TryGetValue(s[(i + 3)..end], out var ranges))
                {
                    sb2.Append(ranges);
                    i = end;
                    continue;
                }
            }
            sb2.Append(s[i]);
        }
        return sb2.ToString();
    }

    // Property classes seen in Anthropic client schemas, expanded to the
    // ranges Python-flavored engines accept inside a character class.
    private static readonly Dictionary<string, string> UnicodePropertyRanges = new()
    {
        ["Cc"] = @"\x00-\x1f\x7f-\x9f",
        ["Cf"] = @"\u00ad\u0600-\u0605\u061c\u06dd\u070f\u08e2\u180e\u200b-\u200f\u2060-\u2064\u2066-\u206f\ufeff\ufff9-\ufffb",
        ["Zl"] = @"\u2028",
        ["Zp"] = @"\u2029",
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
            + (r.Tools?.Sum(t => t.InputSchema.GetRawText().Length + t.Name.Length + (t.Description?.Length ?? 0)) ?? 0);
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
    /// text or a given tool call appears and emitting the matching deltas.
    /// </summary>
    public async Task ChunkAsync(StreamChunk c, CancellationToken ct)
    {
        if (c.TextDelta is { Length: > 0 } text)
        {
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

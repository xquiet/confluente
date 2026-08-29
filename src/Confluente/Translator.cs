using System.Text.Json;
using Confluente.Wire;

namespace Confluente;

public static class Translator
{
    // ---- Anthropic Messages → OpenAI Chat Completions ----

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
                    Parameters = t.InputSchema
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

    // ---- token estimate (M0 heuristic; SharpToken calibration comes with the price store) ----

    public static int EstimateInputTokens(AnthropicRequest r)
    {
        var chars = (SystemText(r.System)?.Length ?? 0)
            + r.Messages.Sum(m => m.Content.ToString().Length)
            + (r.Tools?.Sum(t => t.InputSchema.GetRawText().Length + t.Name.Length + (t.Description?.Length ?? 0)) ?? 0);
        return Math.Max(1, chars / 4);
    }

    // ---- stop reason mapping ----

    public static string MapStopReason(string? finishReason) => finishReason switch
    {
        "tool_calls" => "tool_use",
        "length" => "max_tokens",
        _ => "end_turn"
    };

    // ---- non-streaming anthropic-wire completion → visible text ----

    // Concatenates the text blocks of a non-streaming Messages response
    // (thinking blocks excluded — invisible to the client's verdict parser).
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

    public StreamRelay(string model, Func<string, string, CancellationToken, Task> emit, string? messageId = null)
    {
        _model = model;
        _emit = emit;
        _messageId = messageId ?? "msg_" + Guid.NewGuid().ToString("N")[..24];
    }

    public async Task StartAsync(int inputTokens, CancellationToken ct)
    {
        var ev = new MessageStartEvent("message_start", new MsgStartMessage(
            _messageId, "message", "assistant", _model,
            null, null, new List<object>(), new UsageInfo(inputTokens, 1)));
        await _emit("message_start", JsonSerializer.Serialize(ev, Json.Snake), ct);
    }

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

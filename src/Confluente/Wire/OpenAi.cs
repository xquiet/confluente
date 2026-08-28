using System.Text.Json;
using System.Text.Json.Serialization;

namespace Confluente.Wire;

// ---- request DTOs (serialized to OpenAI-compat providers) ----

public sealed class ChatRequest
{
    public string Model { get; set; } = "";
    public List<ChatMessage> Messages { get; set; } = new();
    public List<OpenAiTool>? Tools { get; set; }

    [JsonPropertyName("tool_choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? ToolChoice { get; set; }

    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }

    public bool Stream { get; set; } = true;
    public List<string>? Stop { get; set; }

    [JsonPropertyName("stream_options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? StreamOptions => Stream ? new { include_usage = true } : null;
}

public sealed class ChatMessage
{
    public string Role { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Content { get; set; }

    [JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolCall>? ToolCalls { get; set; }

    [JsonPropertyName("tool_call_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; set; }
}

public sealed class ToolCall
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "function";
    public FunctionCall Function { get; set; } = new();
}

public sealed class FunctionCall
{
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed class OpenAiTool
{
    public string Type { get; set; } = "function";
    public FunctionDef Function { get; set; } = new();
}

public sealed class FunctionDef
{
    public string Name { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }
    public JsonElement Parameters { get; set; } = default;
}

// ---- response parsing ----

public sealed record ToolCallDelta(int Index, string? Id, string? Name, string? Arguments);

public sealed record StreamChunk(
    string? TextDelta, List<ToolCallDelta> ToolDeltas,
    string? FinishReason, int? PromptTokens, int? CompletionTokens);

public sealed record ChatMessageOut(
    string? Content, List<ToolCall>? ToolCalls,
    string? FinishReason, int? PromptTokens, int? CompletionTokens);

public static class OpenAiWire
{
    public static StreamChunk ParseChunk(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var chunk = new StreamChunk(null, new(), null, null, null);
        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var c = choices[0];
            if (c.TryGetProperty("delta", out var delta))
            {
                if (delta.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String)
                    chunk = chunk with { TextDelta = ct.GetString() };
                if (delta.TryGetProperty("tool_calls", out var tcs))
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var index = tc.TryGetProperty("index", out var ix) ? ix.GetInt32() : 0;
                        string? id = tc.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                        string? name = null, args = null;
                        if (tc.TryGetProperty("function", out var f))
                        {
                            name = f.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                            args = f.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                        }
                        chunk.ToolDeltas.Add(new ToolCallDelta(index, id, name, args));
                    }
                }
            }
            if (c.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                chunk = chunk with { FinishReason = fr.GetString() };
        }
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            // providers stream usage with null fields until the final chunk
            var p = u.TryGetProperty("prompt_tokens", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetInt32() : (int?)null;
            var ct2 = u.TryGetProperty("completion_tokens", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : (int?)null;
            chunk = chunk with { PromptTokens = p, CompletionTokens = ct2 };
        }
        return chunk;
    }

    public static ChatMessageOut ParseCompletion(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var choice = root.GetProperty("choices")[0];
        var msg = choice.GetProperty("message");
        string? content = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var calls = new List<ToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tcs))
        {
            foreach (var tc in tcs.EnumerateArray())
            {
                var f = tc.GetProperty("function");
                calls.Add(new ToolCall
                {
                    Id = tc.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "",
                    Function = new FunctionCall
                    {
                        Name = f.GetProperty("name").GetString() ?? "",
                        Arguments = f.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : ""
                    }
                });
            }
        }
        string? fr = choice.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String ? frEl.GetString() : null;
        int? pt = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
            && u.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
        int? ct2 = root.TryGetProperty("usage", out var u2) && u2.ValueKind == JsonValueKind.Object
            && u2.TryGetProperty("completion_tokens", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : null;
        return new ChatMessageOut(content, calls.Count > 0 ? calls : null, fr, pt, ct2);
    }
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Confluente.Wire;

// ---- request DTOs (serialized to OpenAI-compat providers) ----

/// <summary>
/// An OpenAI Chat Completions request, as produced by
/// <see cref="Confluente.Translator.ToChat"/>.
/// </summary>
/// <remarks>
/// Serialize with <see cref="Json.OpenAi"/> — DeepSeek and Kimi reject
/// PascalCase field names.
/// </remarks>
public sealed class ChatRequest
{
    /// <summary>Upstream model id.</summary>
    public string Model { get; set; } = "";

    /// <summary>Conversation turns in OpenAI shape.</summary>
    public List<ChatMessage> Messages { get; set; } = new();

    /// <summary>Tool definitions, or null when the request offers none.</summary>
    public List<OpenAiTool>? Tools { get; set; }

    /// <summary>
    /// Tool choice: the string form (<c>auto</c>/<c>required</c>/<c>none</c>)
    /// or an object naming one function.
    /// </summary>
    [JsonPropertyName("tool_choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? ToolChoice { get; set; }

    /// <summary>Maximum tokens to generate.</summary>
    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }

    /// <summary>Whether to stream the response.</summary>
    public bool Stream { get; set; } = true;

    /// <summary>Stop sequences.</summary>
    public List<string>? Stop { get; set; }

    /// <summary>
    /// Asks streaming providers to include a usage block in the final chunk;
    /// omitted for non-streaming requests, which report usage anyway.
    /// </summary>
    [JsonPropertyName("stream_options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? StreamOptions => Stream ? new { include_usage = true } : null;
}

/// <summary>
/// One OpenAI-shaped message. An assistant turn carries either text content or
/// tool calls, never both — hence the split in
/// <see cref="Confluente.Translator.ToChat"/>.
/// </summary>
public sealed class ChatMessage
{
    /// <summary><c>system</c>, <c>user</c>, <c>assistant</c> or <c>tool</c>.</summary>
    public string Role { get; set; } = "";

    /// <summary>Message content; null on an assistant turn that only calls tools.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Content { get; set; }

    /// <summary>Tool calls requested by the assistant.</summary>
    [JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolCall>? ToolCalls { get; set; }

    /// <summary>On a <c>tool</c>-role message, the call this result answers.</summary>
    [JsonPropertyName("tool_call_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; set; }

    /// <summary>
    /// The assistant's reasoning, when thinking mode is on. DeepSeek rejects
    /// the follow-up request of a tool-call turn with "The
    /// <c>reasoning_content</c> in the thinking mode must be passed back to
    /// the API" unless the turn's thinking travels here; mapped from the
    /// Anthropic <c>thinking</c> blocks the client echoes in history.
    /// </summary>
    [JsonPropertyName("reasoning_content"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningContent { get; set; }
}

/// <summary>One tool invocation requested by the model.</summary>
public sealed class ToolCall
{
    /// <summary>Call id, echoed by the matching tool result.</summary>
    public string Id { get; set; } = "";

    /// <summary>Always <c>function</c> in the phase-1 shape.</summary>
    public string Type { get; set; } = "function";

    /// <summary>The function name and its serialized arguments.</summary>
    public FunctionCall Function { get; set; } = new();
}

/// <summary>The function half of a <see cref="ToolCall"/>.</summary>
public sealed class FunctionCall
{
    /// <summary>Function name.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Arguments as a JSON string. Streamed in fragments, so this is only
    /// valid JSON once the call is complete.
    /// </summary>
    public string Arguments { get; set; } = "";
}

/// <summary>A tool definition in OpenAI shape.</summary>
public sealed class OpenAiTool
{
    /// <summary>Always <c>function</c>.</summary>
    public string Type { get; set; } = "function";

    /// <summary>The function signature.</summary>
    public FunctionDef Function { get; set; } = new();
}

/// <summary>A function signature offered to the model.</summary>
public sealed class FunctionDef
{
    /// <summary>Function name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Human-readable description, when the client supplied one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>JSON Schema of the parameters (the Anthropic input schema, verbatim).</summary>
    public JsonElement Parameters { get; set; } = default;
}

// ---- response parsing ----

/// <summary>One fragment of a streamed tool call.</summary>
/// <param name="Index">Tool-call index within the response, for reassembly.</param>
/// <param name="Id">Call id; sent only in the first fragment.</param>
/// <param name="Name">Function name; sent only in the first fragment.</param>
/// <param name="Arguments">A fragment of the arguments JSON.</param>
public sealed record ToolCallDelta(int Index, string? Id, string? Name, string? Arguments);

/// <summary>One parsed chunk of a streaming response.</summary>
/// <param name="TextDelta">Appended text, if any.</param>
/// <param name="ToolDeltas">Tool-call fragments in this chunk.</param>
/// <param name="FinishReason">Set on the final chunk of a choice.</param>
/// <param name="PromptTokens">Prompt tokens; null until the usage chunk.</param>
/// <param name="CompletionTokens">Completion tokens; null until the usage chunk.</param>
/// <param name="ReasoningDelta">Appended thinking text, if any (DeepSeek's
/// <c>reasoning_content</c> delta; some providers spell it <c>reasoning</c>).</param>
/// <param name="CachedTokens">Prompt tokens the provider served from its prefix
/// cache, when the usage object reports them; null otherwise.</param>
public sealed record StreamChunk(
    string? TextDelta, List<ToolCallDelta> ToolDeltas,
    string? FinishReason, int? PromptTokens, int? CompletionTokens,
    string? ReasoningDelta = null, int? CachedTokens = null);

/// <summary>A parsed non-streaming completion.</summary>
/// <param name="Content">Assistant text, if any.</param>
/// <param name="ToolCalls">Tool calls, or null when the model called none.</param>
/// <param name="FinishReason">The OpenAI finish reason.</param>
/// <param name="PromptTokens">Reported prompt tokens.</param>
/// <param name="CompletionTokens">Reported completion tokens.</param>
/// <param name="ReasoningContent">The assistant's thinking text, when the
/// model reports one.</param>
/// <param name="CachedTokens">Prompt tokens served from the provider's prefix
/// cache, when reported.</param>
public sealed record ChatMessageOut(
    string? Content, List<ToolCall>? ToolCalls,
    string? FinishReason, int? PromptTokens, int? CompletionTokens,
    string? ReasoningContent = null, int? CachedTokens = null);

/// <summary>
/// Parsers for OpenAI-compat response bodies. Defensive throughout: every
/// field is probed for presence and kind, because providers differ in which
/// they send and when.
/// </summary>
public static class OpenAiWire
{
    /// <summary>
    /// Parses one <c>data:</c> payload from a streaming response.
    /// </summary>
    /// <remarks>
    /// Providers stream a usage object with null fields until the final chunk,
    /// so token counts are read only when they are actually numbers.
    /// </remarks>
    /// <exception cref="JsonException">The payload is not valid JSON.</exception>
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
                if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                    chunk = chunk with { ReasoningDelta = rc.GetString() };
                else if (delta.TryGetProperty("reasoning", out var r2) && r2.ValueKind == JsonValueKind.String)
                    chunk = chunk with { ReasoningDelta = r2.GetString() };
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
            chunk = chunk with { PromptTokens = p, CompletionTokens = ct2, CachedTokens = ReadCachedTokens(u) };
        }
        return chunk;
    }

    /// <summary>
    /// Parses a non-streaming completion body, reading the first choice.
    /// </summary>
    /// <exception cref="JsonException">The body is not valid JSON.</exception>
    /// <exception cref="KeyNotFoundException">The body has no <c>choices</c> array.</exception>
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
        string? reasoning =
            msg.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String ? rc.GetString() :
            msg.TryGetProperty("reasoning", out var r2) && r2.ValueKind == JsonValueKind.String ? r2.GetString() : null;
        int? pt = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
            && u.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
        int? ct2 = root.TryGetProperty("usage", out var u2) && u2.ValueKind == JsonValueKind.Object
            && u2.TryGetProperty("completion_tokens", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : null;
        int? cached = root.TryGetProperty("usage", out var u3) && u3.ValueKind == JsonValueKind.Object
            ? ReadCachedTokens(u3) : null;
        return new ChatMessageOut(content, calls.Count > 0 ? calls : null, fr, pt, ct2, reasoning, cached);
    }

    /// <summary>
    /// Reads the prefix-cache hit count from a usage object. Providers spell
    /// it two ways: <c>prompt_tokens_details.cached_tokens</c> (OpenAI and the
    /// compatible endpoints) and DeepSeek's flat <c>prompt_cache_hit_tokens</c>.
    /// Null when neither is a number.
    /// </summary>
    public static int? ReadCachedTokens(JsonElement usage)
    {
        if (usage.TryGetProperty("prompt_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object
            && d.TryGetProperty("cached_tokens", out var c) && c.ValueKind == JsonValueKind.Number)
            return c.GetInt32();
        if (usage.TryGetProperty("prompt_cache_hit_tokens", out var h) && h.ValueKind == JsonValueKind.Number)
            return h.GetInt32();
        return null;
    }
}

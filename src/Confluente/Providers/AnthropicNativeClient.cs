// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Confluente.Wire;

namespace Confluente.Providers;

// ---- DTOs for the Anthropic-native passthrough (Z.ai /api/anthropic) ----
// Only the fields we rewrite are typed; everything else round-trips via
// JsonExtensionData, so unknown upstream fields are preserved verbatim.

/// <summary>
/// An SSE event envelope on the anthropic wire. Only the rewritten fields are
/// typed; everything else round-trips through <see cref="Extra"/>, so unknown
/// upstream fields survive verbatim.
/// </summary>
public sealed class NativeEnvelope
{
    /// <summary>Event type (<c>message_start</c>, <c>message_delta</c>, …).</summary>
    public string Type { get; set; } = "";

    /// <summary>Present on <c>message_start</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NativeMsg? Message { get; set; }

    /// <summary>Present on <c>message_delta</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NativeDelta? Delta { get; set; }

    /// <summary>
    /// Usage at the top level, where <c>message_delta</c> carries it —
    /// <c>message_start</c> nests it inside <see cref="Message"/> instead.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; set; }

    /// <summary>Every field not typed above, preserved on the round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The message object inside a <c>message_start</c> event.</summary>
public sealed class NativeMsg
{
    /// <summary>Upstream message id, passed through unchanged.</summary>
    public string Id { get; set; } = "";

    /// <summary>Model id — rewritten to the registry id on the way out.</summary>
    public string Model { get; set; } = "";

    /// <summary>Initial usage; some providers report zeros here.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; set; }

    /// <summary>Every field not typed above, preserved on the round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The delta object inside a <c>message_delta</c> event.</summary>
public sealed class NativeDelta
{
    /// <summary>Final stop reason, harvested for the ledger.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StopReason { get; set; }

    /// <summary>Usage, when the provider nests it here rather than at the top level.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; set; }

    /// <summary>Every field not typed above, preserved on the round trip.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A non-streaming Messages response on the anthropic wire.</summary>
public sealed class NativeCompletion
{
    /// <summary>Upstream message id.</summary>
    public string Id { get; set; } = "";

    /// <summary>Always <c>message</c>.</summary>
    public string Type { get; set; } = "";

    /// <summary>Always <c>assistant</c>.</summary>
    public string Role { get; set; } = "";

    /// <summary>Model id — rewritten to the registry id on the way out.</summary>
    public string Model { get; set; } = "";

    /// <summary>Stop reason, harvested for the ledger.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StopReason { get; set; }

    /// <summary>
    /// Every field not typed above — including <c>content</c> and
    /// <c>usage</c> — preserved on the round trip.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Prompt-cache counters harvested from an Anthropic usage object.</summary>
/// <param name="Read">Tokens served from the prefix cache; null when not reported.</param>
/// <param name="Write">Tokens written to the cache by this request; null when not reported.</param>
public readonly record struct NativeCacheUsage(int? Read, int? Write);

/// <summary>
/// Pure rewrite helpers for the anthropic-native relay, unit-testable without
/// HTTP.
/// </summary>
public static class NativeRelay
{
    /// <summary>
    /// Rewrites one upstream SSE event and harvests its usage.
    /// </summary>
    /// <remarks>
    /// The model id is rewritten so the gateway stays the model authority, and
    /// real usage plus <c>stop_reason</c> are extracted for the ledger.
    /// Unparseable data — pings, keepalives — passes through untouched rather
    /// than breaking the stream.
    /// </remarks>
    /// <param name="evt">SSE event name.</param>
    /// <param name="data">SSE data payload.</param>
    /// <param name="modelId">Registry model id to substitute.</param>
    /// <returns>The rewritten payload and any usage or stop reason it carried.</returns>
    public static (string Data, int? Input, int? Output, string? StopReason) RewriteEvent(
        string evt, string data, string modelId)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (evt == "message_start")
            {
                var env = doc.RootElement.Deserialize<NativeEnvelope>(Json.Snake);
                if (env?.Message != null)
                {
                    env.Message.Model = modelId;
                    int? input = ReadInt(env.Message.Usage, "input_tokens");
                    return (JsonSerializer.Serialize(env, Json.Snake), input, null, null);
                }
            }
            else if (evt == "message_delta")
            {
                var env = doc.RootElement.Deserialize<NativeEnvelope>(Json.Snake);
                if (env?.Delta != null)
                {
                    // Z.ai reports 0/0 in message_start; the real counts land here
                    int? output = ReadInt(env.Usage ?? env.Delta.Usage, "output_tokens");
                    int? input = ReadInt(env.Usage ?? env.Delta.Usage, "input_tokens");
                    return (JsonSerializer.Serialize(env, Json.Snake), input, output, env.Delta.StopReason);
                }
            }
        }
        catch (JsonException) { }
        return (data, null, null, null);
    }

    /// <summary>
    /// Rewrites a non-streaming response body's model id and extracts its
    /// usage and stop reason. An unparseable body is returned unchanged.
    /// </summary>
    public static (string Json, string? StopReason, int? Input, int? Output) RewriteCompletion(
        string body, string modelId)
    {
        try
        {
            var c = JsonSerializer.Deserialize<NativeCompletion>(body, Json.Snake);
            if (c != null)
            {
                c.Model = modelId;
                int? input = null, output = null;
                if (c.Extra != null && c.Extra.TryGetValue("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    input = ReadInt(u, "input_tokens");
                    output = ReadInt(u, "output_tokens");
                }
                return (JsonSerializer.Serialize(c, Json.Snake), c.StopReason, input, output);
            }
        }
        catch (JsonException) { }
        return (body, null, null, null);
    }

    /// <summary>
    /// Reads the prompt-cache counters from an Anthropic usage object:
    /// <c>cache_read_input_tokens</c> and <c>cache_creation_input_tokens</c>.
    /// </summary>
    /// <param name="usage">The <c>usage</c> object, or null.</param>
    public static NativeCacheUsage ReadCache(JsonElement? usage) =>
        new(ReadInt(usage, "cache_read_input_tokens"), ReadInt(usage, "cache_creation_input_tokens"));

    /// <summary>
    /// Pulls the cache counters out of a <c>message_start</c> /
    /// <c>message_delta</c> event; empty for any other event or unparseable
    /// data. Kept apart from <see cref="RewriteEvent"/> so that method's
    /// shape — and its callers — stay as they are.
    /// </summary>
    public static NativeCacheUsage ReadEventCache(string evt, string data)
    {
        if (evt is not ("message_start" or "message_delta")) return default;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            JsonElement? usage = null;
            if (evt == "message_start" && root.TryGetProperty("message", out var m)
                && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("usage", out var mu))
                usage = mu;
            else if (evt == "message_delta" && root.TryGetProperty("usage", out var du))
                usage = du;
            return ReadCache(usage);
        }
        catch (JsonException) { return default; }
    }

    /// <summary>Cache counters from a non-streaming response body; empty if unparseable.</summary>
    public static NativeCacheUsage ReadCompletionCache(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("usage", out var u)
                ? ReadCache(u) : default;
        }
        catch (JsonException) { return default; }
    }

    private static int? ReadInt(JsonElement? obj, string name) =>
        obj is JsonElement e && e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : null;

    /// <summary>
    /// Matches a model's inline tool-call JSON against the request's tools and
    /// returns the resolved tool name plus the argument JSON, or null when the
    /// text is not a call this request could execute.
    /// </summary>
    /// <remarks>
    /// Some local models (qwen2.5-coder on the Ollama anthropic leg) answer a
    /// tool-capable prompt with the call serialized as a TEXT block —
    /// <c>{"name": "Bash run a shell command", "arguments": {"command": "ls"}}</c> —
    /// instead of a <c>tool_use</c> block. Claude Code's client then parses
    /// that text as a malformed tool call (name <c>None</c>, null arguments).
    /// This matcher is deliberately conservative: it only fires when the
    /// emitted name resolves to a tool the request actually defined, so
    /// ordinary JSON answers pass through untouched.
    /// <para>
    /// Name resolution tries, in order: exact match; the text up to the first
    /// whitespace (models glue the description onto the name); the longest
    /// defined tool name that prefixes the emitted string.
    /// </para>
    /// </remarks>
    /// <param name="text">The whole text block the model emitted.</param>
    /// <param name="toolNames">Tool names from the client's request.</param>
    public static (string Name, string Args)? MatchInlineToolCall(string text, IEnumerable<string> toolNames)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("name", out var nm) || nm.ValueKind != JsonValueKind.String)
                return null;
            var emitted = nm.GetString();
            if (string.IsNullOrWhiteSpace(emitted)) return null;
            var resolved = ResolveToolName(emitted.Trim(), toolNames);
            if (resolved == null) return null;
            return (resolved, ExtractToolArgs(root));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Matches a text block that holds one or more inline tool calls and
    /// returns them in order, or null when the text does not start with a
    /// call this request could execute.
    /// </summary>
    /// <remarks>
    /// On a multi-step instruction qwen2.5-coder plans every step up front and
    /// emits all the calls in ONE text block (live-probed 2026-11-22, three
    /// shapes): the objects back to back separated by newlines; each object in
    /// its own <c>```json</c> fence; and either of those followed by prose
    /// (<c>DONE</c>). A single-object parse rejects all three, so the whole
    /// block reached Claude Code as text and no tool ran.
    /// <para>
    /// Still conservative: the FIRST JSON value must be an object whose name
    /// resolves to a tool the request defined, or nothing is converted.
    /// Reading stops at the first thing that is not such a call; whatever
    /// follows comes back in <paramref name="rest"/> and stays text.
    /// </para>
    /// </remarks>
    /// <param name="text">The whole text block the model emitted.</param>
    /// <param name="toolNames">Tool names from the client's request.</param>
    /// <param name="rest">Text left after the last call, trimmed; empty when none.</param>
    public static List<(string Name, string Args)>? MatchInlineToolCalls(
        string text, IEnumerable<string> toolNames, out string rest)
    {
        rest = "";
        var names = toolNames as IReadOnlyCollection<string> ?? toolNames.ToList();
        // Fence lines carry no content of their own; drop them so fenced and
        // bare calls parse the same way.
        var bytes = Encoding.UTF8.GetBytes(FenceLine.Replace(text, ""));
        var calls = new List<(string Name, string Args)>();
        var pos = 0;
        while (true)
        {
            while (pos < bytes.Length && bytes[pos] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t') pos++;
            if (pos >= bytes.Length || bytes[pos] != (byte)'{') break;
            if (ReadInlineCall(bytes.AsSpan(pos), names, out var consumed) is not { } call) break;
            calls.Add(call);
            pos += consumed;
        }
        if (calls.Count == 0) return null;
        rest = Encoding.UTF8.GetString(bytes, pos, bytes.Length - pos).Trim();
        return calls;
    }

    private static readonly Regex FenceLine = new(@"^[ \t]*```[A-Za-z]*[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    // Parses ONE JSON value off the front of the span. AllowMultipleValues is
    // what lets the reader stop there instead of rejecting what follows.
    private static (string Name, string Args)? ReadInlineCall(
        ReadOnlySpan<byte> utf8, IReadOnlyCollection<string> toolNames, out int consumed)
    {
        consumed = 0;
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { AllowMultipleValues = true });
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("name", out var nm) || nm.ValueKind != JsonValueKind.String) return null;
            var emitted = nm.GetString();
            if (string.IsNullOrWhiteSpace(emitted)) return null;
            var resolved = ResolveToolName(emitted.Trim(), toolNames);
            if (resolved == null) return null;
            consumed = (int)reader.BytesConsumed;
            return (resolved, ExtractToolArgs(root));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Matches every inline tool-call form the gateway knows: JSON objects
    /// (<see cref="MatchInlineToolCalls"/>), then Qwen's tagged form
    /// (<see cref="MatchFunctionTagCalls"/>).
    /// </summary>
    /// <param name="text">The whole text block the model emitted.</param>
    /// <param name="tools">Tools the client's request defined.</param>
    /// <param name="rest">Prose around the calls, trimmed; empty when none.</param>
    public static List<(string Name, string Args)>? MatchInline(
        string text, IReadOnlyCollection<AnthropicTool> tools, out string rest) =>
        MatchInlineToolCalls(text, tools.Select(t => t.Name), out rest) ??
        MatchFunctionTagCalls(text, tools, out rest);

    /// <summary>
    /// Matches tool calls written in Qwen's tagged form,
    /// <c>&lt;function=NAME&gt;&lt;parameter=KEY&gt;value&lt;/parameter&gt;&lt;/function&gt;</c>,
    /// with either <c>tool_call</c> wrapper tag missing. Returns null when
    /// the text does not end in such calls.
    /// </summary>
    /// <remarks>
    /// Qwen3-Coder-30B (Q3 GGUF on colibri 2.4.0, live-probed 2026-12-16)
    /// usually drops the OPENING <c>&lt;tool_call&gt;</c> and keeps the closing
    /// one, sometimes after a sentence of prose. Colibri recovers a call only
    /// when both tags are missing and there is no prose, so this shape came
    /// back as text with <c>end_turn</c> and no tool ran.
    /// <para>
    /// Conservative, because a quoted example must not become an executed
    /// call: the calls must start on their own line outside a code fence and
    /// run to the end of the text, and each one must name a defined tool,
    /// hold nothing but parameters, carry every required one and fit the
    /// declared types. One bad call and the whole block stays text.
    /// </para>
    /// </remarks>
    /// <param name="text">The whole text block the model emitted.</param>
    /// <param name="tools">Tools the client's request defined.</param>
    /// <param name="lead">Prose before the first call, trimmed; empty when none.</param>
    public static List<(string Name, string Args)>? MatchFunctionTagCalls(
        string text, IReadOnlyCollection<AnthropicTool> tools, out string lead)
    {
        lead = "";
        var first = FunctionTagStart.Match(text);
        if (!first.Success) return null;
        var before = text[..first.Index];
        if (before.Split("```").Length % 2 == 0) return null; // inside an open fence
        var calls = new List<(string Name, string Args)>();
        var pos = first.Index;
        while (pos < text.Length)
        {
            var m = FunctionTagCall.Match(text, pos);
            if (!m.Success) return null;
            var name = m.Groups[1].Value.Trim();
            if (tools.FirstOrDefault(t => t.Name == name) is not { } tool) return null;
            if (ReadTaggedArgs(m.Groups[2].Value, tool.InputSchema) is not { } args) return null;
            calls.Add((name, args));
            pos += m.Length;
        }
        lead = before.Trim();
        return calls;
    }

    private static readonly Regex FunctionTagStart = new(
        @"^[ \t]*(?:<tool_call>\s*)?<function=", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex FunctionTagCall = new(
        @"\G\s*(?:<tool_call>\s*)?<function=([^>\n]+)>(.*?)</function>\s*(?:</tool_call>\s*)?",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TaggedParameter = new(
        @"<parameter=([^>\n]+)>\r?\n?(.*?)\r?\n?</parameter>", RegexOptions.Singleline | RegexOptions.Compiled);

    // The tagged form carries no types: a value is text unless the tool's
    // schema says otherwise, in which case it must parse as that type.
    private static string? ReadTaggedArgs(string body, JsonElement schema)
    {
        if (TaggedParameter.Replace(body, "").Trim().Length > 0) return null;
        JsonElement props = default;
        var hasProps = schema.ValueKind == JsonValueKind.Object &&
                       schema.TryGetProperty("properties", out props) && props.ValueKind == JsonValueKind.Object;
        var args = new JsonObject();
        foreach (Match m in TaggedParameter.Matches(body))
        {
            var key = m.Groups[1].Value.Trim();
            var raw = m.Groups[2].Value;
            if (args.ContainsKey(key)) return null;
            string? type = null;
            if (hasProps && props.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Object &&
                prop.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                type = t.GetString();
            if (type is not ("integer" or "number" or "boolean" or "array" or "object"))
            {
                args[key] = raw;
                continue;
            }
            // Qwen's template renders Python literals for booleans
            var json = type == "boolean" ? raw.Trim().ToLowerInvariant() : raw.Trim();
            try
            {
                var value = JsonNode.Parse(json);
                var fits = (type, value?.GetValueKind()) switch
                {
                    ("integer" or "number", JsonValueKind.Number) => true,
                    ("boolean", JsonValueKind.True or JsonValueKind.False) => true,
                    ("array", JsonValueKind.Array) => true,
                    ("object", JsonValueKind.Object) => true,
                    _ => false
                };
                if (!fits) return null;
                args[key] = value;
            }
            catch (JsonException) { return null; }
        }
        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var required) &&
            required.ValueKind == JsonValueKind.Array)
            foreach (var r in required.EnumerateArray())
                if (r.ValueKind == JsonValueKind.String && !args.ContainsKey(r.GetString()!)) return null;
        return args.ToJsonString();
    }

    private static string? ResolveToolName(string emitted, IEnumerable<string> toolNames)
    {
        foreach (var t in toolNames)
            if (t == emitted) return t;
        var ws = emitted.IndexOfAny([' ', '\n', '\t']);
        if (ws > 0)
        {
            var head = emitted[..ws];
            foreach (var t in toolNames)
                if (t == head) return t;
        }
        string? best = null;
        foreach (var t in toolNames)
            if (emitted.StartsWith(t, StringComparison.Ordinal) && (best == null || t.Length > best.Length))
                best = t;
        return best;
    }

    private static string ExtractToolArgs(JsonElement root)
    {
        foreach (var key in new[] { "arguments", "input" })
        {
            if (!root.TryGetProperty(key, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Object) return v.GetRawText();
            if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "{}";
        }
        // arguments: null (or absent) is a call with empty input
        return "{}";
    }

    /// <summary>
    /// Rewrites a non-streaming Messages body whose only content block is
    /// inline tool-call text (one call or several, see
    /// <see cref="MatchInline"/>) into proper <c>tool_use</c> blocks.
    /// </summary>
    /// <returns>The rewritten body, or null when no conversion applies.</returns>
    public static string? ConvertInlineToolCall(string body, IReadOnlyCollection<AnthropicTool> tools)
    {
        try
        {
            var node = JsonNode.Parse(body);
            if (node is not JsonObject obj) return null;
            if (obj["content"] is not JsonArray content || content.Count != 1) return null;
            if (content[0] is not JsonObject block || block["type"]?.GetValue<string>() != "text") return null;
            var text = block["text"]?.GetValue<string>()?.Trim();
            if (text == null) return null;
            var calls = MatchInline(text, tools, out var rest);
            if (calls == null) return null;
            content.Clear();
            // Prose the model put around its calls stays, ahead of them: text
            // before tool_use is the order the Messages API itself produces.
            if (rest.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = rest });
            foreach (var (name, args) in calls)
            {
                JsonNode? argsNode = null;
                try { argsNode = JsonNode.Parse(args); } catch (JsonException) { }
                content.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = ToolUseId(),
                    ["name"] = name,
                    ["input"] = argsNode ?? new JsonObject()
                });
            }
            obj["stop_reason"] = "tool_use";
            return obj.ToJsonString(Json.Snake);
        }
        catch (JsonException) { return null; }
    }

    private static string ToolUseId() => "toolu_" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// Repairs a tool call's arguments when the model JSON-encoded a container
    /// (array or object) into a string field whose schema expects that
    /// container.
    /// </summary>
    /// <remarks>
    /// Z.ai models, faced with an <c>anyOf</c> schema that mixes a scalar and a
    /// container (<c>string</c> or <c>array</c>), pick the string branch and
    /// stuff the container into it as JSON text: <c>"[\"a\",\"b\"]"</c> instead
    /// of <c>["a","b"]</c>. The client asked for a container it can iterate,
    /// and the JSON-encoded string is the model's intent serialized wrong, so
    /// the gateway decodes it. Only a string that parses to a container whose
    /// kind the schema actually permits is touched — a plain string, a number,
    /// or a string the schema types as string stays byte-for-byte.
    /// </remarks>
    /// <param name="inputJson">The serialized tool arguments to repair.</param>
    /// <param name="schema">The tool's <c>input_schema</c>, or null when the tool sent none.</param>
    /// <returns>The repaired JSON, or <paramref name="inputJson"/> unchanged.</returns>
    public static string RepairToolInput(string inputJson, JsonElement? schema)
    {
        if (schema is not JsonElement s || s.ValueKind != JsonValueKind.Object ||
            !s.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            return inputJson;

        JsonDocument? doc = null;
        try { doc = JsonDocument.Parse(inputJson); }
        catch (JsonException) { return inputJson; } // empty or malformed — nothing to repair

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return inputJson;

            var changed = false;
            var outObj = new Dictionary<string, JsonElement>();
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.String &&
                    props.TryGetProperty(field.Name, out var prop) && prop.ValueKind == JsonValueKind.Object)
                {
                    var (array, obj) = ContainerKinds(prop);
                    if (array || obj)
                    {
                        var text = field.Value.GetString() ?? "";
                        var t = text.TrimStart();
                        if (t.StartsWith('[') || t.StartsWith('{'))
                        {
                            try
                            {
                                using var parsed = JsonDocument.Parse(t);
                                var kind = parsed.RootElement.ValueKind;
                                if ((kind == JsonValueKind.Array && array) || (kind == JsonValueKind.Object && obj))
                                {
                                    outObj[field.Name] = parsed.RootElement.Clone();
                                    changed = true;
                                    continue;
                                }
                            }
                            catch (JsonException) { /* not JSON — keep the string */ }
                        }
                    }
                }
                outObj[field.Name] = field.Value.Clone();
            }
            return changed ? JsonSerializer.Serialize(outObj) : inputJson;
        }
    }

    // Whether a property schema permits an array and/or an object value,
    // directly (`type`) or through any `anyOf`/`oneOf`/`allOf` branch.
    private static (bool Array, bool Object) ContainerKinds(JsonElement prop)
    {
        bool array = false, obj = false;
        void Note(JsonElement el)
        {
            if (el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
            {
                var v = t.GetString();
                array |= v == "array";
                obj |= v == "object";
            }
        }
        Note(prop);
        foreach (var key in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (prop.TryGetProperty(key, out var branches) && branches.ValueKind == JsonValueKind.Array)
                foreach (var b in branches.EnumerateArray())
                    if (b.ValueKind == JsonValueKind.Object)
                        Note(b);
        }
        return (array, obj);
    }

    /// <summary>
    /// Rewrites a string <c>tool_choice</c> into the object form upstream
    /// Anthropic requires. Values already in object form pass through.
    /// </summary>
    /// <remarks>
    /// Claude Code in gateway mode sends the string shorthand
    /// (<c>auto</c>/<c>any</c>/<c>tool</c>/<c>none</c>); upstream Anthropic
    /// answers that with "tool_choice: Input should be an object".
    /// </remarks>
    public static void NormalizeToolChoice(AnthropicRequest req)
    {
        if (req.ToolChoice is JsonElement e && e.ValueKind == JsonValueKind.String)
            req.ToolChoice = JsonSerializer.SerializeToElement(new { type = e.GetString() }, Json.Snake);
    }

    /// <summary>
    /// Removes <c>thinking</c> blocks from assistant history before the
    /// request goes upstream.
    /// </summary>
    /// <remarks>
    /// Assistant history from gateway-mode sessions carries client-synthesized
    /// thinking blocks whose signatures are client-generated, and upstream
    /// Anthropic validates signatures ("Invalid `signature` in `thinking`
    /// block"). Thinking is optional in history, so stripping it is safe.
    /// </remarks>
    public static void StripThinkingBlocks(AnthropicRequest req)
    {
        foreach (var msg in req.Messages)
        {
            if (msg.Role != "assistant" || msg.Content.ValueKind != JsonValueKind.Array)
                continue;
            var blocks = msg.Content.EnumerateArray()
                .Where(b => !(b.ValueKind == JsonValueKind.Object &&
                              b.TryGetProperty("type", out var t) &&
                              t.ValueKind == JsonValueKind.String && t.GetString() == "thinking"))
                .ToArray();
            if (blocks.Length != msg.Content.GetArrayLength())
                msg.Content = JsonSerializer.SerializeToElement(blocks);
        }
    }

    /// <summary>
    /// Prepends an empty <c>thinking</c> block to every assistant turn that
    /// carries a <c>tool_use</c> block but no thinking of its own.
    /// </summary>
    /// <remarks>
    /// Opt-in per provider (<c>backfill_thinking</c>) — see
    /// <see cref="ProviderDef.BackfillThinking"/>. Turns that already carry a
    /// <c>thinking</c> or <c>redacted_thinking</c> block, text-only turns and
    /// string content are left as they are.
    /// </remarks>
    /// <returns>True when at least one turn was rewritten.</returns>
    public static bool BackfillThinkingBlocks(AnthropicRequest req)
    {
        var changed = false;
        foreach (var msg in req.Messages)
        {
            if (msg.Role != "assistant" || msg.Content.ValueKind != JsonValueKind.Array)
                continue;
            bool hasToolUse = false, hasThinking = false;
            foreach (var b in msg.Content.EnumerateArray())
            {
                var type = b.ValueKind == JsonValueKind.Object && b.TryGetProperty("type", out var t) &&
                           t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                hasToolUse |= type == "tool_use";
                hasThinking |= type is "thinking" or "redacted_thinking";
            }
            if (!hasToolUse || hasThinking)
                continue;
            var blocks = new List<JsonElement>
            {
                JsonSerializer.SerializeToElement(new { type = "thinking", thinking = "", signature = "" })
            };
            blocks.AddRange(msg.Content.EnumerateArray());
            msg.Content = JsonSerializer.SerializeToElement(blocks);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Replaces each tool's <c>input_schema</c> with its sanitized form,
    /// returning the original tool list so the caller can restore it.
    /// </summary>
    /// <remarks>
    /// Opt-in per provider (<c>sanitize_schema</c>): Anthropic relays the
    /// client's schemas verbatim, while DeepSeek compiles every
    /// <c>pattern</c> and rejects the escapes Claude Code ships — the Artifact
    /// tool's <c>^[^\0]*$</c> among them — which 400s the whole request.
    /// Sanitizing is byte-identical for a schema with no pattern, so it costs
    /// nothing on the common path. The swap is undone by the caller: a failover
    /// re-route must send the client's own schemas.
    /// </remarks>
    /// <param name="req">The request to rewrite in place; never left rewritten.</param>
    /// <returns>The original tool list, or null when nothing needed rewriting.</returns>
    public static List<AnthropicTool>? SanitizeToolSchemas(AnthropicRequest req)
    {
        if (req.Tools is not { Count: > 0 } tools || !tools.Any(t => Translator.HasPattern(t.InputSchema)))
            return null;
        var originals = req.Tools;
        req.Tools = tools.Select(t => new AnthropicTool
        {
            Name = t.Name,
            Description = t.Description,
            InputSchema = Translator.SanitizeSchema(t.InputSchema)
        }).ToList();
        return originals;
    }

    /// <summary>
    /// Removes every <c>cache_control</c> member from the system prompt and
    /// each message's content, returning the originals so the caller can
    /// restore them after the wire call — same restore guarantee as every
    /// other mutation here.
    /// </summary>
    /// <remarks>
    /// Opt-in per provider (<c>strip_cache_control</c>): prompt caching is an
    /// Anthropic-account feature, and Claude Code marks a cache breakpoint on
    /// essentially every session's system prompt, so a provider whose
    /// validator rejects an unrecognized field needs it gone rather than
    /// found out live.
    /// </remarks>
    /// <param name="req">The request to rewrite in place; restored by the caller.</param>
    /// <returns>
    /// The original system element (or null when absent) and the original
    /// content of every message, in message order.
    /// </returns>
    public static (JsonElement? System, List<(AnthropicMessage Msg, JsonElement Content)> Contents) StripCacheControl(
        AnthropicRequest req)
    {
        JsonElement? savedSystem = null;
        if (req.System is JsonElement sys)
        {
            savedSystem = sys;
            req.System = StripCacheControlFromElement(sys);
        }
        var savedContents = new List<(AnthropicMessage, JsonElement)>();
        foreach (var msg in req.Messages)
        {
            savedContents.Add((msg, msg.Content));
            msg.Content = StripCacheControlFromElement(msg.Content);
        }
        return (savedSystem, savedContents);
    }

    private static JsonElement StripCacheControlFromElement(JsonElement el)
    {
        if (el.ValueKind is JsonValueKind.Undefined) return el;
        var node = JsonNode.Parse(el.GetRawText());
        if (node == null) return el;
        RemoveCacheControl(node);
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static void RemoveCacheControl(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("cache_control");
            foreach (var key in obj.Select(kv => kv.Key).ToList())
                RemoveCacheControl(obj[key]);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr) RemoveCacheControl(item);
        }
    }

    /// <summary>
    /// Injects an empty <c>signature</c> into any <c>thinking</c> content
    /// block of a non-streaming response body that closed without one. An
    /// unparseable or shapeless body is returned unchanged.
    /// </summary>
    /// <remarks>
    /// Opt-in per provider (<c>synthesize_signatures</c>) — the streaming
    /// counterpart is the signature-tracking block in
    /// <see cref="AnthropicNativeClient.StreamAsync"/>. See
    /// <see cref="ProviderDef.SynthesizeSignatures"/>.
    /// </remarks>
    public static string EnsureThinkingSignatures(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj || obj["content"] is not JsonArray content)
                return json;
            var changed = false;
            foreach (var block in content)
            {
                if (block is JsonObject b && b["type"]?.GetValue<string>() == "thinking" && b["signature"] == null)
                {
                    b["signature"] = "";
                    changed = true;
                }
            }
            return changed ? node.ToJsonString() : json;
        }
        catch (JsonException) { return json; }
    }
}

/// <summary>
/// Client headers picked off the incoming request and replayed upstream.
/// Values are raw; defaults and the beta merge are applied when the client is
/// constructed.
/// </summary>
/// <param name="XApp">The <c>x-app</c> header; defaults to <c>cli</c>.</param>
/// <param name="Beta">The <c>anthropic-beta</c> header, before merging.</param>
/// <param name="Version">The <c>anthropic-version</c> header.</param>
public sealed record NativeRequestHeaders(string? XApp, string? Beta, string? Version);

/// <summary>
/// Builds the <c>anthropic-beta</c> header value. Pure and unit-testable.
/// </summary>
/// <remarks>
/// Subscription tokens are rejected with a 401 unless the header carries
/// <c>oauth-2025-04-20</c>; the Claude Code compatible set also includes
/// <c>claude-code-20250219</c>.
/// </remarks>
public static class BetaHeaders
{
    /// <summary>Beta flag without which subscription tokens are rejected.</summary>
    public const string OAuth = "oauth-2025-04-20";

    /// <summary>Beta flag marking the request as Claude Code compatible.</summary>
    public const string ClaudeCode = "claude-code-20250219";

    /// <summary>
    /// Merges the client's value with the two required flags. Client values
    /// win and keep their order; the required flags are appended only when
    /// missing.
    /// </summary>
    public static string Merge(string? clientValue)
    {
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(clientValue))
            values.AddRange(clientValue.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0));
        foreach (var must in new[] { ClaudeCode, OAuth })
            if (!values.Contains(must, StringComparer.Ordinal))
                values.Add(must);
        return string.Join(",", values);
    }
}

/// <summary>
/// Subscription quota observability: the <c>unified-*</c>
/// utilization headers Anthropic sends on responses.
/// </summary>
/// <remarks>
/// Every field is null when the header is absent — the gateway never fails a
/// request over unparseable quota headers.
/// </remarks>
/// <param name="Unified5h">Rolling 5-hour utilization.</param>
/// <param name="Unified7d">Rolling 7-day utilization.</param>
/// <param name="OverageStatus">Whether the account is in overage.</param>
/// <param name="Status">Account verdict: allowed, allowed_warning or rejected.</param>
/// <param name="Reset5h">When the 5-hour window resets (unix seconds).</param>
/// <param name="Reset7d">When the 7-day window resets (unix seconds).</param>
public sealed record NativeQuota(string? Unified5h, string? Unified7d, string? OverageStatus,
    string? Status = null, string? Reset5h = null, string? Reset7d = null);

/// <summary>
/// Client for providers speaking the Anthropic Messages API natively.
/// </summary>
/// <remarks>
/// The incoming request is already in Messages format, so this leg is a
/// passthrough: re-serialize, POST to <c>{api_base}/v1/messages</c>, relay the
/// upstream SSE verbatim with the model id rewritten, and harvest real usage
/// for the ledger. Both entry points deep-clone the request before mutating
/// it, so the caller's object survives intact for a 429 failover re-route.
/// </remarks>
public sealed class AnthropicNativeClient
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _apiKey;
    private readonly string _xApp;
    private readonly string _beta;
    private readonly string _version;
    /// <summary>
    /// Prompt-cache counters from the last <see cref="StreamAsync"/> or
    /// <see cref="CompleteAsync"/> call; empty until one reports them. A
    /// property rather than a longer return tuple so existing callers keep
    /// their shape.
    /// </summary>
    public NativeCacheUsage Cache { get; private set; }

    private readonly bool _stripThinking;
    private readonly bool _repairToolInput;
    private readonly bool _sanitizeSchema;
    private readonly bool _backfillThinking;
    private readonly bool _stripToolChoice;
    private readonly bool _stripMetadata;
    private readonly bool _stripCacheControl;
    private readonly bool _synthesizeSignatures;
    private readonly bool _inlineToolCalls;
    private readonly bool _sendAuthHeader;
    private readonly bool _replayHeaders;

    /// <summary>Creates a client for one anthropic-wire provider.</summary>
    /// <param name="http">Shared HTTP client; its timeout should be infinite for streaming.</param>
    /// <param name="apiBase">Provider base URL.</param>
    /// <param name="apiKey">Bearer credential — a provider key or the client's passthrough OAuth token. Never logged.</param>
    /// <param name="headers">Client headers to replay upstream; defaults are applied when null.</param>
    /// <param name="stripThinking">
    /// Whether assistant-history <c>thinking</c> blocks are stripped before
    /// relay. True (default) for providers that validate thinking signatures;
    /// false for providers like DeepSeek that require the blocks back.
    /// </param>
    /// <param name="repairToolInput">
    /// Whether tool arguments are buffered and repaired for providers that
    /// JSON-encode <c>anyOf</c> containers into a string field (Z.ai).
    /// </param>
    /// <param name="sanitizeSchema">
    /// Whether tool <c>input_schema</c> patterns are rewritten into the
    /// portable regex subset before relay. False (default) for providers that
    /// take the client's schemas verbatim; true for providers whose validator
    /// rejects them (DeepSeek).
    /// </param>
    /// <param name="backfillThinking">
    /// Whether assistant tool-use turns missing a thinking block get an empty
    /// one. True for providers that demand thinking back on every tool-use
    /// turn (DeepSeek).
    /// </param>
    /// <param name="stripToolChoice">See <see cref="ProviderDef.StripToolChoice"/>.</param>
    /// <param name="stripMetadata">See <see cref="ProviderDef.StripMetadata"/>.</param>
    /// <param name="stripCacheControl">See <see cref="ProviderDef.StripCacheControl"/>.</param>
    /// <param name="synthesizeSignatures">See <see cref="ProviderDef.SynthesizeSignatures"/>.</param>
    /// <param name="inlineToolCalls">See <see cref="ProviderDef.InlineToolCalls"/>.</param>
    /// <param name="sendAuthHeader">
    /// Whether an <c>Authorization: Bearer</c> header goes upstream at all.
    /// False for an <c>auth: none</c> provider — an unauthenticated local
    /// endpoint gets no credential, not an empty one.
    /// </param>
    /// <param name="replayHeaders">See <see cref="ProviderDef.AnthropicHeaders"/>.</param>
    public AnthropicNativeClient(HttpClient http, string apiBase, string apiKey,
        NativeRequestHeaders? headers = null, bool stripThinking = true, bool repairToolInput = false,
        bool sanitizeSchema = false, bool backfillThinking = false, bool stripToolChoice = false,
        bool stripMetadata = false, bool stripCacheControl = false, bool synthesizeSignatures = false,
        bool inlineToolCalls = false, bool sendAuthHeader = true, bool replayHeaders = true)
    {
        _http = http;
        _apiBase = apiBase;
        _apiKey = apiKey;
        _xApp = string.IsNullOrWhiteSpace(headers?.XApp) ? "cli" : headers.XApp;
        _beta = BetaHeaders.Merge(headers?.Beta);
        _version = string.IsNullOrWhiteSpace(headers?.Version) ? "" : headers.Version;
        _stripThinking = stripThinking;
        _repairToolInput = repairToolInput;
        _sanitizeSchema = sanitizeSchema;
        _backfillThinking = backfillThinking;
        _stripToolChoice = stripToolChoice;
        _stripMetadata = stripMetadata;
        _stripCacheControl = stripCacheControl;
        _synthesizeSignatures = synthesizeSignatures;
        _inlineToolCalls = inlineToolCalls;
        _sendAuthHeader = sendAuthHeader;
        _replayHeaders = replayHeaders;
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        if (!_replayHeaders) return;
        // x-app always goes upstream (the gateway presents as the Claude
        // Code client); beta/version only when the client sent something.
        request.Headers.TryAddWithoutValidation("x-app", _xApp);
        if (_beta.Length > 0) request.Headers.TryAddWithoutValidation("anthropic-beta", _beta);
        if (_version.Length > 0) request.Headers.TryAddWithoutValidation("anthropic-version", _version);
    }

    /// <summary>
    /// Serializes <paramref name="req"/> for the wire, applying the narrow
    /// mutations the native leg needs — model id (optionally a different
    /// upstream name than the registry id), an optional forced
    /// <paramref name="stream"/> flag, <c>tool_choice</c> normalization, the
    /// thinking strip, and every other opt-in per-provider mutation
    /// (schema sanitization, tool_choice/metadata/cache_control stripping)
    /// — then restores <paramref name="req"/> to exactly its pre-call state
    /// before returning.
    /// </summary>
    /// <remarks>
    /// The restore is load-bearing, not cosmetic: two anthropic-wire providers
    /// can disagree on <c>strip_thinking</c>. A request stripped for Z.ai
    /// (which rejects client-synthesized signatures) must still carry its
    /// thinking blocks when the next attempt routes to DeepSeek
    /// (<c>strip_thinking: false</c>), which requires them back. Cloning the
    /// whole request for every attempt was the previous guarantee, at the cost
    /// of a full serialize plus deserialize of a multi-megabyte body; snapshot
    /// and restore of each touched field keeps the same guarantee without
    /// the second copy.
    /// </remarks>
    private static string SerializeForWire(AnthropicRequest req, string modelId, bool? stream, bool stripThinking,
        bool sanitizeSchema = false, bool backfillThinking = false, bool stripToolChoice = false,
        bool stripMetadata = false, bool stripCacheControl = false, string? wireModelId = null)
    {
        var savedModel = req.Model;
        var savedStream = req.Stream;
        var savedToolChoice = req.ToolChoice;
        var savedMetadata = req.Metadata;
        List<AnthropicTool>? savedTools = null;
        var savedContents = new List<(AnthropicMessage Msg, JsonElement Content)>();
        JsonElement? savedSystem = null;
        var savedCacheContents = new List<(AnthropicMessage Msg, JsonElement Content)>();
        try
        {
            NativeRelay.NormalizeToolChoice(req);
            if (stripToolChoice) req.ToolChoice = null;
            if (stripMetadata) req.Metadata = null;
            // Cache-control strip runs over the request as the client sent
            // it, before the thinking strip/backfill below touches assistant
            // content — the two mutations are independent, and restoring
            // this one last (see finally) puts the true original back
            // regardless of what the thinking mutation did in between.
            if (stripCacheControl)
                (savedSystem, savedCacheContents) = NativeRelay.StripCacheControl(req);
            if (sanitizeSchema) savedTools = NativeRelay.SanitizeToolSchemas(req);
            if (stripThinking || backfillThinking)
                foreach (var msg in req.Messages)
                    if (msg.Role == "assistant")
                        savedContents.Add((msg, msg.Content));
            if (stripThinking) NativeRelay.StripThinkingBlocks(req);
            else if (backfillThinking) NativeRelay.BackfillThinkingBlocks(req);
            req.Model = wireModelId ?? modelId;
            if (stream is { } s) req.Stream = s;
            return JsonSerializer.Serialize(req, Json.Snake);
        }
        finally
        {
            req.Model = savedModel;
            req.Stream = savedStream;
            req.ToolChoice = savedToolChoice;
            req.Metadata = savedMetadata;
            if (savedTools != null) req.Tools = savedTools;
            foreach (var (msg, content) in savedContents) msg.Content = content;
            if (stripCacheControl)
            {
                req.System = savedSystem;
                foreach (var (msg, content) in savedCacheContents) msg.Content = content;
            }
        }
    }

    // A malformed SSE event must not break the stream — the relay's contract is
    // that unparseable data passes through. Returns null on non-JSON input.
    private static JsonDocument? TryParse(string data)
    {
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Streams a Messages response, invoking <paramref name="onEvent"/> with
    /// each rewritten (event name, data) pair.
    /// </summary>
    /// <param name="req">The client's request; never mutated.</param>
    /// <param name="modelId">Registry model id to send upstream and report back.</param>
    /// <param name="onEvent">Receives each relayed SSE event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="wireModelId">
    /// The model name to send upstream, when it differs from
    /// <paramref name="modelId"/> (<see cref="ModelDef.Upstream"/>). Null
    /// sends <paramref name="modelId"/> itself — the historical behavior.
    /// </param>
    /// <returns>Harvested input/output tokens, stop reason, and quota headers.</returns>
    /// <exception cref="UpstreamException">The provider returned a non-success status.</exception>
    public async Task<(int? Input, int? Output, string? StopReason, NativeQuota Quota)> StreamAsync(
        AnthropicRequest req, string modelId, Func<string, string, Task> onEvent, CancellationToken ct,
        string? wireModelId = null)
    {
        // SerializeForWire applies the narrow mutations (model id, tool_choice
        // normalization, thinking strip) and restores req before returning, so
        // the caller's request survives intact for a 429 failover re-route.
        var body = SerializeForWire(req, modelId, stream: null, _stripThinking, _sanitizeSchema, _backfillThinking,
            _stripToolChoice, _stripMetadata, _stripCacheControl, wireModelId);
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase.TrimEnd('/') + "/v1/messages");
        if (_sendAuthHeader) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        ApplyHeaders(request);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new UpstreamException(response.StatusCode, err, RetryAfter(response));
        }
        var quota = HarvestQuota(response);

        // Tool argument repair: providers like Z.ai serialize an anyOf
        // container as a JSON string ("[\"a\",\"b\"]" for a string-or-array
        // field). Buffer each tool block's input_json_delta fragments and
        // re-emit the repaired input as a single delta at content_block_stop.
        var toolSchemas = new Dictionary<string, JsonElement>();
        if (_repairToolInput && req.Tools is { Count: > 0 })
            foreach (var t in req.Tools)
                if (t.InputSchema.ValueKind == JsonValueKind.Object)
                    toolSchemas[t.Name] = t.InputSchema;
        var toolBlocks = new HashSet<int>();
        var toolInput = new Dictionary<int, StringBuilder>();
        var toolNames = new Dictionary<int, string>();

        // Signature tracking: a provider with partial thinking support can
        // close a thinking block having never sent a signature_delta.
        // Tracked the same way as tool-argument buffering above — per-index
        // state built from content_block_start and consumed at
        // content_block_stop — but independent of it: signature synthesis
        // needs no tool schemas and must run even when repair_tool_input is
        // off.
        var thinkingBlocks = new HashSet<int>();
        var sigSeen = new Dictionary<int, bool>();
        var needsBlockTracking = toolSchemas.Count > 0 || _synthesizeSignatures;

        int? input = null, output = null;
        string? stop = null;
        // Inline-tool-call buffering: a flagged model can answer with the
        // tool call serialized as one TEXT block (see
        // NativeRelay.MatchInlineToolCall). The whole message must arrive
        // before the conversion decision, so events are collected and
        // replayed after EOF. Only active when the request carried tools —
        // a plain chat answer is never converted.
        // message_start and ping are exempt: neither takes part in the
        // conversion, and on a slow local engine they are all the client
        // hears during a prefill that can last minutes (colibri pings about
        // every 10 s). Holding them back looks like a dead connection.
        var inlineBuffered = _inlineToolCalls && req.Tools is { Count: > 0 };
        var buffered = inlineBuffered ? new List<(string Evt, string Data)>() : null;

        async Task ProcessEvent(string evt, string data)
        {
            var emit = true;
            // Tool-argument repair is only possible when the request
            // actually carried tools with an object input_schema, and
            // signature synthesis is opt-in per provider. Gate the
            // whole buffering path on needing either: providers with
            // both off (deepseek, kimi, qwen) pay no per-event parse,
            // and a malformed event passes through untouched — the
            // relay's contract — instead of throwing.
            if (needsBlockTracking)
            {
                using var d = TryParse(data);
                if (d != null)
                {
                    var root = d.RootElement;
                    if (evt == "content_block_start")
                    {
                        if (root.TryGetProperty("content_block", out var cb) &&
                            cb.TryGetProperty("type", out var cbt))
                        {
                            var cbType = cbt.GetString();
                            var idx = root.GetProperty("index").GetInt32();
                            if (toolSchemas.Count > 0 && cbType == "tool_use")
                            {
                                toolBlocks.Add(idx);
                                toolInput[idx] = new StringBuilder();
                                toolNames[idx] = cb.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                            }
                            if (_synthesizeSignatures && cbType == "thinking")
                            {
                                thinkingBlocks.Add(idx);
                                sigSeen[idx] = false;
                            }
                        }
                    }
                    else if (evt == "content_block_delta")
                    {
                        if (root.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number &&
                            root.TryGetProperty("delta", out var dl) && dl.TryGetProperty("type", out var dlt))
                        {
                            var idx = idxEl.GetInt32();
                            var dType = dlt.GetString();
                            if (toolBlocks.Contains(idx) && dType == "input_json_delta" &&
                                        dl.TryGetProperty("partial_json", out var pj))
                                    {
                                        toolInput[idx].Append(pj.GetString());
                                        emit = false;
                                    }
                                    if (thinkingBlocks.Contains(idx) && dType == "signature_delta")
                                        sigSeen[idx] = true;
                                }
                            }
                            else if (evt == "content_block_stop")
                            {
                                if (root.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number)
                                {
                                    var idx = idxEl.GetInt32();
                                    if (toolBlocks.Contains(idx))
                                    {
                                        var hasSchema = toolSchemas.TryGetValue(toolNames[idx], out var sc);
                                        var repaired = NativeRelay.RepairToolInput(toolInput[idx].ToString(), hasSchema ? sc : (JsonElement?)null);
                                        await onEvent("content_block_delta", JsonSerializer.Serialize(new
                                        {
                                            type = "content_block_delta",
                                            index = idx,
                                            delta = new { type = "input_json_delta", partial_json = repaired }
                                        }));
                                        toolBlocks.Remove(idx);
                                        toolInput.Remove(idx);
                                        toolNames.Remove(idx);
                                    }
                                    if (thinkingBlocks.Contains(idx))
                                    {
                                        if (!sigSeen.GetValueOrDefault(idx))
                                            await onEvent("content_block_delta", JsonSerializer.Serialize(new
                                            {
                                                type = "content_block_delta",
                                                index = idx,
                                                delta = new { type = "signature_delta", signature = "" }
                                            }));
                                        thinkingBlocks.Remove(idx);
                                        sigSeen.Remove(idx);
                                    }
                                }
                            }
                        }
                    }

            var r = NativeRelay.RewriteEvent(evt, data, modelId);
            var cu = NativeRelay.ReadEventCache(evt, data);
            // message_start carries the cache counters on Anthropic; some
            // providers repeat or only finalize them in message_delta.
            if (cu.Read is int cr && cr > 0 || Cache.Read == null) Cache = Cache with { Read = cu.Read ?? Cache.Read };
            if (cu.Write is int cw && cw > 0 || Cache.Write == null) Cache = Cache with { Write = cu.Write ?? Cache.Write };
            // Z.ai reports 0 in message_start and the real counts in
            // message_delta — treat 0 as "not yet known".
            if (r.Input is int i && i > 0) input = i;
            if (r.Output is int o && o > 0) output = o;
            stop ??= r.StopReason;
            if (emit) await onEvent(evt, r.Data);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? evt = null, data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (line.Length == 0)
            {
                if (evt != null && data != null)
                {
                    if (buffered != null && evt is not ("message_start" or "ping")) buffered.Add((evt, data));
                    else await ProcessEvent(evt, data);
                }
                evt = null;
                data = null;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal)) evt = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
        }
        if (evt != null && data != null) // no trailing blank line
        {
            if (buffered != null) buffered.Add((evt, data));
            else await ProcessEvent(evt, data);
        }
        if (buffered != null)
        {
            foreach (var (e, d) in ConvertInlineStream(buffered, req.Tools!, modelId))
                await ProcessEvent(e, d);
        }
        return (input, output, stop, quota);
    }

    /// <summary>
    /// Replaces a single-text-block message whose text is one or more inline
    /// tool calls (see <see cref="NativeRelay.MatchInline"/>) with the equivalent
    /// <c>tool_use</c> event sequence. Returns the events unchanged when no
    /// conversion applies.
    /// </summary>
    /// <param name="events">The upstream's buffered SSE events, in arrival order.</param>
    /// <param name="tools">Tools the client's request defined.</param>
    /// <param name="modelId">Registry model id of the route.</param>
    /// <returns>The event sequence to relay to the client.</returns>
    public static List<(string Evt, string Data)> ConvertInlineStream(
        List<(string Evt, string Data)> events, List<AnthropicTool> tools, string modelId)
    {
        // Walk the buffered events once: count blocks and collect the text of
        // a single text block. Anything but exactly one text block is left
        // alone — a mixed answer is a real answer, not a malformed tool call.
        var blocks = new Dictionary<int, string>();
        var text = new Dictionary<int, StringBuilder>();
        var hasToolUse = false;
        foreach (var (evt, data) in events)
        {
            using var d = TryParse(data);
            if (d == null) continue;
            var root = d.RootElement;
            if (evt == "content_block_start" && root.TryGetProperty("index", out var i0) &&
                root.TryGetProperty("content_block", out var cb) && cb.TryGetProperty("type", out var t0))
            {
                var type = t0.GetString();
                if (type == "tool_use") { hasToolUse = true; break; }
                blocks[i0.GetInt32()] = type ?? "";
            }
            else if (evt == "content_block_delta" && root.TryGetProperty("index", out var i1) &&
                     root.TryGetProperty("delta", out var dl) && dl.TryGetProperty("type", out var t1) &&
                     t1.GetString() == "text_delta" && dl.TryGetProperty("text", out var tx))
            {
                var idx = i1.GetInt32();
                if (blocks.TryGetValue(idx, out var bt) && bt == "text")
                {
                    if (!text.TryGetValue(idx, out var sb)) text[idx] = sb = new StringBuilder();
                    sb.Append(tx.GetString());
                }
            }
        }
        if (hasToolUse || blocks.Count != 1 || !text.TryGetValue(blocks.Keys.First(), out var body)) return events;
        var calls = NativeRelay.MatchInline(body.ToString().Trim(), tools, out var rest);
        if (calls == null) return events;
        // message_start must stay FIRST: the Anthropic SDK's stream
        // accumulator rejects a content_block_start that arrives before it
        // ("Unexpected event order"). Appending it after the rebuilt blocks,
        // as this did until 2026-11-22, produced exactly that order.
        var converted = events.Where(e => e.Evt == "message_start").ToList();
        var index = 0;
        // Surrounding prose stays as a text block ahead of the calls, as in
        // NativeRelay.ConvertInlineToolCall.
        if (rest.Length > 0)
        {
            converted.Add(("content_block_start", JsonSerializer.Serialize(
                new { type = "content_block_start", index, content_block = new { type = "text", text = "" } }, Json.Snake)));
            converted.Add(("content_block_delta", JsonSerializer.Serialize(
                new { type = "content_block_delta", index, delta = new { type = "text_delta", text = rest } }, Json.Snake)));
            converted.Add(("content_block_stop", JsonSerializer.Serialize(
                new { type = "content_block_stop", index }, Json.Snake)));
            index++;
        }
        foreach (var (name, args) in calls)
        {
            var start = new
            {
                type = "content_block_start",
                index,
                content_block = new { type = "tool_use", id = "toolu_" + Guid.NewGuid().ToString("N")[..8], name, input = new { } }
            };
            var delta = new
            {
                type = "content_block_delta",
                index,
                delta = new { type = "input_json_delta", partial_json = args }
            };
            converted.Add(("content_block_start", JsonSerializer.Serialize(start, Json.Snake)));
            converted.Add(("content_block_delta", JsonSerializer.Serialize(delta, Json.Snake)));
            converted.Add(("content_block_stop", JsonSerializer.Serialize(new { type = "content_block_stop", index }, Json.Snake)));
            index++;
        }
        // Close with the upstream's own message_delta (usage) and
        // message_stop; force stop_reason to tool_use. The model id in
        // message_start is rewritten later, in ProcessEvent.
        foreach (var (evt, data) in events)
        {
            if (evt == "message_stop") converted.Add((evt, data));
            if (evt == "message_delta")
            {
                using var d = TryParse(data);
                if (d != null)
                {
                    var node = JsonNode.Parse(d.RootElement.GetRawText()) as JsonObject;
                    if (node?["delta"] is JsonObject deltaObj) deltaObj["stop_reason"] = "tool_use";
                    if (node != null) converted.Add((evt, node.ToJsonString(Json.Snake)));
                    else converted.Add((evt, data));
                }
                else converted.Add((evt, data));
            }
        }
        return converted;
    }

    /// <summary>
    /// Requests a non-streaming Messages response, forcing
    /// <c>stream: false</c> on the wire.
    /// </summary>
    /// <param name="req">The client's request; never mutated.</param>
    /// <param name="modelId">Registry model id to send upstream and report back.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="wireModelId">
    /// The model name to send upstream, when it differs from
    /// <paramref name="modelId"/> (<see cref="ModelDef.Upstream"/>). Null
    /// sends <paramref name="modelId"/> itself — the historical behavior.
    /// </param>
    /// <returns>
    /// The rewritten response body, ready to write to the client, plus the
    /// harvested stop reason, token counts and quota headers.
    /// </returns>
    /// <exception cref="UpstreamException">The provider returned a non-success status.</exception>
    public async Task<(string Json, string? StopReason, int? Input, int? Output, NativeQuota Quota)> CompleteAsync(
        AnthropicRequest req, string modelId, CancellationToken ct, string? wireModelId = null)
    {
        // stream is forced false on the wire; req itself is restored, so the
        // caller keeps its stream flag for a failover re-route.
        var outbound = SerializeForWire(req, modelId, stream: false, _stripThinking, _sanitizeSchema, _backfillThinking,
            _stripToolChoice, _stripMetadata, _stripCacheControl, wireModelId);
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase.TrimEnd('/') + "/v1/messages");
        if (_sendAuthHeader) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        ApplyHeaders(request);
        request.Content = new StringContent(outbound, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new UpstreamException(response.StatusCode, err, RetryAfter(response));
        }
        var quota = HarvestQuota(response);
        var body = await response.Content.ReadAsStringAsync(ct);
        var r = NativeRelay.RewriteCompletion(body, modelId);
        Cache = NativeRelay.ReadCompletionCache(body);
        var json = _synthesizeSignatures ? NativeRelay.EnsureThinkingSignatures(r.Json) : r.Json;
        var stopReason = r.StopReason;
        if (_inlineToolCalls && req.Tools is { Count: > 0 } &&
            NativeRelay.ConvertInlineToolCall(json, req.Tools) is { } converted)
        {
            json = converted;
            stopReason = "tool_use";
        }
        return (json, stopReason, r.Input, r.Output, quota);
    }

    private static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } d ? (int)Math.Ceiling(d.TotalSeconds) : null;

    private static NativeQuota HarvestQuota(HttpResponseMessage response)
    {
        // Anthropic sends these under the anthropic-ratelimit- prefix; the bare
        // names the plan listed never appear on the wire, so harvesting only
        // those left every ledger row null.
        string? Get(string name) =>
            response.Headers.TryGetValues("anthropic-ratelimit-" + name, out var v)
                || response.Headers.TryGetValues(name, out v)
                ? v.FirstOrDefault() : null;
        return new NativeQuota(
            Get("unified-5h-utilization"),
            Get("unified-7d-utilization"),
            Get("unified-overage-status"),
            Get("unified-status"),
            Get("unified-5h-reset"),
            Get("unified-7d-reset"));
    }
}

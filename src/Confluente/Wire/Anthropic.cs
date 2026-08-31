using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Confluente.Wire;

public static class Json
{
    // snake_case policy: used for both parsing Claude Code requests and
    // emitting the Anthropic wire format (input_tokens, stop_reason, ...).
    public static readonly JsonSerializerOptions Snake = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    // camelCase policy: the OpenAI-compat wire (ChatRequest DTOs). DeepSeek
    // and Kimi are case-sensitive — a PascalCase body gets a 400 "missing
    // field `messages`" (only caught live, mocks don't validate shape).
    public static readonly JsonSerializerOptions OpenAi = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}

// ---- request DTOs (deserialized from Claude Code) ----

public sealed class AnthropicRequest
{
    public string Model { get; set; } = "";
    public int MaxTokens { get; set; } = 4096;
    public List<AnthropicMessage> Messages { get; set; } = new();
    // Claude Code sends system as an ARRAY of content blocks (with
    // cache_control), not a bare string — typed as JsonElement so both
    // shapes parse and the array passes through to the anthropic leg
    // verbatim (caught live 2026-08-28: string? → 400 malformed request).
    // WhenWritingNull on the optionals: upstream Anthropic rejects explicit
    // nulls ("tool_choice: Input should be an object", "system: Input should
    // be a valid array") — absent fields must stay absent, not become null.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? System { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AnthropicTool>? Tools { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ToolChoice { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? StopSequences { get; set; }
    // Claude Code permission classifiers (auto mode, subagent handoff review,
    // sandbox gates) mark their requests with query_source: "auto_mode".
    // Reliable discriminator — the model field is just the conversation model
    // on third-party sessions. Client-internal extension: Program.cs nulls it
    // after the classifier check so it never reaches any upstream.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuerySource { get; set; }
    // null = field absent. Classifier calls use the SDK's NON-streaming
    // create() (no stream field) and parse a JSON message; main-loop requests
    // always set stream: true explicitly. Defaulting this to true made the
    // gateway answer SSE to a JSON client — the "Classifier errors" the auto
    // mode was dying on.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Stream { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Thinking { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Metadata { get; set; }
}

public sealed class AnthropicMessage
{
    public string Role { get; set; } = "";
    public JsonElement Content { get; set; } = default;
}

public sealed class AnthropicTool
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public JsonElement InputSchema { get; set; } = default;
}

// ---- response event payloads (serialized to Claude Code) ----

public sealed record UsageInfo(int InputTokens, int OutputTokens);
public sealed record UsageOut(int OutputTokens);

public sealed record MsgStartMessage(
    string Id, string Type, string Role, string Model,
    string? StopReason, string? StopSequence, List<object> Content, UsageInfo Usage);
public sealed record MessageStartEvent(string Type, MsgStartMessage Message);

public sealed record TextBlock(string Type, string Text);
public sealed record ToolUseBlock(string Type, string Id, string Name, object Input);
public sealed record BlockStartEvent(string Type, int Index, object ContentBlock);

public sealed record TextDelta(string Type, string Text);
public sealed record InputJsonDelta(string Type, string PartialJson);
public sealed record DeltaEvent(string Type, int Index, object Delta);

public sealed record BlockStopEvent(string Type, int Index);

public sealed record MessageDeltaPayload(string StopReason, string? StopSequence);
public sealed record MessageDeltaEvent(string Type, MessageDeltaPayload Delta, UsageOut Usage);

public sealed record MessageStopEvent(string Type);

// ---- SSE writer ----

public sealed class SseWriter : IAsyncDisposable
{
    private readonly StreamWriter _w;

    public SseWriter(Stream s) =>
        _w = new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\n" };

    public async Task EventAsync(string name, string dataJson, CancellationToken ct)
    {
        await _w.WriteAsync($"event: {name}\n");
        await _w.WriteAsync($"data: {dataJson}\n\n");
        await _w.FlushAsync(ct);
    }

    public async ValueTask DisposeAsync() => await _w.DisposeAsync();
}

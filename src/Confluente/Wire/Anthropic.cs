// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Confluente.Wire;

/// <summary>
/// The two JSON serializer policies the gateway needs. Using the wrong one is
/// a live-only failure — mocks do not validate field casing.
/// </summary>
public static class Json
{
    /// <summary>
    /// snake_case: parsing Claude Code requests and emitting the Anthropic
    /// wire format (<c>input_tokens</c>, <c>stop_reason</c>, …).
    /// </summary>
    public static readonly JsonSerializerOptions Snake = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    /// <summary>
    /// camelCase: the OpenAI-compat wire (<see cref="ChatRequest"/> DTOs).
    /// </summary>
    /// <remarks>
    /// DeepSeek and Kimi are case-sensitive here — a PascalCase body gets a
    /// 400 "missing field `messages`".
    /// </remarks>
    public static readonly JsonSerializerOptions OpenAi = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}

// ---- request DTOs (deserialized from Claude Code) ----

/// <summary>
/// An incoming Anthropic Messages request, as Claude Code sends it.
/// </summary>
/// <remarks>
/// Optional fields carry <c>WhenWritingNull</c> because upstream Anthropic
/// rejects explicit nulls ("tool_choice: Input should be an object",
/// "system: Input should be a valid array") — an absent field must stay
/// absent on the way out, not become null.
/// </remarks>
public sealed class AnthropicRequest
{
    /// <summary>
    /// Requested model: <c>auto</c> for two-driver routing, or a registry id
    /// to force one. Rewritten to the concrete id before going upstream.
    /// </summary>
    public string Model { get; set; } = "";

    /// <summary>Maximum tokens to generate. Feeds the context-window filter.</summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary>The conversation turns, oldest first.</summary>
    public List<AnthropicMessage> Messages { get; set; } = new();

    /// <summary>
    /// System prompt. Claude Code sends an ARRAY of content blocks (with
    /// <c>cache_control</c>), not a bare string — typed as
    /// <see cref="JsonElement"/> so both shapes parse and the array passes
    /// through to the anthropic leg verbatim. Caught live 2026-08-28: typing
    /// this as <c>string?</c> produced a 400 malformed request.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? System { get; set; }

    /// <summary>Tool definitions; their count and schema shape drive capability derivation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AnthropicTool>? Tools { get; set; }

    /// <summary>
    /// Tool choice directive. Claude Code in gateway mode sends the string
    /// shorthand, which <c>NativeRelay.NormalizeToolChoice</c> rewrites to the
    /// object form upstream Anthropic requires.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ToolChoice { get; set; }

    /// <summary>
    /// Stop sequences. Also the classifier's tag selector: the presence of
    /// <c>&lt;/severity&gt;</c> chooses the severity verdict format.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? StopSequences { get; set; }

    /// <summary>
    /// Claude Code permission classifiers (auto mode, subagent handoff review,
    /// sandbox gates) mark their requests with <c>query_source: "auto_mode"</c>.
    /// </summary>
    /// <remarks>
    /// A reliable discriminator — the <c>model</c> field is just the
    /// conversation model on third-party sessions. This is a client-internal
    /// extension, not an Anthropic field: the request handler nulls it after
    /// the classifier check so it never reaches any upstream.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuerySource { get; set; }

    /// <summary>
    /// Whether to stream. Null means the field was absent.
    /// </summary>
    /// <remarks>
    /// Nullability is load-bearing. Classifier calls use the SDK's
    /// NON-streaming <c>create()</c> (no <c>stream</c> field) and parse a JSON
    /// message; main-loop requests always set <c>stream: true</c> explicitly.
    /// Defaulting this to true made the gateway answer SSE to a JSON client —
    /// the "Classifier errors" auto mode was dying on.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Stream { get; set; }

    /// <summary>
    /// Extended-thinking directive. Its mere presence adds the
    /// <c>thinking</c> capability requirement; models with an
    /// <c>always_on</c>/<c>requires_on</c> policy get it rewritten for
    /// classifier requests.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Thinking { get; set; }

    /// <summary>Opaque client metadata, passed through untouched.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Metadata { get; set; }

    /// <summary>
    /// Every body field the gateway does not type, kept so the anthropic wire
    /// can forward it verbatim.
    /// </summary>
    /// <remarks>
    /// The fields Claude Code sends grow with every release and several are
    /// load-bearing when they survive: <c>safeguards</c> carries the client's
    /// request for server-side auto-mode checks, and dropping it silently
    /// turns the feature off (Claude Code then falls back to its own billed
    /// classifier calls). The class-level remark is the general rule —
    /// OpenAI-format upstreams get a bridged body built from the typed fields
    /// only, so nothing unknown is forwarded there.
    /// </remarks>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// A deep copy independent of this instance, so a caller can mutate the
    /// copy (thinking, max_tokens, model, …) without touching the original —
    /// the original must survive intact for a failover re-route.
    /// </summary>
    public AnthropicRequest Clone() =>
        JsonSerializer.Deserialize<AnthropicRequest>(JsonSerializer.Serialize(this, Json.Snake), Json.Snake)!;
}

/// <summary>One conversation turn.</summary>
public sealed class AnthropicMessage
{
    /// <summary><c>user</c> or <c>assistant</c>.</summary>
    public string Role { get; set; } = "";

    /// <summary>
    /// Either a bare string or an array of content blocks (<c>text</c>,
    /// <c>image</c>, <c>tool_use</c>, <c>tool_result</c>, <c>thinking</c>);
    /// kept as a <see cref="JsonElement"/> so both shapes survive a round trip.
    /// </summary>
    public JsonElement Content { get; set; } = default;
}

/// <summary>One tool definition offered to the model.</summary>
public sealed class AnthropicTool
{
    /// <summary>Tool name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Human-readable description, if the client sent one.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// JSON Schema for the tool's input. Its shape decides the tool-use tier —
    /// see <see cref="Confluente.Capabilities.IsComplexSchema"/>.
    /// </summary>
    /// <remarks>
    /// A tool sent with no <c>input_schema</c> deserializes to
    /// <c>default(JsonElement)</c> (<see cref="JsonValueKind.Undefined"/>),
    /// which cannot be written to the wire — <see cref="JsonElement.WriteTo"/>
    /// throws. On write the <see cref="UndefinedInputSchemaConverter"/>
    /// substitutes the no-argument object schema (upstream Anthropic requires
    /// an <c>input_schema</c>), mirroring what
    /// <c>Translator.SanitizeSchema</c> does on the OpenAI leg.
    /// </remarks>
    [JsonConverter(typeof(UndefinedInputSchemaConverter))]
    public JsonElement InputSchema { get; set; } = default;
}

/// <summary>
/// Writes a tool's <see cref="JsonElement"/> schema, substituting
/// <c>{"type":"object","properties":{}}</c> when the property is at its
/// default (<see cref="JsonValueKind.Undefined"/>) because the client sent
/// no <c>input_schema</c>. Reads pass through unchanged.
/// </summary>
public sealed class UndefinedInputSchemaConverter : JsonConverter<JsonElement>
{
    /// <summary>
    /// Passes the schema JSON through unchanged.
    /// </summary>
    public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonElement.ParseValue(ref reader);

    /// <summary>
    /// Writes the schema, substituting the no-argument object schema when the
    /// property is at its default (<see cref="JsonValueKind.Undefined"/>).
    /// </summary>
    public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WriteStartObject("properties");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        else
        {
            value.WriteTo(writer);
        }
    }
}

// ---- response event payloads (serialized to Claude Code) ----

/// <summary>Token usage on a response.</summary>
/// <param name="InputTokens">Prompt tokens.</param>
/// <param name="OutputTokens">Completion tokens.</param>
public sealed record UsageInfo(int InputTokens, int OutputTokens);

/// <summary>Output-only usage, as carried on <c>message_delta</c>.</summary>
/// <param name="OutputTokens">Completion tokens.</param>
public sealed record UsageOut(int OutputTokens);

/// <summary>The <c>message</c> object nested inside <c>message_start</c>.</summary>
/// <param name="Id">Synthesized message id.</param>
/// <param name="Type">Always <c>message</c>.</param>
/// <param name="Role">Always <c>assistant</c>.</param>
/// <param name="Model">Registry model id.</param>
/// <param name="StopReason">Null at start.</param>
/// <param name="StopSequence">Null at start.</param>
/// <param name="Content">Empty at start; blocks arrive as separate events.</param>
/// <param name="Usage">Initial usage, carrying the input-token estimate.</param>
public sealed record MsgStartMessage(
    string Id, string Type, string Role, string Model,
    string? StopReason, string? StopSequence, List<object> Content, UsageInfo Usage);

/// <summary>The <c>message_start</c> SSE event.</summary>
/// <param name="Type">Event type discriminator.</param>
/// <param name="Message">The opening message object.</param>
public sealed record MessageStartEvent(string Type, MsgStartMessage Message);

/// <summary>A text content block.</summary>
/// <param name="Type">Always <c>text</c>.</param>
/// <param name="Text">The text; empty in a block-start event.</param>
public sealed record TextBlock(string Type, string Text);

/// <summary>A tool-use content block.</summary>
/// <param name="Type">Always <c>tool_use</c>.</param>
/// <param name="Id">Tool call id, echoed back in the matching tool result.</param>
/// <param name="Name">Tool name.</param>
/// <param name="Input">Parsed arguments; empty in a block-start event.</param>
public sealed record ToolUseBlock(string Type, string Id, string Name, object Input);

/// <summary>The <c>content_block_start</c> SSE event.</summary>
/// <param name="Type">Event type discriminator.</param>
/// <param name="Index">Block index within the message.</param>
/// <param name="ContentBlock">The opening block.</param>
public sealed record BlockStartEvent(string Type, int Index, object ContentBlock);

/// <summary>An incremental text delta.</summary>
/// <param name="Type">Always <c>text_delta</c>.</param>
/// <param name="Text">The appended fragment.</param>
public sealed record TextDelta(string Type, string Text);

/// <summary>An incremental tool-argument delta.</summary>
/// <param name="Type">Always <c>input_json_delta</c>.</param>
/// <param name="PartialJson">A fragment of the arguments JSON.</param>
public sealed record InputJsonDelta(string Type, string PartialJson);

/// <summary>The opening shape of a thinking content block.</summary>
/// <remarks>
/// Upstream reasoning arrives without an Anthropic signature — the signature
/// only makes sense to the provider that produced it, and every consumer of
/// these blocks (this gateway included) ignores it.
/// </remarks>
public sealed record ThinkingBlockStart(string Type, string Thinking);

/// <summary>An incremental thinking delta.</summary>
/// <param name="Type">Always <c>thinking_delta</c>.</param>
/// <param name="Thinking">The appended reasoning fragment.</param>
public sealed record ThinkingDelta(string Type, string Thinking);

/// <summary>The signature close-out of a thinking block.</summary>
/// <param name="Type">Always <c>signature_delta</c>.</param>
/// <param name="Signature">Placeholder — no upstream exists to verify it.</param>
public sealed record SignatureDelta(string Type, string Signature);

/// <summary>A complete thinking block in a non-streaming message.</summary>
/// <param name="Type">Always <c>thinking</c>.</param>
/// <param name="Thinking">The full reasoning text.</param>
/// <param name="Signature">Placeholder — see <see cref="ThinkingBlockStart"/>.</param>
public sealed record ThinkingBlock(string Type, string Thinking, string Signature);

/// <summary>The <c>content_block_delta</c> SSE event.</summary>
/// <param name="Type">Event type discriminator.</param>
/// <param name="Index">Block index the delta applies to.</param>
/// <param name="Delta">A <see cref="TextDelta"/> or <see cref="InputJsonDelta"/>.</param>
public sealed record DeltaEvent(string Type, int Index, object Delta);

/// <summary>The <c>content_block_stop</c> SSE event.</summary>
/// <param name="Type">Event type discriminator.</param>
/// <param name="Index">Block index being closed.</param>
public sealed record BlockStopEvent(string Type, int Index);

/// <summary>The delta payload of <c>message_delta</c>.</summary>
/// <param name="StopReason">Anthropic stop reason.</param>
/// <param name="StopSequence">Matched stop sequence, if any.</param>
public sealed record MessageDeltaPayload(string StopReason, string? StopSequence);

/// <summary>The <c>message_delta</c> SSE event: final stop reason and usage.</summary>
/// <param name="Type">Event type discriminator.</param>
/// <param name="Delta">Stop reason payload.</param>
/// <param name="Usage">Output-token usage.</param>
public sealed record MessageDeltaEvent(string Type, MessageDeltaPayload Delta, UsageOut Usage);

/// <summary>The terminating <c>message_stop</c> SSE event.</summary>
/// <param name="Type">Event type discriminator.</param>
public sealed record MessageStopEvent(string Type);

// ---- SSE writer ----

/// <summary>
/// Writes named Server-Sent Events to a response body, flushing after each so
/// the client sees tokens as they arrive.
/// </summary>
public sealed class SseWriter : IAsyncDisposable
{
    private readonly StreamWriter _w;

    /// <summary>
    /// Wraps <paramref name="s"/> in a UTF-8 writer with no BOM and LF line
    /// endings — both required by the SSE framing.
    /// </summary>
    public SseWriter(Stream s) =>
        _w = new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\n" };

    /// <summary>
    /// Writes one event (<c>event:</c> then <c>data:</c> then a blank line)
    /// and flushes.
    /// </summary>
    /// <param name="name">Event name.</param>
    /// <param name="dataJson">Serialized payload; must not contain newlines.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task EventAsync(string name, string dataJson, CancellationToken ct)
    {
        await _w.WriteAsync($"event: {name}\n");
        await _w.WriteAsync($"data: {dataJson}\n\n");
        await _w.FlushAsync(ct);
    }

    /// <summary>Flushes and releases the underlying writer.</summary>
    public async ValueTask DisposeAsync() => await _w.DisposeAsync();
}

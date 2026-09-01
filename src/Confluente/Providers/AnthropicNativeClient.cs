using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Confluente.Wire;

namespace Confluente.Providers;

// ---- DTOs for the Anthropic-native passthrough (Z.ai /api/anthropic) ----
// Only the fields we rewrite are typed; everything else round-trips via
// JsonExtensionData, so unknown upstream fields are preserved verbatim.

public sealed class NativeEnvelope
{
    public string Type { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NativeMsg? Message { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NativeDelta? Delta { get; set; }

    // message_delta carries usage at the top level (message_start nests it
    // inside message).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class NativeMsg
{
    public string Id { get; set; } = "";
    public string Model { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class NativeDelta
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StopReason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class NativeCompletion
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Role { get; set; } = "";
    public string Model { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StopReason { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

// Pure rewrite helpers (unit-testable without HTTP).
public static class NativeRelay
{
    // Rewrites the model id so the gateway stays the model authority, and
    // harvests real usage/stop_reason for the ledger. Unparseable data (ping,
    // keepalives) passes through untouched.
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

    private static int? ReadInt(JsonElement? obj, string name) =>
        obj is JsonElement e && e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : null;

    // Claude Code in gateway mode sends tool_choice as the string shorthand
    // ("auto"/"any"/"tool"/"none"); upstream Anthropic only accepts the
    // object form ("tool_choice: Input should be an object"). Rewrite to
    // {"type": "<value>"} — object values pass through untouched.
    public static void NormalizeToolChoice(AnthropicRequest req)
    {
        if (req.ToolChoice is JsonElement e && e.ValueKind == JsonValueKind.String)
            req.ToolChoice = JsonSerializer.SerializeToElement(new { type = e.GetString() }, Json.Snake);
    }

    // Assistant history from gateway-mode sessions carries client-
    // synthesized thinking blocks; their signatures are client-generated,
    // and upstream Anthropic validates signatures ("Invalid `signature` in
    // `thinking` block"). Thinking is optional in history — strip it.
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
}

// Client headers picked off the incoming request and replayed upstream. Values are raw; the client applies
// the defaults and the beta merge at construction.
public sealed record NativeRequestHeaders(string? XApp, string? Beta, string? Version);

// anthropic-beta merge: subscription tokens are rejected with 401 unless the
// header carries oauth-2025-04-20; the Claude Code compatible set also
// includes claude-code-20250219. Client values win, the two are appended
// only when missing — pure and unit-testable.
public static class BetaHeaders
{
    public const string OAuth = "oauth-2025-04-20";
    public const string ClaudeCode = "claude-code-20250219";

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

// Subscription quota observability:
// the unified-* utilization headers Anthropic sends on responses. Null when
// absent — never fail the request over unparseable headers.
public sealed record NativeQuota(string? Unified5h, string? Unified7d, string? OverageStatus);

// Anthropic-native client: the incoming request is already Anthropic
// Messages format, so this leg is a passthrough — re-serialize, POST to
// {api_base}/v1/messages, relay the upstream SSE verbatim (model id
// rewritten), harvest real usage for the ledger.
public sealed class AnthropicNativeClient
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _apiKey;
    private readonly string _xApp;
    private readonly string _beta;
    private readonly string _version;

    public AnthropicNativeClient(HttpClient http, string apiBase, string apiKey, NativeRequestHeaders? headers = null)
    {
        _http = http;
        _apiBase = apiBase;
        _apiKey = apiKey;
        _xApp = string.IsNullOrWhiteSpace(headers?.XApp) ? "cli" : headers.XApp;
        _beta = BetaHeaders.Merge(headers?.Beta);
        _version = string.IsNullOrWhiteSpace(headers?.Version) ? "" : headers.Version;
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        // x-app always goes upstream (the gateway presents as the Claude
        // Code client); beta/version only when the client sent something.
        request.Headers.TryAddWithoutValidation("x-app", _xApp);
        if (_beta.Length > 0) request.Headers.TryAddWithoutValidation("anthropic-beta", _beta);
        if (_version.Length > 0) request.Headers.TryAddWithoutValidation("anthropic-version", _version);
    }

    public async Task<(int? Input, int? Output, string? StopReason, NativeQuota Quota)> StreamAsync(
        AnthropicRequest req, string modelId, Func<string, string, Task> onEvent, CancellationToken ct)
    {
        // the gateway routes under 'auto'/pins — the upstream must see the
        // concrete registry id, not the virtual name. Work on a clone: the
        // caller's request object survives untouched for a 429 failover
        // re-route.
        req = JsonSerializer.Deserialize<AnthropicRequest>(JsonSerializer.Serialize(req, Json.Snake), Json.Snake)!;
        NativeRelay.NormalizeToolChoice(req);
        NativeRelay.StripThinkingBlocks(req);
        req.Model = modelId;
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase.TrimEnd('/') + "/v1/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        ApplyHeaders(request);
        request.Content = new StringContent(JsonSerializer.Serialize(req, Json.Snake), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new UpstreamException(response.StatusCode, err, RetryAfter(response));
        }
        var quota = HarvestQuota(response);

        int? input = null, output = null;
        string? stop = null;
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
                    var r = NativeRelay.RewriteEvent(evt, data, modelId);
                    // Z.ai reports 0 in message_start and the real counts in
                    // message_delta — treat 0 as "not yet known".
                    if (r.Input is int i && i > 0) input = i;
                    if (r.Output is int o && o > 0) output = o;
                    stop ??= r.StopReason;
                    await onEvent(evt, r.Data);
                }
                evt = null;
                data = null;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal)) evt = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
        }
        if (evt != null && data != null) // no trailing blank line
        {
            var r = NativeRelay.RewriteEvent(evt, data, modelId);
            if (r.Input is int i && i > 0) input = i;
            if (r.Output is int o && o > 0) output = o;
            stop ??= r.StopReason;
            await onEvent(evt, r.Data);
        }
        return (input, output, stop, quota);
    }

    public async Task<(string Json, string? StopReason, int? Input, int? Output, NativeQuota Quota)> CompleteAsync(
        AnthropicRequest req, string modelId, CancellationToken ct)
    {
        // clone: the caller's request keeps its stream flag for a failover
        // re-route (see StreamAsync)
        req = JsonSerializer.Deserialize<AnthropicRequest>(JsonSerializer.Serialize(req, Json.Snake), Json.Snake)!;
        NativeRelay.NormalizeToolChoice(req);
        NativeRelay.StripThinkingBlocks(req);
        req.Model = modelId;
        req.Stream = false;
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase.TrimEnd('/') + "/v1/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        ApplyHeaders(request);
        request.Content = new StringContent(JsonSerializer.Serialize(req, Json.Snake), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new UpstreamException(response.StatusCode, err, RetryAfter(response));
        }
        var quota = HarvestQuota(response);
        var body = await response.Content.ReadAsStringAsync(ct);
        var r = NativeRelay.RewriteCompletion(body, modelId);
        return (r.Json, r.StopReason, r.Input, r.Output, quota);
    }

    private static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } d ? (int)Math.Ceiling(d.TotalSeconds) : null;

    private static NativeQuota HarvestQuota(HttpResponseMessage response)
    {
        string? Get(string name) =>
            response.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;
        return new NativeQuota(
            Get("unified-5h-utilization"),
            Get("unified-7d-utilization"),
            Get("unified-overage-status"));
    }
}

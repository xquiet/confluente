using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Confluente.Wire;

namespace Confluente.Providers;

public sealed class UpstreamException : Exception
{
    public HttpStatusCode Status { get; }
    public string Body { get; }
    // Retry-After in seconds when the upstream sent it (429 quarantine).
    public int? RetryAfterSeconds { get; }

    public UpstreamException(HttpStatusCode status, string body, int? retryAfterSeconds = null)
        : base($"upstream {(int)status}")
    {
        Status = status;
        Body = body;
        RetryAfterSeconds = retryAfterSeconds;
    }
}

// Generic OpenAI-compatible chat completions client (DeepSeek, Kimi; phase-1 shape).
public sealed class OpenAiCompatClient
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _apiKey;

    public OpenAiCompatClient(HttpClient http, string apiBase, string apiKey)
    {
        _http = http;
        _apiBase = apiBase;
        _apiKey = apiKey;
    }

    public async Task StreamChatAsync(ChatRequest req, Func<StreamChunk, Task> onChunk, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase.TrimEnd('/') + "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(req, Json.OpenAi), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new UpstreamException(response.StatusCode, err);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") break;
            await onChunk(OpenAiWire.ParseChunk(payload));
        }
    }

    public async Task<ChatMessageOut> CompleteAsync(ChatRequest req, CancellationToken ct)
    {
        req.Stream = false;
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiBase.TrimEnd('/') + "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(req, Json.OpenAi), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new UpstreamException(response.StatusCode, err);
        }
        var body = await response.Content.ReadAsStringAsync(ct);
        return OpenAiWire.ParseCompletion(body);
    }
}

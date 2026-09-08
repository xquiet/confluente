// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Confluente.Wire;

namespace Confluente.Providers;

/// <summary>
/// A non-success response from an upstream provider.
/// </summary>
/// <remarks>
/// The request handler catches this: a 429 from the anthropic leg quarantines
/// the model and re-routes once; anything else maps to a client error.
/// </remarks>
public sealed class UpstreamException : Exception
{
    /// <summary>The upstream HTTP status.</summary>
    public HttpStatusCode Status { get; }

    /// <summary>The raw response body, truncated before it reaches the client.</summary>
    public string Body { get; }

    /// <summary>
    /// <c>Retry-After</c> in seconds when the upstream sent it; drives the 429
    /// quarantine duration.
    /// </summary>
    public int? RetryAfterSeconds { get; }

    /// <summary>Creates the exception from an upstream response.</summary>
    /// <param name="status">The upstream HTTP status.</param>
    /// <param name="body">The response body.</param>
    /// <param name="retryAfterSeconds">Parsed <c>Retry-After</c>, if present.</param>
    public UpstreamException(HttpStatusCode status, string body, int? retryAfterSeconds = null)
        : base($"upstream {(int)status}")
    {
        Status = status;
        Body = body;
        RetryAfterSeconds = retryAfterSeconds;
    }
}

/// <summary>
/// Generic OpenAI-compatible Chat Completions client (DeepSeek, Kimi; the
/// phase-1 shape). Posts to <c>{api_base}/v1/chat/completions</c>.
/// </summary>
public sealed class OpenAiCompatClient
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _apiKey;

    /// <summary>Creates a client for one provider.</summary>
    /// <param name="http">Shared HTTP client; its timeout should be infinite for streaming.</param>
    /// <param name="apiBase">Provider base URL.</param>
    /// <param name="apiKey">Bearer credential. Never logged.</param>
    public OpenAiCompatClient(HttpClient http, string apiBase, string apiKey)
    {
        _http = http;
        _apiBase = apiBase;
        _apiKey = apiKey;
    }

    /// <summary>
    /// Streams a completion, invoking <paramref name="onChunk"/> for each
    /// parsed SSE payload until the terminating <c>[DONE]</c> sentinel.
    /// </summary>
    /// <exception cref="UpstreamException">The provider returned a non-success status.</exception>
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

    /// <summary>
    /// Requests a non-streaming completion. Forces <c>stream: false</c> on
    /// <paramref name="req"/> regardless of how it was built.
    /// </summary>
    /// <exception cref="UpstreamException">The provider returned a non-success status.</exception>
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

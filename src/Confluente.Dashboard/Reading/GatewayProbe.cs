// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net.Http.Headers;
using System.Text.Json;

namespace Confluente.Dashboard.Reading;

/// <summary>
/// The dashboard's view of the gateway right now: reachable or not, and the
/// live state only the running process knows — which providers and models are
/// benched, how much subscription quota is left, what the registry holds.
/// </summary>
/// <remarks>
/// Polled on a timer rather than per browser request, so the gateway sees one
/// caller at a fixed rate no matter how many tabs are open. The last good
/// snapshot is kept and served while a poll is failing, with
/// <see cref="Reachable"/> false and <see cref="Error"/> set, so a restarting
/// gateway dims the live panel instead of blanking the whole page.
/// </remarks>
public sealed class GatewayProbe
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _token;
    private readonly object _lock = new();
    private JsonElement? _last;
    private DateTime _lastOk;

    /// <summary>
    /// Creates the probe.
    /// </summary>
    /// <param name="http">Shared client; a short timeout is set on each call.</param>
    /// <param name="baseUrl">Gateway base URL, e.g. <c>http://127.0.0.1:8787</c>. Empty disables probing.</param>
    /// <param name="token">
    /// Gateway token, sent as the bearer. <c>/stats</c> is authenticated like
    /// <c>/v1/messages</c>, so without it the probe can only reach
    /// <c>/healthz</c>.
    /// </param>
    public GatewayProbe(HttpClient http, string baseUrl, string token)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
        _token = token;
    }

    /// <summary>True when the gateway answered the most recent poll.</summary>
    public bool Reachable { get; private set; }

    /// <summary>Why the last poll failed, or null. Never carries the token.</summary>
    public string? Error { get; private set; }

    /// <summary>Whether a gateway URL is configured at all.</summary>
    public bool Configured => _baseUrl.Length > 0;

    /// <summary>UTC time of the last successful poll, or null if never.</summary>
    public DateTime? LastSeen => _lastOk == default ? null : _lastOk;

    /// <summary>
    /// The last good <c>/stats</c> payload, or null. A detached
    /// <see cref="JsonElement"/>, valid forever however many polls have
    /// replaced it since.
    /// </summary>
    public JsonElement? Snapshot
    {
        get { lock (_lock) return _last; }
    }

    /// <summary>
    /// Polls <c>/stats</c> once, updating <see cref="Reachable"/>,
    /// <see cref="Error"/> and the cached snapshot. Never throws: a dashboard
    /// that crashed because the thing it monitors went down would be useless
    /// exactly when it is needed.
    /// </summary>
    /// <param name="days">Replay window to request from the gateway.</param>
    /// <param name="ct">Cancellation for shutdown.</param>
    public async Task PollAsync(int days, CancellationToken ct)
    {
        if (!Configured)
        {
            Reachable = false;
            Error = "no gateway_url configured";
            return;
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/stats?days={days}");
            if (_token.Length > 0)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode)
            {
                Reachable = false;
                // The status alone: an error body from an authenticated
                // endpoint is not worth relaying into a browser, and 401 is
                // the one case worth naming precisely.
                Error = res.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    ? "gateway rejected the dashboard's token (check gateway_token_file)"
                    : $"gateway answered {(int)res.StatusCode}";
                return;
            }
            var body = await res.Content.ReadAsStringAsync(cts.Token);
            // Cloned to a detached element and the document disposed here,
            // before any reader can see it. Handing out the JsonDocument and
            // disposing it on the next good poll raced requests still
            // serializing the old snapshot: element reads over the disposed
            // document's pooled buffer throw ArgumentOutOfRangeException,
            // seen live after ~3h of SSE traffic.
            JsonElement parsed;
            using (var doc = JsonDocument.Parse(body))
                parsed = doc.RootElement.Clone();
            lock (_lock) _last = parsed;
            _lastOk = DateTime.UtcNow;
            Reachable = true;
            Error = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Reachable = false;
            // Exception type, not message: an HttpRequestException's message
            // can carry the full request URI, and that URI holds no secret
            // today but is not a thing to relay by reflex.
            Error = ex switch
            {
                HttpRequestException => "gateway not answering",
                OperationCanceledException or TimeoutException => "gateway timed out",
                JsonException => "gateway sent a response the dashboard could not parse",
                _ => "gateway unreachable"
            };
        }
    }

    /// <summary>
    /// Liveness only, for the case where no gateway token is configured:
    /// <c>/healthz</c> is open, so "is it up" is answerable without one.
    /// </summary>
    /// <param name="ct">Cancellation for shutdown.</param>
    public async Task<bool> HealthzAsync(CancellationToken ct)
    {
        if (!Configured) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var res = await _http.GetAsync($"{_baseUrl}/healthz", cts.Token);
            return res.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }
}

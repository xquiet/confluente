// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Confluente;

/// <summary>
/// Probes local model servers (providers configured with auth "none", such as Colibri or Ollama) so /stats can report whether each is reachable.
/// </summary>
public sealed class LocalUpstreamProbe
{
    /// <summary>
    /// Gets or sets the lock object for thread safety.
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Gets or sets the last probe results.
    /// </summary>
    private List<Dictionary<string, object?>>? _last;

    /// <summary>
    /// Gets or sets the timestamp of the last probe.
    /// </summary>
    private DateTime _at;

    /// <summary>
    /// Returns, ordered by provider name, one tuple per provider in cfg.Providers whose Auth == "none" and whose ApiBase is not empty and which has at least one model in cfg.Models with Provider equal to that provider name and Disabled == false. ApiBase in the tuple has trailing '/' trimmed.
    /// </summary>
    /// <param name="cfg">The application configuration.</param>
    /// <returns>A list of tuples containing provider name and API base.</returns>
    public static List<(string Provider, string ApiBase)> Select(AppConfig cfg)
    {
        var result = new List<(string Provider, string ApiBase)>();

        foreach (var kvp in cfg.Providers)
        {
            var providerName = kvp.Key;
            var provider = kvp.Value;

            if (provider.Auth == "none" && !string.IsNullOrEmpty(provider.ApiBase))
            {
                var trimmedApiBase = provider.ApiBase.TrimEnd('/');
                var hasModels = cfg.Models.Any(m => m.Provider == providerName && !m.Disabled);

                if (hasModels)
                {
                    result.Add((providerName, trimmedApiBase));
                }
            }
        }

        return result.OrderBy(r => r.Provider).ToList();
    }

    /// <summary>
    /// Probes local upstream providers for reachability.
    /// </summary>
    /// <param name="cfg">The application configuration.</param>
    /// <param name="http">The HTTP client to use for probing.</param>
    /// <param name="now">The current date and time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A list of dictionaries containing probe results.</returns>
    public async Task<List<Dictionary<string, object?>>> SnapshotAsync(AppConfig cfg, HttpClient http, DateTime now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_last != null && now - _at < TimeSpan.FromSeconds(30))
            {
                return _last;
            }
        }

        var selected = Select(cfg);
        var tasks = new List<Task<Dictionary<string, object?>>>();

        foreach (var item in selected)
        {
            var apiBase = item.ApiBase;
            var provider = item.Provider;

            var task = Task.Run(async () =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));

                try
                {
                    // Connection: close — a kept-alive socket left idle makes
                    // Colibri's Python server log a TimeoutError a few seconds
                    // after every probe, one spurious line per cycle.
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/v1/models");
                    req.Headers.ConnectionClose = true;
                    using var response = await http.SendAsync(req, cts.Token);
                    return new Dictionary<string, object?>
                    {
                        ["provider"] = provider,
                        ["api_base"] = apiBase,
                        ["reachable"] = true
                    };
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return new Dictionary<string, object?>
                    {
                        ["provider"] = provider,
                        ["api_base"] = apiBase,
                        ["reachable"] = false
                    };
                }
            }, ct);

            tasks.Add(task);
        }

        var results = await Task.WhenAll(tasks);
        var resultList = results.ToList();

        lock (_lock)
        {
            _last = resultList;
            _at = now;
        }

        return resultList;
    }
}
// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Confluente;

/// <summary>
/// <c>Host</c>-header allow-list, the gateway's DNS-rebinding defense.
/// </summary>
/// <remarks>
/// Binding to 127.0.0.1 keeps remote machines out but is not an origin
/// boundary for a browser. A page on <c>evil.example</c> whose DNS re-resolves
/// to 127.0.0.1 after load is same-origin with the gateway as far as the
/// browser is concerned, and its requests carry whatever credentials the page
/// supplies — CORS never applies. What distinguishes that request from a
/// legitimate one is the <c>Host</c> header: the rebound page still sends
/// <c>evil.example</c>. Allowing only the names that genuinely address this
/// machine closes it.
/// </remarks>
public static class HostGuard
{
    /// <summary>
    /// Host names that always address the local machine, allowed whatever the
    /// bind says.
    /// </summary>
    private static readonly string[] Loopback = ["127.0.0.1", "localhost", "::1", "[::1]"];

    /// <summary>
    /// Builds the allowed-host set for a bind URL: the loopback names, plus
    /// the bind's own host when it names something else (a LAN address, or a
    /// hostname the operator chose).
    /// </summary>
    /// <remarks>
    /// A wildcard bind (<c>+</c>, <c>*</c>, <c>0.0.0.0</c>, <c>[::]</c>) names
    /// no specific host, so it contributes nothing and only loopback survives.
    /// An operator who binds a wildcard and reaches the gateway by some other
    /// name must add it explicitly rather than have the guard infer it.
    /// </remarks>
    /// <param name="bind">The configured bind URL (<see cref="GatewaySettings.Bind"/>).</param>
    public static HashSet<string> AllowedHosts(string bind)
    {
        var allowed = new HashSet<string>(Loopback, StringComparer.OrdinalIgnoreCase);
        if (Uri.TryCreate(bind, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (host.Length > 0 && host is not ("+" or "*" or "0.0.0.0" or "[::]" or "::"))
                allowed.Add(host);
        }
        return allowed;
    }

    /// <summary>
    /// True when <paramref name="host"/> is in <paramref name="allowed"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="host"/> is <c>HttpRequest.Host.Host</c> — the port is
    /// already split off, and an IPv6 literal arrives without its brackets.
    /// An absent <c>Host</c> header (HTTP/1.0, or HTTP/2 with no
    /// <c>:authority</c>) yields an empty string and is refused: a request
    /// that names no host cannot be shown to name this one.
    /// </remarks>
    public static bool IsAllowed(string? host, HashSet<string> allowed) =>
        !string.IsNullOrEmpty(host) && allowed.Contains(host);
}

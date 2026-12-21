// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Confluente.Dashboard;

/// <summary>
/// Auth for the dashboard's own surface. A browser is the client here, which
/// is a different problem from the gateway's: a page cannot set an
/// <c>Authorization</c> header on its first navigation, so the token arrives
/// once and is then held in a cookie.
/// </summary>
/// <remarks>
/// The whole boundary, the same way the gateway's token is: loopback keeps
/// other machines out, but every local process can reach the port, and this
/// surface serves the instance's entire spend history.
/// <para>
/// What the cookie is hardened with, and why each one:
/// <list type="bullet">
/// <item><description><c>HttpOnly</c> — script cannot read it, so an injected
/// script cannot exfiltrate the token even though the page holds
/// it.</description></item>
/// <item><description><c>SameSite=Strict</c> — the browser never attaches it
/// to a request another site caused. With no mutating endpoint this is
/// defence in depth today, and the thing that keeps a future control surface
/// from being CSRF-able by default.</description></item>
/// <item><description>Not <c>Secure</c> — the bind is plain HTTP on loopback,
/// and a <c>Secure</c> cookie would simply never be stored. A non-loopback
/// bind needs TLS in front, which the docs say.</description></item>
/// </list>
/// </para>
/// </remarks>
public static class DashboardAuth
{
    /// <summary>Name of the cookie holding the dashboard token.</summary>
    public const string CookieName = "confluente_dashboard";

    /// <summary>
    /// Header a non-browser client (curl, a script) may send instead of the
    /// cookie, matching the gateway's own header convention.
    /// </summary>
    public const string TokenHeader = "X-Confluente-Dashboard-Token";

    /// <summary>
    /// True when the request carries the configured token, in the cookie, the
    /// header, or an <c>Authorization: Bearer</c>.
    /// </summary>
    /// <remarks>
    /// Comparison is constant-time (<see cref="Auth.FixedTimeEquals"/>), so a
    /// wrong token cannot be recovered a byte at a time from response timing.
    /// An empty configured token authenticates nobody — a dashboard with no
    /// token refuses rather than serving the ledger to any local process.
    /// </remarks>
    /// <param name="ctx">The incoming request.</param>
    /// <param name="token">The configured dashboard token.</param>
    public static bool IsAuthenticated(HttpContext ctx, string token)
    {
        if (token.Length == 0) return false;
        if (ctx.Request.Cookies.TryGetValue(CookieName, out var cookie)
            && cookie is not null && Auth.FixedTimeEquals(cookie, token))
            return true;
        if (ctx.Request.Headers.TryGetValue(TokenHeader, out var header)
            && header.Count > 0 && header[0] is string h && Auth.FixedTimeEquals(h, token))
            return true;
        var auth = ctx.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.Ordinal)
            && Auth.FixedTimeEquals(auth["Bearer ".Length..].Trim(), token);
    }

    /// <summary>
    /// Stores the token in the response cookie after a successful sign-in.
    /// </summary>
    /// <param name="ctx">The request being answered.</param>
    /// <param name="token">The verified token.</param>
    public static void IssueCookie(HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            // Session cookie: closing the browser drops it. The token lives in
            // a file the user can re-read; there is no reason to persist a
            // copy in the browser profile for longer than the session.
            IsEssential = true,
            Path = "/"
        });

    /// <summary>Clears the cookie on sign-out.</summary>
    /// <param name="ctx">The request being answered.</param>
    public static void ClearCookie(HttpContext ctx) =>
        ctx.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/"
        });
}

// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Confluente;

/// <summary>
/// Gateway-side auth decision for incoming client requests.
/// </summary>
/// <remarks>
/// The gateway verifies nothing against Anthropic — an OAuth bearer is
/// recognized purely by its <c>sk-ant-oat01-</c> shape. That shape is public,
/// so it is a <em>routing</em> signal (send this upstream to the passthrough
/// provider), never an authentication decision: every mode requires the
/// gateway token, which a subscription client presents in
/// <see cref="TokenHeader"/> because its <c>Authorization</c> header is
/// already carrying the OAuth bearer meant for upstream.
/// </remarks>
public static class Auth
{
    /// <summary>
    /// Prefix of an access token minted by <c>claude setup-token</c> (OAuth).
    /// API keys (<c>sk-ant-api01-…</c>) and refresh tokens
    /// (<c>sk-ant-ort01-…</c>) do NOT match.
    /// </summary>
    public const string OAuthPrefix = "sk-ant-oat01-";

    /// <summary>
    /// Header carrying the gateway token when <c>Authorization</c> is occupied
    /// by a passthrough OAuth bearer. Claude Code sends it via
    /// <c>ANTHROPIC_CUSTOM_HEADERS</c>.
    /// </summary>
    public const string TokenHeader = "X-Confluente-Token";

    /// <summary>
    /// True when <paramref name="sent"/> has the shape of a Claude
    /// subscription OAuth access token.
    /// </summary>
    /// <remarks>
    /// A shape test only. The prefix is public and proves nothing about the
    /// caller — never use this as an authentication decision.
    /// </remarks>
    /// <param name="sent">The bearer value the client presented.</param>
    public static bool IsOAuthBearer(string sent) =>
        sent.StartsWith(OAuthPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Error text for a subscription bearer that arrived from another machine
    /// (see <see cref="IsLocalPeer"/>).
    /// </summary>
    public const string RemoteSubscriptionReason =
        "subscription passthrough is single-user: an OAuth bearer is forwarded only for a client on this machine " +
        "(use an SSH tunnel to reach the gateway remotely, or an API key for shared use)";

    /// <summary>
    /// True when the TCP peer is this machine — the only place a subscription
    /// OAuth bearer may come from.
    /// </summary>
    /// <remarks>
    /// The single-user rule, enforced rather than documented. A Claude
    /// subscription covers the person who bought it: Anthropic's usage policy
    /// forbids providing access to Claude through "services that route
    /// requests through consumer subscriptions", and its Claude Code legal
    /// page forbids intermediating Claude.ai credentials for other users. A
    /// gateway on a non-loopback bind that forwarded whatever OAuth bearer a
    /// remote client presented would be exactly that service. Refusing the
    /// bearer unless the connection comes from loopback keeps passthrough to
    /// the user sitting at this machine — or tunnelled into it over SSH,
    /// which also arrives on loopback. Static-token clients are unaffected:
    /// they bill a provider API key, which the commercial terms cover.
    /// <para>
    /// A null address means the transport has no IP peer (a Unix socket, the
    /// in-memory test server). Neither is reachable from another machine.
    /// </para>
    /// </remarks>
    /// <param name="remote"><c>HttpContext.Connection.RemoteIpAddress</c>.</param>
    public static bool IsLocalPeer(IPAddress? remote)
    {
        if (remote == null) return true;
        // ::ffff:127.0.0.1 on a dual-stack listener is still loopback.
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return IPAddress.IsLoopback(remote);
    }

    /// <summary>
    /// Constant-time string equality, so a wrong token cannot be recovered one
    /// byte at a time from response timing. Lengths are compared first, which
    /// leaks only the length.
    /// </summary>
    public static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    /// <summary>
    /// Decides whether a client credential is acceptable under the configured
    /// auth mode. Unknown modes fall back to <c>both</c>, matching the
    /// <see cref="GatewaySettings.AuthMode"/> default.
    /// </summary>
    /// <remarks>
    /// Every mode requires the gateway token. The two modes differ only in
    /// where it arrives: <c>static</c> reads the <c>Authorization</c> bearer,
    /// <c>subscription</c> reads <see cref="TokenHeader"/> and additionally
    /// requires the bearer to be an OAuth token (there is nothing to pass
    /// through otherwise). <c>both</c> accepts either arrangement.
    /// </remarks>
    /// <param name="mode">
    /// <c>static</c> (gateway token in the bearer), <c>subscription</c>
    /// (gateway token in <see cref="TokenHeader"/>, OAuth bearer in
    /// <c>Authorization</c>), or <c>both</c>.
    /// </param>
    /// <param name="gatewayToken">The token from <c>gateway.yaml</c>.</param>
    /// <param name="sent">The bearer value the client presented.</param>
    /// <param name="headerToken">
    /// The <see cref="TokenHeader"/> value, or empty when the client sent none.
    /// </param>
    public static bool Check(string mode, string gatewayToken, string sent, string headerToken = "")
    {
        // An empty configured token would otherwise authenticate a client that
        // sends nothing at all.
        if (gatewayToken.Length == 0) return false;
        var staticOk = FixedTimeEquals(sent, gatewayToken);
        var subscriptionOk = FixedTimeEquals(headerToken, gatewayToken) && IsOAuthBearer(sent);
        return mode switch
        {
            "static" => staticOk,
            "subscription" => subscriptionOk,
            _ => staticOk || subscriptionOk,
        };
    }
}

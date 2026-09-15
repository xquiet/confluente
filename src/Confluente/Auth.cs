// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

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

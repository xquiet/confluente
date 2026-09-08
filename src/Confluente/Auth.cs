// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Confluente;

/// <summary>
/// Gateway-side auth decision for incoming client requests.
/// </summary>
/// <remarks>
/// The gateway verifies nothing against Anthropic — on the 127.0.0.1 bind the
/// trust model is identical to the static token today. An OAuth bearer is
/// recognized purely by its <c>sk-ant-oat01-</c> shape and forwarded to
/// passthrough providers; an upstream 401 maps back to the client.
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
    /// True when <paramref name="sent"/> has the shape of a Claude
    /// subscription OAuth access token.
    /// </summary>
    /// <param name="sent">The bearer value the client presented.</param>
    public static bool IsOAuthBearer(string sent) =>
        sent.StartsWith(OAuthPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Decides whether a client credential is acceptable under the configured
    /// auth mode. Unknown modes fall back to <c>both</c>, matching the
    /// <see cref="GatewaySettings.AuthMode"/> default.
    /// </summary>
    /// <param name="mode">
    /// <c>static</c> (bearer must equal the gateway token), <c>subscription</c>
    /// (any OAuth bearer), or <c>both</c>.
    /// </param>
    /// <param name="gatewayToken">The token from <c>gateway.yaml</c>.</param>
    /// <param name="sent">The bearer value the client presented.</param>
    public static bool Check(string mode, string gatewayToken, string sent) => mode switch
    {
        "static" => sent == gatewayToken,
        "subscription" => IsOAuthBearer(sent),
        _ => sent == gatewayToken || IsOAuthBearer(sent),
    };
}

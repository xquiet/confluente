namespace Confluente;

// Gateway-side auth decision. The
// gateway verifies nothing against Anthropic — on the 127.0.0.1 bind the
// trust model is identical to the static token today. An OAuth bearer is
// recognized purely by its `sk-ant-oat01-` shape and forwarded to
// passthrough providers; an upstream 401 maps to the client.
public static class Auth
{
    // Access tokens minted by `claude setup-token` (OAuth). API keys
    // (sk-ant-api01-…) and refresh tokens (sk-ant-ort01-…) do NOT match.
    public const string OAuthPrefix = "sk-ant-oat01-";

    public static bool IsOAuthBearer(string sent) =>
        sent.StartsWith(OAuthPrefix, StringComparison.Ordinal);

    // Unknown modes fall back to both, matching the GatewaySettings default.
    public static bool Check(string mode, string gatewayToken, string sent) => mode switch
    {
        "static" => sent == gatewayToken,
        "subscription" => IsOAuthBearer(sent),
        _ => sent == gatewayToken || IsOAuthBearer(sent),
    };
}

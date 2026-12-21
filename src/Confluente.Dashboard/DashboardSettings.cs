// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Confluente.Dashboard;

/// <summary>
/// Dashboard configuration, read from <c>dashboard.yaml</c> in the same config
/// directory the gateway uses.
/// </summary>
/// <remarks>
/// A separate file rather than a block in <c>gateway.yaml</c>: the gateway is
/// packaged without the dashboard, and a key it does not understand in its own
/// config is a key it cannot validate. The two files sit side by side and the
/// dashboard reads both — the gateway never reads this one.
/// </remarks>
public sealed class DashboardSettings
{
    /// <summary>
    /// Bind address. Loopback by default, for the same reason the gateway's
    /// is: the token is the whole auth boundary, and this surface serves the
    /// instance's entire spend history to whoever can reach it.
    /// </summary>
    public string Bind { get; set; } = "http://127.0.0.1:8788";

    /// <summary>
    /// Shared secret a browser must present to reach the dashboard's own API,
    /// distinct from the gateway token. Prefer <see cref="TokenFile"/>.
    /// </summary>
    /// <remarks>
    /// Separate from the gateway token on purpose. The browser holds this one
    /// in a cookie, which is a weaker place than a shell environment variable:
    /// a cookie leak must not hand out the credential that spends money.
    /// </remarks>
    public string Token { get; set; } = "";

    /// <summary>
    /// File holding the bare dashboard token; wins over <see cref="Token"/>.
    /// </summary>
    public string TokenFile { get; set; } = "";

    /// <summary>
    /// Base URL of the gateway to poll for live state. Empty disables the
    /// live half, leaving the file replay — a dashboard pointed at an archived
    /// ledger directory is a legitimate use.
    /// </summary>
    public string GatewayUrl { get; set; } = "";

    /// <summary>
    /// File holding the gateway token, so the dashboard can call the
    /// gateway's authenticated <c>/stats</c>. Defaults to the gateway's own
    /// <c>token_file</c> when left empty.
    /// </summary>
    public string GatewayTokenFile { get; set; } = "";

    /// <summary>
    /// Seconds between gateway polls on the server side. The browser's SSE
    /// stream is fed from this, so it bounds the gateway's load regardless of
    /// how many browser tabs are open.
    /// </summary>
    public int PollSeconds { get; set; } = 5;

    /// <summary>Default replay window in days for the report endpoints.</summary>
    public int WindowDays { get; set; } = 7;

    /// <summary>
    /// Read-only mode. Reserved: the dashboard currently exposes no mutating
    /// endpoint at all, and this flag is the explicit statement of that — a
    /// future control surface (pinning a model, clearing a quarantine) must
    /// check it rather than being added silently.
    /// </summary>
    public bool ReadOnly { get; set; } = true;

    /// <summary>
    /// Loads <c>dashboard.yaml</c> from <paramref name="dir"/>, resolving
    /// <see cref="TokenFile"/>. A missing file yields the defaults, so the
    /// dashboard runs against a bare gateway config directory.
    /// </summary>
    /// <param name="dir">Config directory (absolute).</param>
    /// <exception cref="InvalidDataException">The named token file is empty.</exception>
    public static DashboardSettings Load(string dir)
    {
        var path = Path.Combine(dir, "dashboard.yaml");
        var s = new DashboardSettings();
        if (File.Exists(path))
        {
            var d = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();
            s = d.Deserialize<DashboardSettings>(File.ReadAllText(path)) ?? new DashboardSettings();
        }
        if (!string.IsNullOrEmpty(s.TokenFile))
        {
            var tokenPath = Keys.ResolvePath(s.TokenFile, dir);
            string content;
            try { content = File.ReadAllText(tokenPath).Trim(); }
            catch (Exception) { throw new FileNotFoundException($"token_file not readable: {tokenPath}"); }
            if (content.Length == 0) throw new InvalidDataException($"token_file is empty: {tokenPath}");
            s.Token = content;
        }
        return s;
    }

    /// <summary>
    /// The gateway token to present to <c>/stats</c>: this file when set,
    /// otherwise the gateway's own <c>token_file</c>. Returns empty when
    /// neither resolves, which leaves the live half off rather than sending a
    /// wrong credential.
    /// </summary>
    /// <param name="dir">Config directory, for relative path resolution.</param>
    /// <param name="gatewayToken">Token the gateway config resolved, if any.</param>
    public string ResolveGatewayToken(string dir, string gatewayToken)
    {
        if (string.IsNullOrEmpty(GatewayTokenFile)) return gatewayToken;
        try { return File.ReadAllText(Keys.ResolvePath(GatewayTokenFile, dir)).Trim(); }
        catch (Exception) { return gatewayToken; }
    }
}

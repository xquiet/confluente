// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Confluente.Logging;

/// <summary>Delivers encoded log frames to one destination.</summary>
public interface ILogTransport : IDisposable
{
    /// <summary>Sends one frame; throws when it could not be delivered.</summary>
    Task SendAsync(byte[] frame, CancellationToken ct);
}

/// <summary>
/// One datagram per frame: a unix datagram socket (journald, <c>/dev/log</c>)
/// or UDP. Datagrams need no connection, so a restarted log daemon is picked
/// up on the next send with no reconnect logic.
/// </summary>
public sealed class DatagramTransport : ILogTransport
{
    private readonly string? _unixPath;
    private readonly string? _host;
    private readonly int _port;
    private Socket? _socket;
    private EndPoint? _endpoint;

    private DatagramTransport(string? unixPath, string? host, int port)
    {
        _unixPath = unixPath;
        _host = host;
        _port = port;
    }

    /// <summary>A unix datagram socket at <paramref name="path"/>.</summary>
    public static DatagramTransport Unix(string path) => new(path, null, 0);

    /// <summary>UDP to <paramref name="host"/>:<paramref name="port"/>.</summary>
    public static DatagramTransport Udp(string host, int port) => new(null, host, port);

    /// <inheritdoc/>
    public async Task SendAsync(byte[] frame, CancellationToken ct)
    {
        try
        {
            if (_socket is null)
            {
                if (_unixPath is not null)
                {
                    _endpoint = new UnixDomainSocketEndPoint(_unixPath);
                    _socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
                }
                else
                {
                    // Resolved on first use and again after any failure, so a
                    // log host whose address changes is followed without a restart.
                    var addr = (await Dns.GetHostAddressesAsync(_host!, ct)).First();
                    _endpoint = new IPEndPoint(addr, _port);
                    _socket = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                }
            }
            await _socket.SendToAsync(frame, SocketFlags.None, _endpoint!, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Reset();
            throw;
        }
    }

    private void Reset()
    {
        _socket?.Dispose();
        _socket = null;
    }

    /// <inheritdoc/>
    public void Dispose() => Reset();
}

/// <summary>
/// A TCP connection, optionally wrapped in TLS, carrying octet-counted frames
/// (RFC 6587 §3.4.1, the framing RFC 5425 mandates for TLS). Connects lazily,
/// reconnects after a failure with an exponential backoff (1 s doubling to
/// 60 s); frames raised while backing off fail immediately rather than queue
/// behind a dead server.
/// </summary>
public sealed class StreamTransport : ILogTransport
{
    private readonly string _host;
    private readonly int _port;
    private readonly SslClientAuthenticationOptions? _tls;
    private TcpClient? _client;
    private Stream? _stream;
    private DateTime _retryAt = DateTime.MinValue;
    private TimeSpan _backoff = TimeSpan.Zero;

    /// <summary>Creates the transport; nothing connects until the first send.</summary>
    /// <param name="host">Server host name or address.</param>
    /// <param name="port">Server port.</param>
    /// <param name="tls">TLS options, or null for plain TCP.</param>
    public StreamTransport(string host, int port, SslClientAuthenticationOptions? tls)
    {
        _host = host;
        _port = port;
        _tls = tls;
    }

    /// <summary>Connection attempts that failed (TCP connect or TLS handshake).</summary>
    public long ConnectFailures { get; private set; }

    /// <inheritdoc/>
    public async Task SendAsync(byte[] frame, CancellationToken ct)
    {
        if (_stream is null)
        {
            if (DateTime.UtcNow < _retryAt) throw new IOException("log server unreachable; backing off");
            try { await ConnectAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                ConnectFailures++;
                _backoff = _backoff == TimeSpan.Zero ? TimeSpan.FromSeconds(1)
                    : TimeSpan.FromSeconds(Math.Min(60, _backoff.TotalSeconds * 2));
                _retryAt = DateTime.UtcNow + _backoff;
                Reset();
                throw;
            }
            _backoff = TimeSpan.Zero;
        }
        try
        {
            await _stream!.WriteAsync(frame, ct);
            await _stream.FlushAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Reset();
            throw;
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        _client = new TcpClient();
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await _client.ConnectAsync(_host, _port, timeout.Token);
        }
        Stream stream = _client.GetStream();
        if (_tls is not null)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await ssl.AuthenticateAsClientAsync(_tls, timeout.Token);
            stream = ssl;
        }
        _stream = stream;
    }

    private void Reset()
    {
        _stream?.Dispose();
        _client?.Dispose();
        _stream = null;
        _client = null;
    }

    /// <inheritdoc/>
    public void Dispose() => Reset();

    /// <summary>
    /// TLS client options for a syslog server.
    /// </summary>
    /// <param name="serverName">Name the server certificate must carry (SNI and validation).</param>
    /// <param name="caFile">
    /// PEM bundle of trusted CAs. When set, the server chain must end at one of
    /// these — the system store is not consulted — which is how a private
    /// rsyslog CA is trusted without installing it machine-wide. Empty: the
    /// system trust store.
    /// </param>
    /// <param name="certFile">PEM client certificate for mutual TLS, or empty.</param>
    /// <param name="keyFile">PEM private key for <paramref name="certFile"/>.</param>
    /// <remarks>
    /// There is deliberately no option to skip verification: a TLS sink that
    /// trusts any certificate gives the appearance of a protected channel and
    /// none of the protection.
    /// </remarks>
    public static SslClientAuthenticationOptions TlsOptions(string serverName, string caFile, string certFile, string keyFile)
    {
        var opts = new SslClientAuthenticationOptions { TargetHost = serverName };
        if (caFile.Length > 0)
        {
            var roots = new X509Certificate2Collection();
            roots.ImportFromPemFile(caFile);
            if (roots.Count == 0) throw new InvalidDataException($"ca_file holds no certificate: {caFile}");
            opts.RemoteCertificateValidationCallback = (_, cert, _, errors) => ValidateAgainst(roots, cert, errors);
        }
        if (certFile.Length > 0)
            opts.ClientCertificates = new X509CertificateCollection
            {
                X509Certificate2.CreateFromPemFile(certFile, keyFile.Length > 0 ? keyFile : null)
            };
        return opts;
    }

    // Name checks still come from the platform (errors), the chain is rebuilt
    // against the configured roots only.
    private static bool ValidateAgainst(X509Certificate2Collection roots, X509Certificate? cert, SslPolicyErrors errors)
    {
        if (cert is not X509Certificate2 leaf) return false;
        if ((errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
            return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}

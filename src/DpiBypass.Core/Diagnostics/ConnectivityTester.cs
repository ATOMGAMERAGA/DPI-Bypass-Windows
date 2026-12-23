using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DpiBypass.Core.Dns;

namespace DpiBypass.Core.Diagnostics;

public enum ProbeOutcome
{
    Reachable = 0,
    DnsFailed = 1,
    ConnectRefused = 2,
    ConnectTimedOut = 3,

    /// <summary>The connection was torn down mid-handshake - the classic DPI reset.</summary>
    HandshakeReset = 4,

    /// <summary>Handshake timed out after the ClientHello, i.e. the request was swallowed.</summary>
    HandshakeTimedOut = 5,

    /// <summary>A certificate that is not the real site's - an interception box answered.</summary>
    CertificateRejected = 6,

    HttpFailed = 7,
}

/// <param name="Elapsed">Everything the probe did, end to end.</param>
/// <param name="Dns">
/// Name resolution on its own, or null when it was not measured separately.
/// </param>
/// <param name="Connect">
/// The TCP connect: one round trip plus the server's accept, and the nearest thing this
/// instrument has to a round trip time. It is not a game's ping and nothing may present
/// it as one, and no bypass recipe changes it: they all act on what is sent after it.
/// </param>
/// <param name="Handshake">
/// The TLS handshake after the connect: several more round trips and the certificate
/// work. It starts with the packet a recipe rewrites, so this is where one recipe costs
/// more than another.
/// </param>
public sealed record ProbeResult(
    ProbeOutcome Outcome,
    TimeSpan Elapsed,
    string? Detail = null,
    int? HttpStatus = null,
    TimeSpan? Dns = null,
    TimeSpan? Connect = null,
    TimeSpan? Handshake = null)
{
    public bool Success => Outcome == ProbeOutcome.Reachable;

    /// <summary>True when the failure looks like filtering rather than an offline machine.</summary>
    public bool LooksBlocked => Outcome is ProbeOutcome.HandshakeReset
        or ProbeOutcome.HandshakeTimedOut
        or ProbeOutcome.CertificateRejected;
}

/// <summary>
/// The scoring function the tuner optimises against.
/// </summary>
/// <remarks>
/// One method wide, and it exists so the sweep can be driven in a test without a socket:
/// the behaviour worth pinning - which candidate wins, what a superseded sweep installs,
/// what a sweep that finds nothing leaves behind - is decided entirely by the sequence of
/// results, not by how they were obtained.
/// </remarks>
public interface IConnectivityProbe
{
    Task<ProbeResult> ProbeAsync(string host, bool fetchHttp = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// One attempt that says how it went, for comparing recipes: a handshake the filter
    /// stopped is not tried again on the site's other address, because that would hide it.
    /// </summary>
    Task<ProbeResult> ProbeOnceAsync(
        string host,
        bool fetchHttp,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => ProbeAsync(host, fetchHttp, cancellationToken);
}

/// <summary>
/// Verifies a site end to end: encrypted DNS, TCP connect, real TLS handshake with
/// the hostname in SNI, then an HTTP request.
/// </summary>
/// <remarks>
/// Completing the handshake is the actual proof that a filter did not act on the
/// SNI, and validating the certificate chain catches the interception case where a
/// box answers on the site's behalf. That makes this both the "is it working?"
/// button and the scoring function the auto-tuner optimises.
/// </remarks>
public sealed class ConnectivityTester : IConnectivityProbe
{
    /// <summary>The site the user cares about, and what the tuner scores against.</summary>
    public const string PrimaryHost = "discord.com";

    public static readonly string[] DiscordEndpoints = ["discord.com", "gateway.discord.gg", "cdn.discordapp.com"];

    private readonly DohResolver _resolver;
    private readonly TimeSpan _timeout;

    public ConnectivityTester(DohResolver resolver, TimeSpan? timeout = null)
    {
        _resolver = resolver;
        _timeout = timeout ?? TimeSpan.FromSeconds(6);
    }

    public Task<ProbeResult> ProbeAsync(
        string host,
        bool fetchHttp = false,
        CancellationToken cancellationToken = default)
        => ProbeAsync(host, fetchHttp, onLocalPort: null, cancellationToken);

    public Task<ProbeResult> ProbeOnceAsync(
        string host,
        bool fetchHttp,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => ProbeAsync(host, fetchHttp, onLocalPort: null, timeout, once: true, cancellationToken);

    /// <summary>
    /// Probes a host and reports the local port of each connection as it is opened.
    /// </summary>
    /// <param name="onLocalPort">
    /// Called once per attempt, after the TCP connect and before a single byte of the
    /// handshake is written. That ordering is the point: it lets the caller apply a rule
    /// to this one socket - the discovery pass uses it so its control arm is the only
    /// connection to the site that goes out unprotected - and a callback that arrived
    /// after the ClientHello would be useless for that.
    /// </param>
    public Task<ProbeResult> ProbeAsync(
        string host,
        bool fetchHttp,
        Action<int>? onLocalPort,
        CancellationToken cancellationToken = default)
        => ProbeAsync(host, fetchHttp, onLocalPort, _timeout, once: false, cancellationToken);

    private async Task<ProbeResult> ProbeAsync(
        string host,
        bool fetchHttp,
        Action<int>? onLocalPort,
        TimeSpan timeout,
        bool once,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await _resolver.ResolveAsync(host, includeIPv6: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new ProbeResult(ProbeOutcome.DnsFailed, stopwatch.Elapsed, ex.Message);
        }

        var dns = stopwatch.Elapsed;

        if (addresses.Count == 0)
        {
            return new ProbeResult(ProbeOutcome.DnsFailed, stopwatch.Elapsed, "no A record", Dns: dns);
        }

        ProbeResult? last = null;
        foreach (var address in addresses.Take(2))
        {
            last = await ProbeAddressAsync(host, address, fetchHttp, onLocalPort, timeout, cancellationToken).ConfigureAwait(false);
            last = last with { Dns = dns };

            // An address nobody answers at says nothing about the recipe, so the next one
            // is still tried then.
            if (last.Success || (once && last.LooksBlocked))
            {
                return last;
            }
        }

        return last ?? new ProbeResult(ProbeOutcome.DnsFailed, stopwatch.Elapsed, "no candidate address", Dns: dns);
    }

    private async Task<ProbeResult> ProbeAddressAsync(
        string host,
        IPAddress address,
        bool fetchHttp,
        Action<int>? onLocalPort,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, 443), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(ProbeOutcome.ConnectTimedOut, stopwatch.Elapsed, $"{address}:443");
        }
        catch (SocketException ex)
        {
            return new ProbeResult(ProbeOutcome.ConnectRefused, stopwatch.Elapsed, ex.SocketErrorCode.ToString());
        }

        // The connect on its own. Everything after this point is handshake, and the two
        // are reported separately because they answer different questions.
        var connect = stopwatch.Elapsed;

        if (onLocalPort is not null && socket.LocalEndPoint is IPEndPoint local)
        {
            try
            {
                onLocalPort(local.Port);
            }
            catch (Exception)
            {
                // The caller's bookkeeping is not this probe's problem.
            }
        }

        await using var network = new NetworkStream(socket, ownsSocket: false);
        await using var tls = new SslStream(network, leaveInnerStreamOpen: true);

        try
        {
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    // Chain validation stays on: a filter answering with its own
                    // certificate must read as a failure, not as success.
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                },
                linked.Token).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            return new ProbeResult(ProbeOutcome.CertificateRejected, stopwatch.Elapsed, ex.Message, Connect: connect);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(ProbeOutcome.HandshakeTimedOut, stopwatch.Elapsed, "no ServerHello", Connect: connect);
        }
        catch (IOException ex)
        {
            return new ProbeResult(
                ProbeOutcome.HandshakeReset,
                stopwatch.Elapsed,
                ex.InnerException?.Message ?? ex.Message,
                Connect: connect);
        }

        var handshake = stopwatch.Elapsed - connect;

        if (!fetchHttp)
        {
            return new ProbeResult(
                ProbeOutcome.Reachable,
                stopwatch.Elapsed,
                tls.SslProtocol.ToString(),
                Connect: connect,
                Handshake: handshake);
        }

        try
        {
            var request = Encoding.ASCII.GetBytes(
                $"GET /robots.txt HTTP/1.1\r\nHost: {host}\r\nUser-Agent: DpiBypass/1.0\r\nConnection: close\r\nAccept: */*\r\n\r\n");
            await tls.WriteAsync(request, linked.Token).ConfigureAwait(false);

            var buffer = new byte[512];
            var read = await tls.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                return new ProbeResult(ProbeOutcome.HttpFailed, stopwatch.Elapsed, "empty response");
            }

            var statusLine = Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0];
            var status = ParseStatus(statusLine);
            return new ProbeResult(
                ProbeOutcome.Reachable,
                stopwatch.Elapsed,
                statusLine,
                status,
                Connect: connect,
                Handshake: handshake);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(ProbeOutcome.HttpFailed, stopwatch.Elapsed, "response timed out");
        }
        catch (IOException ex)
        {
            return new ProbeResult(ProbeOutcome.HttpFailed, stopwatch.Elapsed, ex.Message);
        }
    }

    private static int? ParseStatus(string statusLine)
    {
        var parts = statusLine.Split(' ');
        return parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : null;
    }
}

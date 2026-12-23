using System.Net;
using System.Net.Sockets;

namespace DpiBypass.Core.Network;

/// <summary>What stands between this machine and the internet.</summary>
public enum InternetState
{
    /// <summary>Something out there answered.</summary>
    Online = 0,

    /// <summary>There is no network at all: cable out, Wi-Fi off, flight mode.</summary>
    NoNetwork = 1,

    /// <summary>Connected to something - usually the router - that leads nowhere.</summary>
    NoInternet = 2,
}

/// <summary>
/// Answers "is there an internet connection at all?", which has to be settled before
/// anything here is allowed to say that a site is blocked.
/// </summary>
/// <remarks>
/// <para>
/// Without it a pulled cable is indistinguishable from a filter that beat every method:
/// the sweep tries all of them, none gets through, and the user is told that no working
/// method was found on a network that does not exist.
/// </para>
/// <para>
/// Addresses rather than names, so a DNS problem does not read as an outage; several
/// independent operators over both address families, so one of them being filtered does
/// not either; and a plain connection with no request, because opening one is all the
/// question needs. A refusal counts as an answer - somebody had to send it. One name is
/// tried as well, for networks that only let traffic out to places they know.
/// </para>
/// </remarks>
public static class InternetCheck
{
    public const string NoNetworkTitle = "İnternet bağlantısı bulunamadı";

    public const string NoNetworkDetail =
        "Wi-Fi veya kablo bağlantını kontrol et. Bağlantı gelince koruma kendiliğinden devam eder.";

    public const string NoInternetDetail =
        "Ağa bağlısın ama internet gelmiyor; modemi kontrol et. Bağlantı gelince koruma kendiliğinden devam eder.";

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(4);

    private static readonly EndPoint[] Targets =
    [
        new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443),
        new IPEndPoint(IPAddress.Parse("8.8.8.8"), 443),
        new IPEndPoint(IPAddress.Parse("9.9.9.9"), 443),
        new IPEndPoint(IPAddress.Parse("208.67.222.222"), 443),
        new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 443),
        new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 443),
        new DnsEndPoint("www.msftconnecttest.com", 80),
    ];

    public static string Describe(InternetState state) => state switch
    {
        InternetState.NoNetwork => NoNetworkDetail,
        InternetState.NoInternet => NoInternetDetail,
        _ => string.Empty,
    };

    public static Task<InternetState> CheckAsync(NetworkFingerprint network, CancellationToken cancellationToken = default)
        => CheckAsync(network, Targets, Budget, cancellationToken);

    internal static async Task<InternetState> CheckAsync(
        NetworkFingerprint network,
        IReadOnlyList<EndPoint> targets,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);

        // Asked even when no adapter with a gateway was found: a dial-up or VPN style
        // interface has none and still carries traffic, and "you have no internet" must
        // never be said to somebody who does.
        var pending = targets.Select(target => AnswersAsync(target, deadline.Token)).ToList();
        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(finished);
            if (await finished.ConfigureAwait(false))
            {
                await deadline.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(pending).ConfigureAwait(false);
                return InternetState.Online;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return network.IsOnline ? InternetState.NoInternet : InternetState.NoNetwork;
    }

    private static async Task<bool> AnswersAsync(EndPoint target, CancellationToken cancellationToken)
    {
        try
        {
            using var socket = target is IPEndPoint address
                ? new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(target, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SocketException exception)
        {
            return exception.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

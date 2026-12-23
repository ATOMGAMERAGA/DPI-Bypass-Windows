using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DpiBypass.Core.Network.SmartQueue;

/// <summary>
/// Measures the round trip to the nearest large public resolver.
/// </summary>
/// <remarks>
/// What matters is that it passes the home line, where the queue is; how far beyond it the
/// other end lies cancels out against the same measurement on a quiet line. Networks that
/// swallow pings are measured with a name query instead.
/// </remarks>
internal sealed class LineProbe
{
    private static readonly IPAddress[] Servers =
        [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8"), IPAddress.Parse("9.9.9.9")];

    internal const int TimeoutMs = 2000;
    private const int GiveUpAfter = 10;

    private (IPAddress Server, bool Query)? _chosen;
    private int _missed;

    /// <summary>One round trip in milliseconds, or null when nothing came back in time.</summary>
    public async Task<double?> MeasureAsync(CancellationToken cancellationToken)
    {
        _chosen ??= await ChooseAsync(cancellationToken).ConfigureAwait(false);
        if (_chosen is not { } chosen)
        {
            return null;
        }

        var result = await MeasureAsync(chosen.Server, chosen.Query, cancellationToken).ConfigureAwait(false);
        _missed = result is null ? _missed + 1 : 0;
        if (_missed >= GiveUpAfter)
        {
            (_chosen, _missed) = (null, 0);
        }

        return result;
    }

    private static async Task<(IPAddress, bool)?> ChooseAsync(CancellationToken cancellationToken)
    {
        foreach (var query in new[] { false, true })
        {
            var answers = await Task.WhenAll(Servers.Select(async server =>
                (server, ms: await MeasureAsync(server, query, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
            if (answers.Where(answer => answer.ms is not null).OrderBy(answer => answer.ms).Select(answer => answer.server).FirstOrDefault() is { } nearest)
            {
                return (nearest, query);
            }
        }

        return null;
    }

    private static async Task<double?> MeasureAsync(IPAddress server, bool query, CancellationToken cancellationToken)
    {
        try
        {
            return query
                ? await QueryAsync(server, cancellationToken).ConfigureAwait(false)
                : await PingAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or PingException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static async Task<double?> PingAsync(IPAddress server, CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(server, TimeSpan.FromMilliseconds(TimeoutMs), cancellationToken: cancellationToken).ConfigureAwait(false);
        return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
    }

    private static async Task<double?> QueryAsync(IPAddress server, CancellationToken cancellationToken)
    {
        // Asks who serves the root of the name system: every resolver has that at hand.
        byte[] question = [0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 1];
        var id = (ushort)Random.Shared.Next(1, 65536);
        BinaryPrimitives.WriteUInt16BigEndian(question, id);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeoutMs);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(server, 53, limit.Token).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        try
        {
            await socket.SendAsync(question, limit.Token).ConfigureAwait(false);
            var answer = new byte[1500];
            while (await socket.ReceiveAsync(answer, limit.Token).ConfigureAwait(false) is var length)
            {
                if (length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(answer) == id)
                {
                    return watch.Elapsed.TotalMilliseconds;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Nothing in time.
        }

        return null;
    }
}

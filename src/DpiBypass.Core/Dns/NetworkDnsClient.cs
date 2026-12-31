using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace DpiBypass.Core.Dns;

/// <summary>
/// Asks the name servers the network itself hands out, in the clear.
/// </summary>
/// <remarks>
/// The way out when no encrypted provider can be reached at all. Windows is pointed at our
/// own listener by then, so without this a school or an office that closes the public
/// resolvers would leave the machine with no names, and with that no internet, for as long
/// as the app is open.
/// </remarks>
internal static class NetworkDnsClient
{
    private static readonly TimeSpan PerServer = TimeSpan.FromSeconds(2);

    /// <returns>The first valid answer, carrying the ID the query came with, or null.</returns>
    public static async Task<byte[]?> AskAsync(
        IReadOnlyList<IPEndPoint> servers, byte[] query, CancellationToken cancellationToken)
    {
        foreach (var server in servers.Take(4))
        {
            // Unencrypted answers can be forged by anybody who guesses the ID, and the one
            // on a shared query is always zero.
            var mine = query.ToArray();
            DnsMessage.SetId(mine, (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1));

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(PerServer);

                var answer = await OverUdpAsync(server, mine, deadline.Token).ConfigureAwait(false);
                if ((answer[2] & 0x02) != 0)
                {
                    answer = await OverTcpAsync(server, mine, deadline.Token).ConfigureAwait(false);
                }

                DnsMessage.SetId(answer, DnsMessage.GetId(query));
                return answer;
            }
            catch (Exception ex) when (ex is SocketException or IOException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // The next one may answer.
            }
        }

        return null;
    }

    private static async Task<byte[]> OverUdpAsync(IPEndPoint server, byte[] query, CancellationToken cancellationToken)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(server, cancellationToken).ConfigureAwait(false);
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        DnsDivert.OwnQuestions.Add(port);
        try
        {
            await socket.SendAsync(query, SocketFlags.None, cancellationToken).ConfigureAwait(false);

            var buffer = new byte[65535];
            while (true)
            {
                var length = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                if (IsAnswer(query, buffer.AsSpan(0, length)))
                {
                    return buffer[..length];
                }
            }
        }
        finally
        {
            DnsDivert.OwnQuestions.Remove(port);
        }
    }

    private static async Task<byte[]> OverTcpAsync(IPEndPoint server, byte[] query, CancellationToken cancellationToken)
    {
        using var client = new TcpClient(server.AddressFamily);
        await client.ConnectAsync(server, cancellationToken).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(DnsStreamTransport.Frame(query), cancellationToken).ConfigureAwait(false);

        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
        var answer = new byte[(prefix[0] << 8) | prefix[1]];
        await stream.ReadExactlyAsync(answer, cancellationToken).ConfigureAwait(false);
        return IsAnswer(query, answer) ? answer : throw new IOException("The answer was to another question.");
    }

    private static bool IsAnswer(ReadOnlySpan<byte> query, ReadOnlySpan<byte> answer)
        => answer.Length >= DnsMessage.HeaderLength
            && DnsMessage.GetId(answer) == DnsMessage.GetId(query)
            && DnsMessage.IsResponseForQuery(query, answer);
}

using System.Net;
using System.Net.Sockets;

namespace DpiBypass.Tests;

/// <summary>A loopback port that is free for both halves of a DNS listener.</summary>
/// <remarks>
/// Asking only TCP is not enough. Windows sets whole ranges of ports aside for one
/// protocol, and the system hands out TCP ports one after another, so every test in a run
/// could be given a number that UDP refuses. Picking at random leaves such a range at once.
/// </remarks>
internal static class LoopbackPort
{
    public static int Free()
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var end = new IPEndPoint(IPAddress.Loopback, Random.Shared.Next(20_000, 60_000));
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                udp.Bind(end);
                tcp.Bind(end);
                return end.Port;
            }
            catch (SocketException)
            {
                // Taken, or set aside. Another one.
            }
        }

        throw new InvalidOperationException("No loopback port is free for both UDP and TCP.");
    }
}

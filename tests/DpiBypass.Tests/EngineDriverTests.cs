using System.Net;
using System.Net.Sockets;
using System.Text;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;
using Xunit;
using Xunit.Abstractions;

namespace DpiBypass.Tests;

/// <summary>
/// The engine with the real driver, Windows' own TCP stack and a real server.
/// </summary>
/// <remarks>
/// Runs only where DPIBYPASS_DRIVER_TESTS allows loading a driver. The server's answer is
/// the proof: it can only read a ClientHello that arrived whole and in place. There is no
/// inspector on this line, so what one would make of it is left to the model in
/// <see cref="SplitHandshakeTests"/>.
/// </remarks>
[Collection("driver")]
public sealed class EngineDriverTests(ITestOutputHelper output)
{
    /// <summary>A server the build already depends on.</summary>
    private const string Host = "api.github.com";

    [Fact]
    public void ABrowserSizedHandshakeSurvivesEveryRecipe()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var server = Dns.GetHostAddresses(Host, AddressFamily.InterNetwork)[0];
        var hello = SplitHandshakeTests.BrowserHello(Host, hostLast: true);

        var (answered, packets) = Handshake(server, hello);
        output.WriteLine($"engine: off: {Describe(answered, packets)}");
        Assert.True(answered, "the server does not answer even without the engine");
        var plain = packets.Count;

        var log = new List<string>();
        using var engine = new BypassEngine(
            new TargetMatcher { Scope = ProtectionScope.Everything }, null, line => { lock (log) log.Add(line); });
        engine.Start();
        Assert.Contains("Kernel filter: handshakes only.", log);

        var failures = new List<string>();
        foreach (var strategy in StrategyLibrary.All)
        {
            engine.Strategy = strategy;
            (answered, packets) = Handshake(server, hello);
            output.WriteLine($"engine: {strategy.Id}: {Describe(answered, packets)}");

            if (!answered) failures.Add($"{strategy.Id}: no answer");
            if (strategy.IsPassthrough) continue;

            // Judged by this connection's own packets: the engine's counters also include
            // whatever else the machine is connecting to meanwhile.
            if (packets.Count <= plain) failures.Add($"{strategy.Id}: not rewritten");
            if (strategy.Anchor == SplitAnchor.HostMiddle && packets.Any(ShowsHost)) failures.Add($"{strategy.Id}: hostname in one packet");
        }

        engine.Stop();
        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    private static string Describe(bool answered, List<byte[]> packets)
        => $"{(answered ? "answered" : "NO ANSWER")}, payloads {string.Join("+", packets.Select(packet => packet.Length))}, "
            + $"hostname whole in {packets.Count(ShowsHost)}";

    private static bool ShowsHost(byte[] payload) => payload.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Host)) >= 0;

    /// <summary>Opens a connection, sends the hello and reads the start of the answer.</summary>
    private static (bool Answered, List<byte[]> Packets) Handshake(IPAddress server, byte[] hello)
    {
        // Below the engine, so it sees what the engine sent.
        using var witness = WinDivertHandle.Open(
            $"outbound and ip.DstAddr == {server} and tcp.DstPort == 443 and tcp.PayloadLength > 0",
            WinDivertLayer.Network, 100, WinDivertFlags.Sniff | WinDivertFlags.RecvOnly);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveTimeout = 8000,
        };
        socket.Connect(server, 443);
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        socket.Send(hello);

        var answer = new byte[6];
        var read = 0;
        try
        {
            while (read < answer.Length && socket.Receive(answer, read, answer.Length - read, SocketFlags.None) is > 0 and var got)
            {
                read += got;
            }
        }
        catch (SocketException)
        {
            // Reported as no answer.
        }

        var packets = new List<byte[]>();
        var buffer = new byte[65535];
        var address = default(WinDivertAddress);
        using var enough = new Timer(_ => witness.Shutdown(), null, 500, Timeout.Infinite);
        while (witness.Receive(buffer, out var length, ref address))
        {
            var parsed = TcpIpPacket.Parse(buffer.AsSpan(0, length));
            if (parsed.IsValid && parsed.SourcePort == port)
            {
                packets.Add(buffer.AsSpan(parsed.PayloadOffset, parsed.PayloadLength).ToArray());
            }
        }

        // Handshake record, ServerHello.
        return (read == answer.Length && answer[0] == 0x16 && answer[5] == 0x02, packets);
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Vodafone;
using Xunit;
using Xunit.Abstractions;

namespace DpiBypass.Tests;

/// <summary>
/// The hotspot rule against the real driver: packets go in at 128 and leave at 65.
/// </summary>
/// <remarks>
/// Loads a kernel driver and needs administrator rights, so it runs only where
/// DPIBYPASS_DRIVER_TESTS says it may - the release pipeline, on a throwaway machine.
/// </remarks>
public sealed class HotspotDriverTests(ITestOutputHelper output)
{
    /// <summary>Fewer than the witness can queue, so that every one of them can be asked for.</summary>
    private const int Packets = 12_000;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PacketsLeaveAtTheConfiguredTtl(bool useNative)
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;
        if (useNative) Assert.True(NativeTtlLoop.TryGet(out var problem) is not null, problem);

        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.ReceiveBufferSize = 64 * 1024 * 1024;
        var port = ((IPEndPoint)receiver.LocalEndPoint!).Port;
        var loopback = NetworkInterface.LoopbackInterfaceIndex;

        // Below the rule, so it sees what the rule sent.
        using var witness = WinDivertHandle.Open(
            $"outbound and udp.DstPort == {port}", WinDivertLayer.Network, 100, WinDivertFlags.Sniff | WinDivertFlags.RecvOnly);
        witness.SetParam(WinDivertParam.QueueLength, 16384);
        witness.SetParam(WinDivertParam.QueueTime, 8000);
        witness.SetParam(WinDivertParam.QueueSize, 32 * 1024 * 1024);

        var log = new List<string>();
        using var fix = new HotspotTtlFix(line => { lock (log) log.Add(line); }) { UseNativeLoop = useNative };
        fix.Apply(loopback, TtlFixSettings.Default);
        Assert.Equal(!useNative, log.Any(line => line.Contains("built-in", StringComparison.Ordinal)));

        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Ttl = 128 };
        sender.Connect(IPAddress.Loopback, port);
        var payload = new byte[200];
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < Packets; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload, i);
            sender.Send(payload);
            // The driver holds a few thousand packets; outrunning it measures drops.
            if (i % 500 == 499) WaitFor(fix, i - 500, 2000);
        }

        WaitFor(fix, Packets, 5000);
        clock.Stop();
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;

        var packet = new byte[2048];
        var address = default(WinDivertAddress);
        // A lost packet would leave the last Receive waiting for good.
        using var giveUp = new Timer(_ => witness.Shutdown(), null, 10_000, Timeout.Infinite);
        for (var i = 0; i < Packets; i++)
        {
            Assert.True(witness.Receive(packet, out var length, ref address), $"packet {i} never left");
            Assert.Equal(65, packet[8]);
            // None missing, none twice, in order, and unchanged apart from that byte and
            // the checksum that covers it.
            Assert.Equal(228, length);
            Assert.Equal(i, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(28)));
        }

        // At least: the rule covers the whole interface, and Windows talks to itself on it.
        Assert.True(fix.RewrittenPackets >= Packets, $"{fix.RewrittenPackets} rewritten");

        // And they arrive: a datagram with a bad header would not.
        receiver.ReceiveTimeout = 3000;
        Assert.Equal(200, receiver.Receive(packet));

        fix.Clear();
        Assert.False(fix.IsActive);
        Assert.DoesNotContain(log, line => line.Contains("worker stopped", StringComparison.Ordinal));
        output.WriteLine($"{(useNative ? "rust" : "c#")}: {fix.RewrittenPackets} packets in {clock.ElapsedMilliseconds} ms, "
            + $"process CPU {cpu.TotalMilliseconds:0} ms, batches {fix.NativeBatches}");
    }

    private static void WaitFor(HotspotTtlFix fix, long packets, int milliseconds)
    {
        var limit = Stopwatch.StartNew();
        while (fix.RewrittenPackets < packets && limit.ElapsedMilliseconds < milliseconds) Thread.Sleep(1);
    }
}

using System.Buffers.Binary;
using System.Text;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>
/// A browser's ClientHello as it really leaves: two packets, the hostname possibly in the
/// second. Every recipe is run on it and what comes out is given to a model of the server,
/// which must receive exactly what the browser wrote, and to models of the inspector.
/// </summary>
public sealed class SplitHandshakeTests
{
    private const string Host = "gateway.discord.gg";
    private const uint Sequence = 0xFFFFFE00; // wraps inside the handshake
    private const int Mss = 1452;

    /// <summary>The size of today's browser handshakes, with the hostname where it is asked for.</summary>
    internal static byte[] BrowserHello(string host, bool hostLast, int keyShare = 1500)
    {
        var name = Encoding.ASCII.GetBytes(host);
        byte[] sni = [0, 0, 0, (byte)(name.Length + 5), 0, (byte)(name.Length + 3), 0, 0, (byte)name.Length, .. name];
        byte[] big = [0x00, 0x15, (byte)(keyShare >> 8), (byte)keyShare, .. new byte[keyShare]];
        byte[] small =
        [
            0x00, 0x0a, 0x00, 0x08, 0x00, 0x06, 0x00, 0x1d, 0x00, 0x17, 0x00, 0x18,
            0x00, 0x0b, 0x00, 0x02, 0x01, 0x00,
            0x00, 0x0d, 0x00, 0x0c, 0x00, 0x0a, 0x04, 0x03, 0x08, 0x04, 0x04, 0x01, 0x05, 0x03, 0x02, 0x01,
        ];
        byte[] extensions = hostLast ? [.. small, .. big, .. sni] : [.. sni, .. small, .. big];
        var random = new byte[64];
        new Random(7).NextBytes(random);
        byte[] body =
        [
            0x03, 0x03, .. random[..32], 32, .. random[32..],
            0x00, 0x08, 0xc0, 0x2b, 0xc0, 0x2f, 0xc0, 0x2c, 0xc0, 0x30, 0x01, 0x00,
            (byte)(extensions.Length >> 8), (byte)extensions.Length, .. extensions,
        ];
        var record = body.Length + 4;
        return [0x16, 3, 1, (byte)(record >> 8), (byte)record, 1, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }

    private static byte[] Packet(byte[] payload, uint sequence, bool push, bool ipv6)
    {
        var packet = ipv6
            ? PacketFactory.BuildIPv6Tcp(payload, sequence: sequence)
            : PacketFactory.BuildIPv4Tcp(payload, sequence: sequence);
        packet[(ipv6 ? 40 : 20) + 13] = push ? (byte)0x18 : (byte)0x10;
        return packet;
    }

    private static List<byte[]> OnTheWire(
        BypassStrategy strategy,
        byte[] hello,
        int cut = Mss,
        bool ipv6 = false,
        Action<TargetMatcher>? configure = null,
        Func<int, bool>? refuse = null)
    {
        var matcher = new TargetMatcher { Scope = ProtectionScope.BlockedSites };
        configure?.Invoke(matcher);
        using var engine = new BypassEngine(matcher) { Strategy = strategy, ChecksumWriter = WriteGoodChecksum };

        var wire = new List<byte[]>();
        var asked = 0;
        bool Send(ReadOnlySpan<byte> packet, ref WinDivertAddress address, out int error)
        {
            error = 0;
            if (refuse?.Invoke(asked++) == true) return false;
            wire.Add(packet.ToArray());
            return true;
        }

        var scratch = new byte[65535];
        byte[][] packets = cut >= hello.Length
            ? [Packet(hello, Sequence, true, ipv6)]
            : [Packet(hello[..cut], Sequence, false, ipv6), Packet(hello[cut..], unchecked(Sequence + (uint)cut), true, ipv6)];

        foreach (var packet in packets)
        {
            var address = default(WinDivertAddress);
            if (engine.TryHoldOrJoin(packet, address, out var first)) continue;
            Assert.True(engine.ProcessTcp(packet, first, scratch, ref address, Send, () => { }));
        }

        return wire;
    }

    /// <summary>Any value but the one a decoy is spoiled with.</summary>
    private static bool WriteGoodChecksum(Span<byte> packet, ref WinDivertAddress address)
    {
        TcpIpPacket.SetChecksum(packet, TcpIpPacket.Parse(packet).TcpHeaderOffset, 0x1234);
        return true;
    }

    private static ReadOnlySpan<byte> Payload(byte[] packet)
    {
        var parsed = TcpIpPacket.Parse(packet);
        return packet.AsSpan(parsed.PayloadOffset, parsed.PayloadLength);
    }

    /// <summary>Drops what a server never sees or refuses, then lines the rest up by sequence number.</summary>
    private static byte[] ServerReceives(IEnumerable<byte[]> wire, int length)
    {
        var stream = new byte[length];
        var filled = new bool[length];

        foreach (var packet in wire)
        {
            var parsed = TcpIpPacket.Parse(packet);
            var checksum = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(parsed.TcpHeaderOffset + 16));
            if (parsed.TimeToLive <= 8 || checksum == 0xBAD1) continue;

            var offset = unchecked((int)(parsed.SequenceNumber - Sequence));
            for (var i = 0; i < parsed.PayloadLength; i++)
            {
                var at = offset + i;
                if (at < 0) continue; // before the window: already acknowledged
                Assert.False(filled[at], "the server was sent the same byte twice");
                filled[at] = true;
                stream[at] = packet[parsed.PayloadOffset + i];
            }
        }

        Assert.All(filled, Assert.True);
        return stream;
    }

    private static bool AnyPacketShows(IEnumerable<byte[]> wire, string host)
        => wire.Any(packet => Payload(packet).IndexOf(Encoding.ASCII.GetBytes(host)) >= 0);

    public static TheoryData<string, bool, bool> EveryRecipe()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var strategy in StrategyLibrary.All)
        foreach (var hostLast in new[] { true, false })
        foreach (var ipv6 in new[] { true, false })
        {
            data.Add(strategy.Id, hostLast, ipv6);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryRecipe))]
    public void TheServerReceivesExactlyWhatTheBrowserWrote(string id, bool hostLast, bool ipv6)
    {
        var hello = BrowserHello(Host, hostLast);
        var wire = OnTheWire(StrategyLibrary.Find(id)!, hello, ipv6: ipv6);

        Assert.Equal(hello, ServerReceives(wire, hello.Length));
        Assert.All(wire, packet => Assert.InRange(Payload(packet).Length, 1, Mss));
        Assert.All(wire, packet => Assert.Equal(packet.Length, TcpIpPacket.Parse(packet).TotalLength));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHostnameInTheSecondPacketIsCutLikeAnyOther(bool hostLast)
    {
        var hello = BrowserHello(Host, hostLast);
        Assert.True(AnyPacketShows(OnTheWire(StrategyLibrary.Passthrough, hello), Host));

        foreach (var strategy in StrategyLibrary.All.Where(s => s.Split != SplitMode.None && s.Anchor == SplitAnchor.HostMiddle))
        {
            Assert.False(AnyPacketShows(OnTheWire(strategy, hello), Host), strategy.Id);
        }
    }

    [Fact]
    public void AnInspectorThatReassemblesReadsTheDecoyInstead()
    {
        var hello = BrowserHello(Host, hostLast: true);

        foreach (var strategy in StrategyLibrary.All.Where(s => s.Fake is FakeMode.ExpiredTtl or FakeMode.BadChecksum))
        {
            // The first byte it is shown for a position is the one it keeps.
            var seen = new SortedDictionary<int, byte>();
            foreach (var packet in OnTheWire(strategy, hello))
            {
                var parsed = TcpIpPacket.Parse(packet);
                var offset = unchecked((int)(parsed.SequenceNumber - Sequence));
                for (var i = 0; i < parsed.PayloadLength; i++)
                {
                    seen.TryAdd(offset + i, packet[parsed.PayloadOffset + i]);
                }
            }

            var stream = seen.Where(pair => pair.Key >= 0).Select(pair => pair.Value).ToArray();
            Assert.True(TlsClientHello.TryParse(stream, out var hostSeen));
            Assert.Contains(hostSeen.ServerName, FakePayloadFactory.DecoyHosts);
        }
    }

    [Fact]
    public void ASiteTheUserExcludedIsLeftAloneWhicheverPacketNamesIt()
    {
        var hello = BrowserHello(Host, hostLast: true);
        var wire = OnTheWire(StrategyLibrary.Default, hello, configure: matcher => matcher.ExcludedDomains.Add("discord.gg"));

        Assert.Equal(2, wire.Count);
        Assert.Equal(hello[..Mss], Payload(wire[0]).ToArray());
        Assert.Equal(hello[Mss..], Payload(wire[1]).ToArray());
    }

    [Fact]
    public void ARefusedRewriteSendsBothHalvesAsTheyCame()
    {
        var hello = BrowserHello(Host, hostLast: true);
        var wire = OnTheWire(StrategyLibrary.SplitSni, hello, refuse: attempt => attempt == 0);

        Assert.Equal(hello, ServerReceives(wire, hello.Length));
        Assert.Equal(2, wire.Count);
    }

    [Fact]
    public void OnePacketTheCardWasGoingToCutIsCutToFit()
    {
        var hello = BrowserHello(Host, hostLast: true);

        foreach (var strategy in StrategyLibrary.All.Where(s => !s.IsPassthrough))
        {
            var wire = OnTheWire(strategy, hello, cut: hello.Length);
            Assert.Equal(hello, ServerReceives(wire, hello.Length));
            Assert.All(wire, packet => Assert.InRange(Payload(packet).Length, 1, 1360));
        }
    }

    [Fact]
    public void AProgramThatWritesInCrumbsDoesNotGetCrumbsBack()
    {
        var hello = BrowserHello(Host, hostLast: true, keyShare: 900);
        var first = Packet(hello[..10], Sequence, push: true, ipv6: false);
        var second = Packet(hello[10..], unchecked(Sequence + 10), push: true, ipv6: false);
        using var engine = new BypassEngine(new TargetMatcher { Scope = ProtectionScope.Everything })
        {
            Strategy = StrategyLibrary.SplitSni,
            ChecksumWriter = WriteGoodChecksum,
        };
        var wire = new List<byte[]>();
        bool Send(ReadOnlySpan<byte> packet, ref WinDivertAddress address, out int error)
        {
            error = 0;
            wire.Add(packet.ToArray());
            return true;
        }

        var address = default(WinDivertAddress);
        Assert.True(engine.TryHoldOrJoin(first, address, out _));
        Assert.False(engine.TryHoldOrJoin(second, address, out var half));
        Assert.True(engine.ProcessTcp(second, half, new byte[65535], ref address, Send, () => { }));
        Assert.Equal(hello, ServerReceives(wire, hello.Length));
        Assert.InRange(wire.Count, 2, 4);
    }

    [Fact]
    public async Task AFirstHalfOnItsOwnIsLetGoOnce()
    {
        var hello = BrowserHello(Host, hostLast: true);
        var packet = Packet(hello[..Mss], Sequence, push: false, ipv6: false);
        var released = new List<HeldPacket>();
        var signal = new TaskCompletionSource();
        using var assembler = new HandshakeAssembler(held =>
        {
            lock (released) released.Add(held);
            signal.TrySetResult();
        });

        var parsed = TcpIpPacket.Parse(packet);
        Assert.True(HandshakeAssembler.IsIncomplete(parsed, packet));
        Assert.True(assembler.TryHold(parsed, packet, default));
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        assembler.ReleaseAll();

        Assert.Equal(packet, Assert.Single(released).Bytes);
        Assert.Equal(0, assembler.HeldCount);
    }

    [Fact]
    public void OnlyTheRightPacketCompletesAHandshake()
    {
        var hello = BrowserHello(Host, hostLast: true);
        var first = Packet(hello[..Mss], Sequence, push: false, ipv6: false);
        using var assembler = new HandshakeAssembler(_ => { });
        Assert.True(assembler.TryHold(TcpIpPacket.Parse(first), first, default));

        var wrongPlace = Packet(hello[Mss..], Sequence, push: true, ipv6: false);
        Assert.Null(assembler.TakeFirstHalf(TcpIpPacket.Parse(wrongPlace), wrongPlace));

        var next = unchecked(Sequence + Mss);
        var otherPort = PacketFactory.BuildIPv4Tcp(hello[Mss..], sourcePort: 51001, sequence: next);
        Assert.Null(assembler.TakeFirstHalf(TcpIpPacket.Parse(otherPort), otherPort));

        var otherServer = Packet(hello[Mss..], next, push: true, ipv6: false);
        otherServer[19]++;
        Assert.Null(assembler.TakeFirstHalf(TcpIpPacket.Parse(otherServer), otherServer));

        var right = Packet(hello[Mss..], next, push: true, ipv6: false);
        Assert.NotNull(assembler.TakeFirstHalf(TcpIpPacket.Parse(right), right));
        Assert.Null(assembler.TakeFirstHalf(TcpIpPacket.Parse(right), right));
    }

    [Fact]
    public void NothingIsHeldThatNeedNotBe()
    {
        using var engine = new BypassEngine(new TargetMatcher { Scope = ProtectionScope.Everything });
        var late = BrowserHello(Host, hostLast: true);
        var early = BrowserHello(Host, hostLast: false);
        bool Held(byte[] payload) => engine.TryHoldOrJoin(Packet(payload, Sequence, false, false), default, out _);

        Assert.False(Held(early[..Mss]));                                       // the hostname is already here
        Assert.False(Held(FakePayloadFactory.CreateTlsClientHello(Host)));      // complete
        Assert.False(Held(BrowserHello(Host, true, keyShare: 4000)[..Mss]));    // the rest would not get past the filter
        Assert.False(Held([0x17, 3, 3, 0x20, 0, .. new byte[1000]]));           // ordinary traffic

        engine.Strategy = StrategyLibrary.Passthrough;
        Assert.False(Held(late[..Mss]));
        engine.Strategy = StrategyLibrary.Default;
        Assert.True(Held(late[..Mss]));
    }
}

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Vodafone;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>
/// Holds the Rust packet loop to exactly what the managed one does, without a driver.
/// </summary>
/// <remarks>
/// Needs <c>cargo build --release</c> in <c>native/</c>. A checkout without Rust skips the
/// comparison; the release pipeline sets DPIBYPASS_REQUIRE_NATIVE, and there a missing
/// library is a failure.
/// </remarks>
public sealed unsafe class NativeTtlLoopTests
{
    private const uint Impostor = 1u << 19;

    [Fact]
    public void BothLoopsSendTheSamePackets()
    {
        if (Loop() is not { } loop) return;

        foreach (var dropIPv6 in new[] { true, false })
        {
            var random = new Random(20_26);
            var settings = new TtlFixSettings { DropIPv6 = dropIPv6 };
            using var fake = new FakeDriver();
            using var managed = new HotspotTtlFix();
            Configure(managed, settings);
            var expected = new List<Sent>();

            for (var batch = 0; batch < 400; batch++)
            {
                var packets = new List<(byte[], uint)>();
                for (var i = random.Next(1, 65); i > 0; i--)
                {
                    var packet = AnyPacket(random);
                    var bits = random.Next(6) == 0 ? Impostor : 0;
                    packets.Add((packet, bits));
                    Expect(managed, settings, packet, bits, expected);
                }

                fake.Batches.Enqueue(packets);
            }

            var counters = Counters();
            Assert.Equal(0, loop.Run(1, settings, counters, _ => { }));

            Assert.Equal(expected.Count, fake.Sent.Count);
            for (var i = 0; i < expected.Count; i++)
            {
                Assert.True(expected[i].Bits == fake.Sent[i].Bits, $"flags of packet {i}");
                Assert.True(expected[i].Bytes.AsSpan().SequenceEqual(fake.Sent[i].Bytes), $"bytes of packet {i}");
            }

            Assert.Equal(managed.DroppedIPv6Packets, counters[NativeTtlLoop.IPv6Dropped]);
            Assert.Equal(managed.ForwardedIPv6Packets, counters[NativeTtlLoop.IPv6Forwarded]);
            Assert.True(counters[NativeTtlLoop.Rewritten] > 1000);
            Assert.Equal(400, counters[NativeTtlLoop.Batches]);
            Assert.True(fake.Calls < fake.Sent.Count / 2, "neighbouring packets should leave in one call");
        }
    }

    [Fact]
    public void ABatchThatDoesNotAddUpGoesBackUntouched()
    {
        if (Loop() is not { } loop) return;

        using var fake = new FakeDriver();
        var good = Ipv4(128, 40);
        var lying = Ipv4(128, 40);
        BinaryPrimitives.WriteUInt16BigEndian(lying.AsSpan(2), 0);
        fake.Batches.Enqueue([(good, 0), (lying, 0), (good, 0)]);

        var counters = Counters();
        Assert.Equal(0, loop.Run(1, TtlFixSettings.Default, counters, _ => { }));
        Assert.Equal(0, counters[NativeTtlLoop.Rewritten]);
        Assert.Equal([.. good, .. lying, .. good], fake.Sent.SelectMany(s => s.Bytes).ToArray());
    }

    [Fact]
    public void DriverErrorsEndTheLoopAndATruncatedPacketDoesNot()
    {
        if (Loop() is not { } loop) return;

        using var fake = new FakeDriver();
        fake.Errors.Enqueue(122);
        fake.Errors.Enqueue(1450);
        Assert.Equal(1450, loop.Run(1, TtlFixSettings.Default, Counters(), _ => { }));

        foreach (var closed in new uint[] { 232, 995, 6, 1168 })
        {
            fake.Errors.Enqueue(closed);
            Assert.Equal(0, loop.Run(1, TtlFixSettings.Default, Counters(), _ => { }));
        }
    }

    [Fact]
    public void AMinecraftJoinIsReportedAndSurvivesARefusal()
    {
        if (Loop() is not { } loop) return;

        using var fake = new FakeDriver();
        var join = Tcp(65, Handshake(2));
        fake.Batches.Enqueue([(join, 0)]);
        fake.Batches.Enqueue([(Tcp(65, Handshake(3)), 0)]);
        var events = new List<NativeTtlEvent>();
        Assert.Equal(0, loop.Run(1, TtlFixSettings.Default, Counters(), events.Add));
        Assert.Equal([NativeTtlEvent.LoginSplit, NativeTtlEvent.TransferSplit], events);
        Assert.Equal(4, fake.Sent.Count);

        fake.Sent.Clear();
        events.Clear();
        fake.RefuseSends = 1;
        fake.Batches.Enqueue([(join, 0)]);
        Assert.Equal(0, loop.Run(1, TtlFixSettings.Default, Counters(), events.Add));
        Assert.Equal([NativeTtlEvent.SplitFailed], events);
        Assert.Equal(join, Assert.Single(fake.Sent).Bytes);
    }

    // --- the same step, done by the managed code -------------------------------------

    private static void Configure(HotspotTtlFix fix, TtlFixSettings settings)
        => typeof(HotspotTtlFix).GetProperty(nameof(HotspotTtlFix.Settings))!.SetValue(fix, settings);

    private static void Expect(HotspotTtlFix fix, TtlFixSettings settings, byte[] original, uint bits, List<Sent> sent)
    {
        var packet = original.ToArray();
        var address = new WinDivertAddress { Bits = bits };
        if (!fix.TryFix(packet, out var change, address.Impostor)) return;
        if (change is { } edit && !HotspotTtlFix.RecalculateIpChecksum(packet, ref address))
        {
            packet[edit.Offset] = edit.Previous;
        }

        if (MinecraftHandshakeSplit.TryCreateSegments(packet, settings.Guard, out var first, out var second, out _))
        {
            sent.Add(new(first, address.Bits));
            sent.Add(new(second, address.Bits));
            return;
        }

        sent.Add(new(packet, address.Bits));
    }

    // --- packets ----------------------------------------------------------------------

    private static byte[] AnyPacket(Random random)
    {
        byte[] ttls = [3, 8, 31, 32, 64, 65, 66, 128, 255];
        var ttl = ttls[random.Next(ttls.Length)];
        var packet = random.Next(8) switch
        {
            0 => Tcp(ttl, Handshake(random.Next(1, 5))),
            1 or 2 => Ipv6(random, ttl),
            3 => Tcp(ttl, RandomBytes(random, random.Next(0, 60))),
            _ => Ipv4(ttl, random.Next(20, 1500)),
        };

        // A packet the parsers must refuse, without breaking up the batch it is in.
        if (random.Next(10) == 0)
        {
            var at = random.Next(packet.Length);
            if (at is not (0 or 2 or 3 or 4 or 5)) packet[at] = (byte)random.Next(256);
        }

        if (random.Next(40) == 0) packet[0] = (byte)((packet[0] & 0xF0) | random.Next(16));
        return packet;
    }

    private static byte[] RandomBytes(Random random, int length)
    {
        var bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    private static byte[] Ipv4(byte ttl, int length)
    {
        var packet = new byte[length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)length);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), 0xFFFF);
        packet[8] = ttl;
        packet[9] = 17;
        packet[12] = 192; packet[15] = 7; packet[16] = 1; packet[19] = 1;
        return packet;
    }

    private static byte[] Tcp(byte ttl, byte[] payload)
    {
        var packet = Ipv4(ttl, 40 + payload.Length);
        packet[9] = 6;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), 25565);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(24), 0xFFFFFFFE);
        packet[32] = 0x50;
        packet[33] = 0x98; // CWR, PSH, ACK
        payload.CopyTo(packet, 40);
        return packet;
    }

    private static byte[] Handshake(int intent)
    {
        var host = Encoding.UTF8.GetBytes("oyun.örnek.example");
        byte[] frame = [0, 0x82, 0x06, (byte)host.Length, .. host, 0x63, 0xDD, (byte)intent];
        return [(byte)frame.Length, .. frame];
    }

    private static byte[] Ipv6(Random random, byte hopLimit)
    {
        var packet = new byte[40 + 8 + random.Next(8, 80)];
        packet[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(packet.Length - 40));
        var extended = random.Next(3) == 0;
        packet[6] = extended ? (byte)0 : random.Next(2) == 0 ? (byte)17 : (byte)6;
        packet[7] = hopLimit;
        byte[][] destinations = [[0x20, 0x01], [0xFE, 0x80], [0xFF, 0x02], [0xFF, 0x01], [0xFF, 0x05], [0xFE, 0xC0]];
        destinations[random.Next(destinations.Length)].CopyTo(packet, 24);
        var transport = 40;
        if (extended)
        {
            packet[40] = 17;
            transport = 48;
        }

        ushort[] ports = [53, 853, 443, 5353];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(transport + 2), ports[random.Next(ports.Length)]);
        return packet;
    }

    // --- a driver made of queues ---------------------------------------------------------

    private static long[] Counters() => GC.AllocateArray<long>(NativeTtlLoop.CounterSlots, pinned: true);

    private static NativeTtlLoop? Loop()
    {
        var target = Path.Combine(Path.GetDirectoryName(RepoFiles.Find("native", "Cargo.toml"))!, "target");
        string[] candidates = OperatingSystem.IsWindows()
            ? ["x86_64-pc-windows-msvc/release/dpibypass_native.dll", "release/dpibypass_native.dll"]
            : ["release/libdpibypass_native.so"];
        var path = candidates.Select(c => Path.Combine(target, c)).FirstOrDefault(File.Exists);
        if (path is null)
        {
            Assert.True(Environment.GetEnvironmentVariable("DPIBYPASS_REQUIRE_NATIVE") is null, "the native library was not built");
            return null;
        }

        return NativeTtlLoop.Load(path, new NativeTtlLoop.Driver
        {
            Receive = (nint)(delegate* unmanaged<nint, byte*, uint, uint*, ulong, WinDivertAddress*, uint*, nint, int>)&FakeDriver.Receive,
            Send = (nint)(delegate* unmanaged<nint, byte*, uint, uint*, ulong, WinDivertAddress*, uint, nint, int>)&FakeDriver.Send,
            Checksums = (nint)(delegate* unmanaged<byte*, uint, WinDivertAddress*, ulong, int>)&FakeDriver.Checksums,
            LastError = (nint)(delegate* unmanaged<uint>)&FakeDriver.LastError,
            Shutdown = (nint)(delegate* unmanaged<uint>)&FakeDriver.LastError,
        });
    }

    private sealed record Sent(byte[] Bytes, uint Bits);

    private sealed class FakeDriver : IDisposable
    {
        [ThreadStatic] private static FakeDriver? _current;

        public FakeDriver() => _current = this;

        public Queue<List<(byte[] Bytes, uint Bits)>> Batches { get; } = new();

        public Queue<uint> Errors { get; } = new();

        public List<Sent> Sent { get; } = [];

        public int Calls { get; private set; }

        public int RefuseSends { get; set; }

        private uint _error;

        public void Dispose() => _current = null;

        [UnmanagedCallersOnly]
        public static uint LastError() => _current!._error;

        [UnmanagedCallersOnly]
        public static int Checksums(byte* packet, uint length, WinDivertAddress* address, ulong flags) => 1;

        [UnmanagedCallersOnly]
        public static int Receive(nint handle, byte* buffer, uint capacity, uint* received, ulong flags,
            WinDivertAddress* addresses, uint* addressBytes, nint overlapped)
        {
            var self = _current!;
            if (self.Errors.TryDequeue(out var error) || !self.Batches.TryDequeue(out var batch))
            {
                self._error = error == 0 ? 232 : error;
                return 0;
            }

            var room = new Span<byte>(buffer, (int)capacity);
            var at = 0;
            Assert.True(batch.Count * sizeof(WinDivertAddress) <= *addressBytes);
            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].Bytes.CopyTo(room[at..]);
                at += batch[i].Bytes.Length;
                addresses[i] = new WinDivertAddress { Bits = batch[i].Bits };
            }

            *received = (uint)at;
            *addressBytes = (uint)(batch.Count * sizeof(WinDivertAddress));
            return 1;
        }

        [UnmanagedCallersOnly]
        public static int Send(nint handle, byte* packets, uint length, uint* sent, ulong flags,
            WinDivertAddress* addresses, uint addressBytes, nint overlapped)
        {
            var self = _current!;
            self.Calls++;
            if (self.RefuseSends-- > 0) return 0;

            var data = new ReadOnlySpan<byte>(packets, (int)length);
            var count = (int)addressBytes / sizeof(WinDivertAddress);
            for (var i = 0; i < count; i++)
            {
                // Like the driver, which also goes by what the packet says of itself.
                var size = count == 1 ? data.Length
                    : data[0] >> 4 == 4 ? BinaryPrimitives.ReadUInt16BigEndian(data[2..])
                    : 40 + BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
                if (size < 20) size = data.Length;
                self.Sent.Add(new(data[..size].ToArray(), addresses[i].Bits));
                data = data[size..];
                if (data.IsEmpty) break;
            }

            *sent = length;
            return 1;
        }
    }
}

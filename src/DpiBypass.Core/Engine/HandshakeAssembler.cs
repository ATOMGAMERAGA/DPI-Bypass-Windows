using System.Buffers.Binary;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;

namespace DpiBypass.Core.Engine;

/// <summary>One packet copied out of the receive buffer, with the driver's notes on it.</summary>
internal sealed class HeldPacket(byte[] bytes, WinDivertAddress address)
{
    public byte[] Bytes { get; } = bytes;

    public WinDivertAddress Address = address;
}

/// <summary>
/// Puts a ClientHello that was sent as two packets back together.
/// </summary>
/// <remarks>
/// <para>
/// Browsers now offer a post-quantum key share, which makes their ClientHello about 1.8 KB
/// - more than one packet - and they shuffle its extensions on every connection. In almost
/// half of them the hostname is therefore not in the first packet at all. Looking at that
/// packet alone, the engine could neither tell which site it was for nor cut the hostname,
/// and the second packet carried the name to the inspector untouched.
/// </para>
/// <para>
/// The first packet is held only when it is a ClientHello that stops before its hostname,
/// and only until the rest arrives. Windows sends the two back to back, so that is
/// microseconds; if the rest never shows up, the timer lets the first one go.
/// </para>
/// <para>
/// Callers must hand packets over in the order the driver gave them.
/// </para>
/// </remarks>
internal sealed class HandshakeAssembler(Action<HeldPacket> release) : IDisposable
{
    /// <summary>The longest second half the kernel filter lets through.</summary>
    public const int MaxContinuation = 1199;

    /// <summary>How long a first half waits for the rest before it is sent on its own.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMilliseconds(20);

    /// <summary>More than this many at once is not a browser; new ones are not held.</summary>
    internal const int MaxHeld = 256;

    private readonly Lock _gate = new();
    private readonly Dictionary<FlowKey, Entry> _held = [];

    internal int HeldCount
    {
        get
        {
            lock (_gate)
            {
                return _held.Count;
            }
        }
    }

    /// <summary>True for a ClientHello whose hostname is in a packet still to come.</summary>
    public static bool IsIncomplete(in TcpIpPacket parsed, ReadOnlySpan<byte> packet)
    {
        if (!parsed.IsValid || parsed.DestinationPort != 443)
        {
            return false;
        }

        var payload = packet.Slice(parsed.PayloadOffset, parsed.PayloadLength);
        if (!TlsClientHello.TryParse(payload, out var hello) || hello.HasServerName)
        {
            return false;
        }

        // Longer than the filter can deliver would only be waited for in vain.
        return hello.RecordLength - payload.Length is > 0 and <= MaxContinuation;
    }

    /// <summary>Keeps a copy of a first half. False when there is no room and it should go out now.</summary>
    public bool TryHold(in TcpIpPacket parsed, ReadOnlySpan<byte> packet, in WinDivertAddress address)
    {
        var key = FlowKey.Of(parsed, packet);
        var entry = new Entry(
            new HeldPacket(packet[..parsed.TotalLength].ToArray(), address),
            unchecked(parsed.SequenceNumber + (uint)parsed.PayloadLength));

        lock (_gate)
        {
            if (_held.Count >= MaxHeld || !_held.TryAdd(key, entry))
            {
                return false;
            }

            entry.Timer = new Timer(_ => Expire(key, entry), null, MaxWait, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    /// <summary>
    /// Returns the first half this packet continues, or null when it continues nothing.
    /// </summary>
    public HeldPacket? TakeFirstHalf(in TcpIpPacket parsed, ReadOnlySpan<byte> packet)
    {
        if (!parsed.IsValid || parsed.DestinationPort != 443)
        {
            return null;
        }

        lock (_gate)
        {
            if (_held.Count == 0)
            {
                return null;
            }

            var key = FlowKey.Of(parsed, packet);
            if (!_held.TryGetValue(key, out var entry) || entry.NextSequence != parsed.SequenceNumber)
            {
                return null;
            }

            _held.Remove(key);
            entry.Timer?.Dispose();
            return entry.Packet;
        }
    }

    /// <summary>
    /// The two halves as one oversized packet: the first one's headers over both payloads.
    /// </summary>
    /// <remarks>Never sent as it is - the planner cuts it back to packets that fit the line.</remarks>
    public static byte[] Join(HeldPacket first, in TcpIpPacket second, ReadOnlySpan<byte> secondPacket)
    {
        var rest = secondPacket.Slice(second.PayloadOffset, second.PayloadLength);
        var joined = new byte[first.Bytes.Length + rest.Length];
        first.Bytes.CopyTo(joined, 0);
        rest.CopyTo(joined.AsSpan(first.Bytes.Length));

        var parsed = TcpIpPacket.Parse(first.Bytes);
        TcpIpPacket.SetTotalLength(joined, parsed.IsIPv6, joined.Length);
        TcpIpPacket.SetFlags(joined, parsed.TcpHeaderOffset, parsed.Flags | second.Flags);
        return joined;
    }

    /// <summary>Lets go of everything still waiting.</summary>
    public void ReleaseAll()
    {
        Entry[] entries;
        lock (_gate)
        {
            entries = [.. _held.Values];
            _held.Clear();
        }

        foreach (var entry in entries)
        {
            entry.Timer?.Dispose();
            release(entry.Packet);
        }
    }

    public void Dispose() => ReleaseAll();

    private void Expire(FlowKey key, Entry entry)
    {
        lock (_gate)
        {
            // Whoever takes it out of the table owns it, so it is never sent twice.
            if (!_held.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            {
                return;
            }

            _held.Remove(key);
            entry.Timer?.Dispose();
        }

        release(entry.Packet);
    }

    private sealed class Entry(HeldPacket packet, uint nextSequence)
    {
        public HeldPacket Packet { get; } = packet;

        public uint NextSequence { get; } = nextSequence;

        public Timer? Timer;
    }

    private readonly record struct FlowKey(UInt128 Remote, ushort LocalPort, ushort RemotePort)
    {
        public static FlowKey Of(in TcpIpPacket parsed, ReadOnlySpan<byte> packet) => new(
            parsed.IsIPv6
                ? BinaryPrimitives.ReadUInt128BigEndian(packet[24..])
                : BinaryPrimitives.ReadUInt32BigEndian(packet[16..]),
            parsed.SourcePort,
            parsed.DestinationPort);
    }
}

using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;

namespace DpiBypass.Core.Engine;

/// <summary>Fills in the checksums of a finished packet. False when that was not possible.</summary>
internal delegate bool ChecksumWriter(Span<byte> packet, ref WinDivertAddress address);

/// <summary>What became of one plan.</summary>
/// <param name="Sent">Packets that left, decoys included.</param>
/// <param name="Decoys">How many of those were decoys.</param>
/// <param name="RealSent">How many carried the application's own bytes.</param>
/// <param name="RealRequired">How many had to.</param>
/// <param name="Errors">Packets the driver refused.</param>
internal readonly record struct SendOutcome(int Sent, int Decoys, int RealSent, int RealRequired, int Errors)
{
    /// <summary>Nothing of the original is on the wire, so it can still be sent as it was.</summary>
    public bool NothingSent => RealSent == 0;

    public bool Complete => RealSent == RealRequired;
}

/// <summary>
/// Turns a <see cref="DesyncPlan"/> into packets: the original's headers over each
/// segment's bytes, with the fields the plan asks for.
/// </summary>
/// <remarks>
/// Kept apart from the engine, and given the driver as two delegates, so that what goes on
/// the wire can be checked against a model of the server and of the inspector.
/// </remarks>
internal static class HandshakeSender
{
    public static SendOutcome Send(
        DesyncPlan plan,
        in TcpIpPacket parsed,
        ReadOnlySpan<byte> original,
        byte[] scratch,
        in WinDivertAddress address,
        PacketSender send,
        ChecksumWriter writeChecksums)
    {
        var headers = original[..parsed.PayloadOffset];
        int sent = 0, decoys = 0, realSent = 0, realRequired = 0, errors = 0;

        foreach (var segment in plan.Segments)
        {
            if (!segment.IsDecoy && segment.Length > 0)
            {
                realRequired++;
            }
        }

        foreach (var segment in plan.Segments)
        {
            var payload = segment.FakePayload is not null
                ? segment.FakePayload.AsSpan()
                : plan.Payload.AsSpan(segment.Offset, segment.Length);

            // Too long should not happen for a handshake, but never build past the buffer.
            if (payload.Length == 0 || headers.Length + payload.Length > scratch.Length)
            {
                continue;
            }

            var packet = scratch.AsSpan(0, headers.Length + payload.Length);
            headers.CopyTo(packet);
            payload.CopyTo(packet[headers.Length..]);
            WriteHeaders(packet, segment, parsed, payload.Length, address.Impostor);

            var outgoing = address;
            if (!writeChecksums(packet, ref outgoing))
            {
                errors++;
                break;
            }

            if (segment.CorruptChecksum)
            {
                // After the helper has done its work: the inspector usually accepts the
                // segment, the server's stack always discards it.
                TcpIpPacket.SetChecksum(packet, parsed.TcpHeaderOffset, 0xBAD1);
            }

            if (send(packet, ref outgoing, out _))
            {
                sent++;
                if (segment.IsDecoy)
                {
                    decoys++;
                }
                else
                {
                    realSent++;
                }
            }
            else
            {
                errors++;
                if (!segment.IsDecoy)
                {
                    break;
                }
            }
        }

        return new SendOutcome(sent, decoys, realSent, realRequired, errors);
    }

    private static void WriteHeaders(
        Span<byte> packet,
        DesyncSegment segment,
        in TcpIpPacket parsed,
        int payloadLength,
        bool impostor)
    {
        TcpIpPacket.SetTotalLength(packet, parsed.IsIPv6, packet.Length);
        TcpIpPacket.SetIdentification(packet, parsed.IsIPv6, (ushort)Random.Shared.Next(1, ushort.MaxValue));

        var sequence = unchecked(parsed.SequenceNumber + segment.SequenceOffset + (uint)segment.SequenceSkew);
        TcpIpPacket.SetSequenceNumber(packet, parsed.TcpHeaderOffset, sequence);

        TcpIpPacket.SetFlags(
            packet,
            parsed.TcpHeaderOffset,
            segment.Urgent ? parsed.Flags | TcpFlags.Urg : parsed.Flags & ~TcpFlags.Urg);
        TcpIpPacket.SetUrgentPointer(packet, parsed.TcpHeaderOffset, segment.Urgent ? (ushort)payloadLength : (ushort)0);

        TcpIpPacket.SetTimeToLive(
            packet,
            parsed.IsIPv6,
            segment.TimeToLive is { } ttl ? BypassEngine.DecoyTimeToLive(ttl, impostor) : parsed.TimeToLive);

        // Zeroed so the helper recomputes rather than adjusts.
        TcpIpPacket.SetChecksum(packet, parsed.TcpHeaderOffset, 0);
    }
}

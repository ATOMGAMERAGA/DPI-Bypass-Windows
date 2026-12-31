using System.Buffers.Binary;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;

namespace DpiBypass.Core.Dns;

/// <summary>
/// Answers the machine's name lookups on their way out, without changing any setting.
/// </summary>
/// <remarks>
/// <para>
/// The other way to encrypt every lookup is to point Windows at a listener of our own,
/// which has to be undone afterwards whatever happens. Here the driver hands over each
/// question before it leaves, and the answer is put back as if the server it was meant for
/// had sent it. When the process ends, however it ends, Windows closes the handle and the
/// questions go where they always went.
/// </para>
/// <para>
/// Only UDP: a client asks again over TCP when an answer did not fit, and that rare
/// question goes to the network's own server as it would without the app.
/// </para>
/// </remarks>
public sealed class DnsDivert : IDisposable
{
    internal const string Filter = "outbound and !loopback and !impostor and udp.DstPort == 53";

    /// <summary>One from every other filter of the app, so that none depends on the order of opening.</summary>
    private const short Priority = 1002;
    private const int UdpHeaderLength = 8;
    private const int MaxConcurrentQueries = 256;

    private readonly Func<byte[], CancellationToken, Task<byte[]?>> _resolve;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _capacity = new(MaxConcurrentQueries, MaxConcurrentQueries);
    private WinDivertHandle? _handle;
    private Thread? _reader;

    public DnsDivert(Func<byte[], CancellationToken, Task<byte[]?>> resolve, Action<string>? log = null)
    {
        _resolve = resolve;
        _log = log;
    }

    /// <summary>Questions are being taken. False once the reader has ended for any reason.</summary>
    public bool IsRunning => _reader is { IsAlive: true } && _handle is { IsOpen: true, IsShutdown: false };

    /// <exception cref="WinDivertException">The driver could not be opened.</exception>
    public void Start()
    {
        var handle = WinDivertHandle.Open(Filter, WinDivertLayer.Network, Priority, WinDivertFlags.None);
        _handle = handle;
        _reader = new Thread(() => Read(handle)) { IsBackground = true, Name = "dns-divert" };
        _reader.Start();
        _log?.Invoke("DNS questions are answered through the network driver; no Windows setting was changed.");
    }

    private void Read(WinDivertHandle handle)
    {
        var buffer = new byte[WinDivertMtu];
        try
        {
            while (true)
            {
                var address = default(WinDivertAddress);
                if (!handle.Receive(buffer, out var length, ref address)) return;
                if (length == 0) continue;

                var packet = buffer.AsSpan(0, length);
                if (!TryReadQuestion(packet, out var question, out var sourcePort) || OwnQuestions.Contains(sourcePort))
                {
                    handle.Send(packet, ref address);
                    continue;
                }

                // A burst past this is dropped rather than let through: the client asks again
                // in a second, and the network's server may give a forged answer.
                if (!_capacity.Wait(0)) continue;
                var copy = packet.ToArray();
                _ = Task.Run(() => AnswerAsync(handle, copy, question, address));
            }
        }
        catch (Exception exception)
        {
            _log?.Invoke($"The DNS filter ended: {exception.Message}");
        }
        finally
        {
            // Open and unread it would swallow every question on the machine.
            handle.Dispose();
        }
    }

    private async Task AnswerAsync(WinDivertHandle handle, byte[] packet, byte[] question, WinDivertAddress address)
    {
        try
        {
            var answer = await _resolve(question, _stopping.Token).ConfigureAwait(false);
            if (answer is null)
            {
                handle.Send(packet, ref address);
                return;
            }

            if (answer.Length > DnsMessage.GetClientUdpPayloadSize(question)) answer = DnsMessage.BuildTruncatedResponse(answer);

            var reply = BuildReply(packet, answer);
            address.Outbound = false;
            WinDivertHandle.CalculateChecksums(reply, ref address);
            handle.Send(reply, ref address);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _log?.Invoke($"A DNS question could not be answered: {exception.Message}");
        }
        finally
        {
            _capacity.Release();
        }
    }

    internal static bool TryReadQuestion(ReadOnlySpan<byte> packet, out byte[] question, out ushort sourcePort)
    {
        question = [];
        sourcePort = 0;
        if (!TcpIpPacket.TryLocateTransport(packet, TcpIpPacket.ProtocolUdp, out _, out var udp, out var usable)
            || usable < udp + UdpHeaderLength + DnsMessage.HeaderLength
            || BinaryPrimitives.ReadUInt16BigEndian(packet[(udp + 2)..]) != 53)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(packet[(udp + 4)..]);
        if (length < UdpHeaderLength + DnsMessage.HeaderLength || udp + length > usable) return false;

        sourcePort = BinaryPrimitives.ReadUInt16BigEndian(packet[udp..]);
        question = packet[(udp + UdpHeaderLength)..(udp + length)].ToArray();
        return true;
    }

    /// <summary>The answer as the asked server would have sent it. The checksums are left at nought.</summary>
    internal static byte[] BuildReply(ReadOnlySpan<byte> question, ReadOnlySpan<byte> answer)
    {
        TcpIpPacket.TryLocateTransport(question, TcpIpPacket.ProtocolUdp, out var isIPv6, out var udp, out _);
        var header = isIPv6 ? 40 : 20;
        var reply = new byte[header + UdpHeaderLength + answer.Length];

        if (isIPv6)
        {
            reply[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4), (ushort)(UdpHeaderLength + answer.Length));
            reply[6] = TcpIpPacket.ProtocolUdp;
            reply[7] = 64;
            question[24..40].CopyTo(reply.AsSpan(8));
            question[8..24].CopyTo(reply.AsSpan(24));
        }
        else
        {
            reply[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), (ushort)reply.Length);
            reply[8] = 64;
            reply[9] = TcpIpPacket.ProtocolUdp;
            question[16..20].CopyTo(reply.AsSpan(12));
            question[12..16].CopyTo(reply.AsSpan(16));
        }

        question[(udp + 2)..(udp + 4)].CopyTo(reply.AsSpan(header));
        question[udp..(udp + 2)].CopyTo(reply.AsSpan(header + 2));
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(header + 4), (ushort)(UdpHeaderLength + answer.Length));
        answer.CopyTo(reply.AsSpan(header + UdpHeaderLength));
        return reply;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _handle?.Dispose();
        _reader?.Join(TimeSpan.FromSeconds(3));
    }

    /// <summary>More than any packet of a line, and what the driver may hand over at once.</summary>
    private const int WinDivertMtu = 65575;

    /// <summary>
    /// Ports this process is asking the network's own server from, when no encrypted one can
    /// be reached. Taking those would have the last resort wait for itself.
    /// </summary>
    internal static class OwnQuestions
    {
        private static readonly byte[] Ports = new byte[65536];

        public static bool Contains(ushort port) => Volatile.Read(ref Ports[port]) != 0;

        public static void Add(int port) => Volatile.Write(ref Ports[port], 1);

        public static void Remove(int port) => Volatile.Write(ref Ports[port], 0);
    }
}

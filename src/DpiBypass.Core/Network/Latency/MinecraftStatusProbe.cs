using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DpiBypass.Core.Network;

/// <summary>
/// Measures a Minecraft Java server's real application round trip.
/// </summary>
/// <remarks>
/// <para>
/// The Java edition's Server List Ping exchange ends with a Ping packet (0x01) carrying
/// an arbitrary payload, which the server echoes back unchanged as Pong. That is a real
/// application-level round trip through the server's own network thread - the same number
/// the game's own multiplayer list shows - rather than a TCP handshake time or an ICMP
/// echo to the same address.
/// </para>
/// <para>
/// Deliberately not generalised. Every game has a different handshake, most are
/// undocumented, and inventing one would produce a number that looks like a ping and is
/// not one. This is implemented because the exchange is public, stable and cheap; other
/// protocols stay honest route references until someone can do the same for them.
/// </para>
/// <para>
/// The game's own servers, and the proxies in front of them, hang up after a single
/// Ping/Pong pair. So a connection is asked again only while its server allows it, and a
/// server that hung up is asked over a new one each time - never faster than the pacing,
/// and much slower as soon as it turns a connection away, because proxies count them.
/// </para>
/// </remarks>
public static class MinecraftStatusProbe
{
    /// <summary>The Java edition's default port.</summary>
    public const int DefaultPort = 25565;

    /// <summary>Protocol version sent in the handshake: -1 means "just asking".</summary>
    private const int UnknownProtocolVersion = -1;

    private const int StatusState = 1;
    private const int MaximumPacketBytes = 64 * 1024;

    /// <summary>The round trips a series measured, and how many were attempted.</summary>
    public sealed record Series(IReadOnlyList<double> Samples, int Attempts, string? Failure);

    /// <summary>The most connections one series may open, warm-up included.</summary>
    internal const int MaximumConnections = 26;

    /// <summary>How often a server may turn a series away before it is left alone.</summary>
    private const int MaximumRefusals = 3;

    /// <summary>A status answer is written by the server's own thread and may be asked of another server first.</summary>
    private const int MinimumStatusTimeoutMs = 3000;

    /// <summary>Times <paramref name="count"/> Ping/Pong pairs.</summary>
    public static async Task<Series> MeasureAsync(
        IPAddress address,
        int port,
        string host,
        int count,
        int warmup,
        TimeSpan pacing,
        int timeoutMilliseconds,
        CancellationToken cancellationToken,
        TimeSpan? pauseWhenRefused = null)
    {
        ArgumentNullException.ThrowIfNull(address);

        var pause = pauseWhenRefused ?? TimeSpan.FromSeconds(1.5);
        var total = Math.Max(1, count) + Math.Max(0, warmup);
        var samples = new List<double>(total);
        var asked = 0;
        var opened = 0;
        var refusals = 0;
        var hangsUp = false;
        string? failure = null;
        TcpClient? client = null;

        try
        {
            while (asked < total)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var reused = client is not null;
                if (client is null)
                {
                    if (opened >= MaximumConnections)
                    {
                        break;
                    }

                    opened++;
                    (client, var problem) = await OpenAsync(address, port, host, timeoutMilliseconds, cancellationToken)
                        .ConfigureAwait(false);

                    if (client is null)
                    {
                        // Nothing was asked, so nothing was lost: a proxy that thinks we
                        // are in a hurry says nothing about the line.
                        failure = problem;
                        if (++refusals >= MaximumRefusals)
                        {
                            break;
                        }

                        pacing = pacing > pause ? pacing : pause;
                        await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                var elapsed = await PingAsync(client.GetStream(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);

                if (elapsed is null)
                {
                    client.Dispose();
                    client = null;

                    if (reused && !hangsUp)
                    {
                        // It had already hung up. The question was never heard, so it is
                        // asked again rather than counted as lost.
                        hangsUp = true;
                        continue;
                    }
                }

                if (++asked > warmup && elapsed is { } value)
                {
                    samples.Add(value);
                }

                if (hangsUp)
                {
                    client?.Dispose();
                    client = null;
                }

                if (asked < total && pacing > TimeSpan.Zero)
                {
                    await Task.Delay(pacing, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            client?.Dispose();
        }

        // A server that was never reached at all was asked, and did not answer.
        var attempts = asked > warmup ? asked - warmup : Math.Max(1, count);
        return new Series(samples, attempts, samples.Count > 0 ? null : failure ?? "Sunucu ölçüm sorusuna yanıt vermedi.");
    }

    /// <summary>One connection, up to where the server waits for a Ping.</summary>
    private static async Task<(TcpClient? Client, string? Problem)> OpenAsync(
        IPAddress address,
        int port,
        string host,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var client = new TcpClient(address.AddressFamily) { NoDelay = true };
        var keep = false;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeoutMilliseconds);
            await client.ConnectAsync(address, port, deadline.Token).ConfigureAwait(false);

            var stream = client.GetStream();
            await SendAsync(stream, BuildHandshake(host, port), cancellationToken).ConfigureAwait(false);
            await SendAsync(stream, BuildPacket(0x00, []), cancellationToken).ConfigureAwait(false);

            // The status response is read and discarded: its content is the server's MOTD
            // and player list, none of which this measurement is about.
            keep = await ReadPacketAsync(stream, Math.Max(timeoutMilliseconds, MinimumStatusTimeoutMs), cancellationToken)
                .ConfigureAwait(false) is not null;
            return keep ? (client, null) : (null, "Sunucu durum sorusuna yanıt vermedi.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException)
        {
            return (null, "Sunucuya bağlanılamadı.");
        }
        finally
        {
            if (!keep)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>One round trip in milliseconds, or null when our own payload did not come back.</summary>
    private static async Task<double?> PingAsync(Stream stream, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, Stopwatch.GetTimestamp());

        try
        {
            var started = Stopwatch.GetTimestamp();
            await SendAsync(stream, BuildPacket(0x01, payload), cancellationToken).ConfigureAwait(false);
            var pong = await ReadPacketAsync(stream, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            return pong is { Length: >= 9 } && pong[0] == 0x01 && pong.AsSpan(1, 8).SequenceEqual(payload) ? elapsed : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Handshake packet: protocol version, host, port, next state.</summary>
    internal static byte[] BuildHandshake(string host, int port)
    {
        var body = new List<byte>(64);
        WriteVarInt(body, UnknownProtocolVersion);
        WriteString(body, host);
        body.Add((byte)(port >> 8));
        body.Add((byte)(port & 0xFF));
        WriteVarInt(body, StatusState);

        return BuildPacket(0x00, [.. body]);
    }

    /// <summary>Length-prefixed packet: VarInt length, VarInt id, then the body.</summary>
    internal static byte[] BuildPacket(int packetId, ReadOnlySpan<byte> body)
    {
        var inner = new List<byte>(body.Length + 8);
        WriteVarInt(inner, packetId);
        inner.AddRange(body);

        var packet = new List<byte>(inner.Count + 5);
        WriteVarInt(packet, inner.Count);
        packet.AddRange(inner);

        return [.. packet];
    }

    internal static void WriteVarInt(List<byte> target, int value)
    {
        var unsigned = unchecked((uint)value);

        while (true)
        {
            if ((unsigned & ~0x7Fu) == 0)
            {
                target.Add((byte)unsigned);
                return;
            }

            target.Add((byte)((unsigned & 0x7F) | 0x80));
            unsigned >>= 7;
        }
    }

    private static void WriteString(List<byte> target, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(target, bytes.Length);
        target.AddRange(bytes);
    }

    private static async Task SendAsync(Stream stream, byte[] packet, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one length-prefixed packet, or null when the deadline passes.</summary>
    private static async Task<byte[]?> ReadPacketAsync(
        Stream stream,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(timeoutMilliseconds));

        try
        {
            var length = await ReadVarIntAsync(stream, deadline.Token).ConfigureAwait(false);
            if (length is <= 0 or > MaximumPacketBytes)
            {
                return null;
            }

            var buffer = new byte[length];
            await stream.ReadExactlyAsync(buffer, deadline.Token).ConfigureAwait(false);
            return buffer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken cancellationToken)
    {
        var result = 0;
        var buffer = new byte[1];

        for (var shift = 0; shift < 35; shift += 7)
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            result |= (buffer[0] & 0x7F) << shift;

            if ((buffer[0] & 0x80) == 0)
            {
                return result;
            }
        }

        throw new InvalidDataException("VarInt beş bayttan uzun olamaz.");
    }
}

using System.Net;
using System.Net.Sockets;
using DpiBypass.Core.Network;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>The status exchange against servers that behave the way real ones do.</summary>
public sealed class MinecraftStatusProbeTests
{
    /// <summary>
    /// The game's own server hangs up after one Pong. A series that expects a second one
    /// from the same connection measures nothing at all.
    /// </summary>
    [Fact]
    public async Task AServerThatHangsUpAfterOnePongIsStillMeasured()
    {
        await using var server = new Server(pongsPerConnection: 1);
        var series = await Measure(server, count: 6, warmup: 1);

        Assert.Equal(6, series.Samples.Count);
        Assert.Equal(6, series.Attempts);
        Assert.Null(series.Failure);
        Assert.InRange(server.Connections, 7, 9);
    }

    [Fact]
    public async Task AServerThatStaysOnTheLineIsAskedOverOneConnection()
    {
        await using var server = new Server(pongsPerConnection: int.MaxValue);
        var series = await Measure(server, count: 6, warmup: 1);

        Assert.Equal(6, series.Samples.Count);
        Assert.Equal(1, server.Connections);
    }

    /// <summary>A proxy that turns quick callers away has not lost anybody's packets.</summary>
    [Fact]
    public async Task BeingTurnedAwayIsNotCountedAsLoss()
    {
        await using var server = new Server(pongsPerConnection: 1, accepts: 4);
        var series = await Measure(server, count: 8, warmup: 0);

        Assert.InRange(series.Samples.Count, 2, 4);
        Assert.Equal(series.Samples.Count, series.Attempts);
    }

    [Fact]
    public async Task NobodyThereIsAFailureWithoutSamples()
    {
        int port;
        await using (var gone = new Server(1)) port = gone.Port;
        var series = await MinecraftStatusProbe.MeasureAsync(
            IPAddress.Loopback, port, "x", 4, 1, TimeSpan.Zero, 500, CancellationToken.None, TimeSpan.FromMilliseconds(5));

        Assert.Empty(series.Samples);
        Assert.Equal(4, series.Attempts);
        Assert.Equal("Sunucuya bağlanılamadı.", series.Failure);
    }

    private static Task<MinecraftStatusProbe.Series> Measure(Server server, int count, int warmup)
        => MinecraftStatusProbe.MeasureAsync(IPAddress.Loopback, server.Port, "play.example.test", count, warmup,
            TimeSpan.FromMilliseconds(5), 2000, CancellationToken.None, TimeSpan.FromMilliseconds(20));

    private sealed class Server : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly int _pongs;
        private readonly int _accepts;
        private readonly Task _loop;
        private int _connections;

        public Server(int pongsPerConnection, int accepts = int.MaxValue)
        {
            (_pongs, _accepts) = (pongsPerConnection, accepts);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }
        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    if (Interlocked.Increment(ref _connections) > _accepts) { client.Dispose(); continue; }
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    await ReadAsync(stream); // handshake
                    await ReadAsync(stream); // status request
                    await stream.WriteAsync(MinecraftStatusProbe.BuildPacket(0x00, "\u0002{}"u8.ToArray()));
                    for (var index = 0; index < _pongs; index++)
                    {
                        var ping = await ReadAsync(stream);
                        await stream.WriteAsync(MinecraftStatusProbe.BuildPacket(0x01, ping.AsSpan(1)));
                    }
                }
                catch (Exception) { }
            }
        }

        private static async Task<byte[]> ReadAsync(NetworkStream stream)
        {
            var length = new byte[1]; // every packet of these is shorter than 128 bytes
            await stream.ReadExactlyAsync(length);
            var body = new byte[length[0]];
            await stream.ReadExactlyAsync(body);
            return body;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _loop;
        }
    }
}

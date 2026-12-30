using System.Diagnostics;
using System.Net;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using DpiBypass.Core.Network.SmartQueue;
using Xunit;
using Xunit.Abstractions;

namespace DpiBypass.Tests;

/// <summary>Tests that load the driver, one at a time and with nothing beside them.</summary>
[CollectionDefinition("driver", DisableParallelization = true)]
public sealed class DriverCollection;

/// <summary>
/// The smart queue as it ships, on Windows' own TCP stack and a real transfer.
/// </summary>
/// <remarks>
/// The build machine's line is far too fast to fill, so a slow modem is put in front of
/// it: a second pair of handles that lets packets through at a home line's speed from one
/// long queue. What is compared is the round trip measured while the same transfer runs,
/// first without the smart queue and then with it.
/// </remarks>
[Collection("driver")]
public sealed class SmartQueueDriverTests(ITestOutputHelper output)
{
    private const string Server = "https://speed.cloudflare.com";

    [Theory]
    [InlineData("download", 20, 5)]
    [InlineData("upload", 20, 5)]
    [InlineData("download", 200, 50)]
    [InlineData("download", 200, 50, true)]
    public async Task ATransferNoLongerDelaysEverythingElse(string direction, int downMbps, int upMbps, bool changing = false)
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var network = NetworkFingerprint.Capture();
        using var modemIn = new SlowModem($"inbound and !loopback and ifIdx == {network.InterfaceIndex} and "
            + "(icmp or (udp and udp.SrcPort == 53) or (tcp and tcp.SrcPort == 443))", 2000, downMbps * 1e6, downMbps > 100 ? 120 : 250, changing);
        using var modemOut = new SlowModem($"outbound and !loopback and ifIdx == {network.InterfaceIndex} and "
            + "(icmp or (udp and udp.DstPort == 53) or (tcp and tcp.DstPort == 443))", 100, upMbps * 1e6, 400);

        // The first one also finds out who answers, which takes a while where pings do not.
        var probe = new LineProbe();
        await probe.MeasureAsync(default);
        var quiet = await Measure(probe, 2);
        if (quiet.Count < 5)
        {
            output.WriteLine($"queue: {direction}: nothing on the internet answers from here, not measured");
            return;
        }

        var log = new List<string>();
        await using var queue = new SmartQueue(line => { lock (log) log.Add(line); });
        var clock = Stopwatch.StartNew();
        queue.Changed += () =>
        {
            if (queue.View is { State: SmartQueueState.Working } seen)
            {
                lock (log) log.Add($"{clock.Elapsed.TotalSeconds:F0} s: ping {seen.NowMs:F0} ms, held to {seen.DownloadLimitMbps:F1}/{seen.UploadLimitMbps:F1} Mbit/s");
            }
        };
        queue.Adopt(network);
        queue.Start();
        await Task.Delay(6000);
        queue.Suspended = true;

        using var stop = new CancellationTokenSource();
        var carried = new long[1];
        // The first server soon refuses anyone who takes as much as a fast line carries.
        var source = direction == "upload" ? null
            : downMbps > 100 ? await SpeedDriverTests.Source.Value : new Uri($"{Server}/__down?bytes=50000000");
        // On a fast line a few connections with a server next door do not add up to a queue.
        var transfers = Enumerable.Range(0, downMbps > 100 ? 32 : 6).Select(_ => Task.Run(() => Transfer(source, carried, stop.Token))).ToArray();
        await Task.Delay(4000);
        // One whole round of the changing line's speeds, as any other piece of it carries more or less.
        var (before, speedBefore) = await MeasureWithSpeed(probe, carried, changing ? 10.4 : 6);

        queue.Suspended = false;
        await Task.Delay(6000);
        var (after, speedAfter) = await MeasureWithSpeed(probe, carried, changing ? 10.4 : 12);
        var view = queue.View;
        var kept = speedAfter / speedBefore;
        var enough = changing ? 0.8 : 0.9;
        if (downMbps > 100 && kept < enough)
        {
            // The servers have moments in which they send less. What the queue costs, it costs again.
            queue.Suspended = true;
            await Task.Delay(4000);
            var (_, again) = await MeasureWithSpeed(probe, carried, 10.4);
            queue.Suspended = false;
            await Task.Delay(6000);
            var (_, with) = await MeasureWithSpeed(probe, carried, 10.4);
            output.WriteLine($"queue: {direction}: speed {speedBefore:F1} and {speedAfter:F1} Mbit/s, once more {again:F1} without, {with:F1} with");
            kept = with / again;
        }

        await queue.StopAsync();
        await Task.Delay(1000);
        await stop.CancelAsync();
        await Task.WhenAll(transfers);

        output.WriteLine($"queue: {direction} at {downMbps}/{upMbps}{(changing ? ", changing" : "")}: ping quiet {At(quiet, 0.5):F0} ms; during the transfer {At(before, 0.5):F0} ms "
            + $"(worst twentieth {At(before, 0.95):F0}) without, {At(after, 0.5):F0} ms ({At(after, 0.95):F0}) with; "
            + $"speed {speedBefore:F1} Mbit/s without, {speedAfter:F1} with");
        output.WriteLine($"queue: {direction}: {view}");
        output.WriteLine($"queue: {direction}: modem dropped {modemIn.Dropped}/{modemOut.Dropped}, largest packet {modemIn.Largest}/{modemOut.Largest}");
        lock (log)
        {
            log.ForEach(line => output.WriteLine($"queue: {direction}: {line}"));
        }

        if (downMbps > 100 && speedBefore > downMbps * 0.5)
        {
            // On a fast line, and above all on one that is never the same, speed comes first.
            Assert.True(kept > enough, "too much speed was given up on a fast line");
        }

        if (changing || At(before, 0.5) < At(quiet, 0.5) + 25)
        {
            output.WriteLine($"queue: {direction}: the transfer did not fill the line, nothing to judge");
            return;
        }

        Assert.NotEmpty(after);
        // The servers next door fill a fast line with a short queue only, of which there is less to take.
        Assert.True(At(after, 0.5) - At(quiet, 0.5) < (At(before, 0.5) - At(quiet, 0.5)) * (downMbps > 100 ? 0.8 : 1 / 3.0), "the delay is still there");
        Assert.True(speedAfter > speedBefore * 0.6, "too much speed was given up for it");
        Assert.Equal(SmartQueueState.Working, view.State);
        Assert.NotNull(view.SavedMs);
    }

    private static double At(List<double> samples, double share)
        => samples.Count == 0 ? double.NaN : samples.Order().ElementAt((int)((samples.Count - 1) * share));

    private static async Task<List<double>> Measure(LineProbe probe, double seconds)
    {
        var samples = new List<double>();
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds;)
        {
            if (await probe.MeasureAsync(default) is { } trip) samples.Add(trip);
            await Task.Delay(100);
        }

        return samples;
    }

    private static async Task<(List<double> Samples, double Mbps)> MeasureWithSpeed(LineProbe probe, long[] carried, double seconds)
    {
        var (from, clock) = (Interlocked.Read(ref carried[0]), Stopwatch.StartNew());
        var samples = await Measure(probe, seconds);
        return (samples, (Interlocked.Read(ref carried[0]) - from) * 8 / clock.Elapsed.TotalSeconds / 1e6);
    }

    private static async Task Transfer(Uri? source, long[] carried, CancellationToken stop)
    {
        using var client = new HttpClient(new SocketsHttpHandler()) { DefaultRequestVersion = HttpVersion.Version11 };
        var buffer = new byte[64 * 1024];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (source is null)
                {
                    using var content = new Endless(20_000_000, carried);
                    using var done = await client.PostAsync($"{Server}/__up", content, stop);
                }
                else
                {
                    await using var body = await client.GetStreamAsync(source, stop);
                    while (await body.ReadAsync(buffer, stop) is > 0 and var read)
                    {
                        Interlocked.Add(ref carried[0], read);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                await Task.Delay(200, CancellationToken.None);
            }
        }
    }

    private sealed class Endless(int length, long[] carried) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[8 * 1024];
            for (var sent = 0; sent < length; sent += chunk.Length)
            {
                await stream.WriteAsync(chunk);
                Interlocked.Add(ref carried[0], chunk.Length);
            }
        }

        protected override bool TryComputeLength(out long total)
        {
            total = (length + 8191) / 8192 * 8192L;
            return true;
        }
    }

    /// <summary>One queue, first come first served, emptied at a fixed speed.</summary>
    private sealed class SlowModem : IDisposable
    {
        private readonly WinDivertHandle _handle;
        private readonly Queue<(byte[] Bytes, WinDivertAddress Address)> _waiting = new();
        private readonly Thread _taking, _sending;
        private int _bytes;
        private volatile bool _ended;

        public int Largest { get; private set; }
        public int Dropped { get; private set; }

        public SlowModem(string filter, short priority, double bitsPerSecond, int queueMs, bool changing = false)
        {
            _handle = WinDivertHandle.Open(filter, WinDivertLayer.Network, priority, WinDivertFlags.None);
            _handle.SetParam(WinDivertParam.QueueLength, 16384);
            _handle.SetParam(WinDivertParam.QueueSize, 32 * 1024 * 1024);
            var room = (int)(bitsPerSecond / 8 * queueMs / 1000);
            _taking = new Thread(() => Take(room)) { IsBackground = true };
            _sending = new Thread(() => Send(bitsPerSecond / 8 / Stopwatch.Frequency, changing)) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            _taking.Start();
            _sending.Start();
        }

        private void Take(int room)
        {
            var buffer = new byte[65535];
            var address = default(WinDivertAddress);
            while (_handle.Receive(buffer, out var length, ref address))
            {
                lock (_waiting)
                {
                    Largest = Math.Max(Largest, length);
                    if (length == 0 || _bytes + length > room)
                    {
                        Dropped++;
                        continue;
                    }

                    _bytes += length;
                    _waiting.Enqueue((buffer.AsSpan(0, length).ToArray(), address));
                }
            }

            _ended = true;
        }

        /// <summary>The speeds a changing line has one after another, 1.3 seconds each.</summary>
        private static readonly double[] Speeds = [1, 0.5, 1.2, 0.7, 0.9, 0.4, 1.1, 0.8];

        private void Send(double usually, bool changing)
        {
            double free = Stopwatch.GetTimestamp();
            while (!_ended)
            {
                (byte[] Bytes, WinDivertAddress Address) next;
                lock (_waiting)
                {
                    if (!_waiting.TryPeek(out next)) next = default;
                }

                double now = Stopwatch.GetTimestamp();
                if (next.Bytes is null || free > now)
                {
                    Thread.Sleep(0);
                    continue;
                }

                var bytesPerTick = !changing ? usually : usually * Speeds[(int)(now / Stopwatch.Frequency / 1.3) % Speeds.Length];
                free = Math.Max(free, now - Stopwatch.Frequency / 200) + next.Bytes.Length / bytesPerTick;
                lock (_waiting)
                {
                    _waiting.Dequeue();
                    _bytes -= next.Bytes.Length;
                }

                _handle.Send(next.Bytes, ref next.Address);
            }
        }

        public void Dispose()
        {
            _handle.Shutdown();
            _taking.Join(2000);
            _sending.Join(2000);
            _handle.Dispose();
        }
    }
}

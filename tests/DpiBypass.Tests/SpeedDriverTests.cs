using System.Diagnostics;
using System.Net;
using DpiBypass.Core.Diagnostics;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using Xunit;
using Xunit.Abstractions;

namespace DpiBypass.Tests;

/// <summary>What the app does to a real download, on a line far faster than any at home.</summary>
[Collection("driver")]
public sealed class SpeedDriverTests(ITestOutputHelper output)
{
    /// <summary>
    /// Discord's setup, at the address its download page sends to. Large enough for few
    /// requests to do; servers made for measuring refuse after a few seconds at this speed.
    /// </summary>
    private static readonly Lazy<Task<Uri>> Source = new(async () =>
    {
        using var client = new HttpClient();
        using var response = await client.GetAsync(DownloadThroughputProbe.DiscordInstaller, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        return response.RequestMessage!.RequestUri!;
    });

    /// <summary>
    /// Only the first packets of a connection pass through the app, but the driver looks at
    /// every packet that leaves, the acknowledgements of a download among them. At several
    /// gigabits that shows. It must never be what limits a gigabit line.
    /// </summary>
    [Fact]
    public async Task AGigabitLineIsFilledWithTheProtectionOn()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        using var engine = new BypassEngine(new TargetMatcher { Scope = ProtectionScope.Everything });
        var (without, with) = (new List<double>(), new List<double>());

        // Taking turns, because the line itself is not equally fast from one second to the next.
        await DownloadAsync(4, 1);
        for (var round = 0; round < 4; round++)
        {
            without.Add(await DownloadAsync(4, 2));
            engine.Strategy = StrategyLibrary.Default;
            engine.Start();
            with.Add(await DownloadAsync(4, 2));
            engine.Stop();
        }

        output.WriteLine($"engine: speed: download without protection {Describe(without)}, with it {Describe(with)}");

        // Where the line itself brings less than a gigabit, most of what it does bring.
        Assert.True(
            Middle(with) > Math.Min(1000, Middle(without) * 0.6),
            "the protection slows a download down");
    }

    /// <summary>The setting the app offers to put back, with what it costs and what fixing it gives.</summary>
    [Fact]
    public async Task ALimitedReceiveWindowIsFoundAndRepaired()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var original = WindowsReceiveWindow.Read(Say);
        output.WriteLine($"engine: speed: Windows' receive window is {original}");
        Assert.Equal(ReceiveWindowState.Normal, original);

        try
        {
            var normal = await DownloadAsync(1, 3);
            await Netsh("disabled");
            Assert.Equal(ReceiveWindowState.Limited, WindowsReceiveWindow.Read(Say));
            var limited = await DownloadAsync(1, 3);

            Assert.Equal(ReceiveWindowState.Normal, await WindowsReceiveWindow.RepairAsync(Say));
            var repaired = await DownloadAsync(1, 3);

            output.WriteLine($"engine: speed: one download {normal:F0} Mbit/s, with Windows' limit {limited:F0}, after the repair {repaired:F0}");
        }
        finally
        {
            await Netsh("normal");
        }
    }

    /// <summary>The speed measurement of a sweep, through the server it is meant to use.</summary>
    [Fact]
    public async Task TheSweepsSpeedMeasurementReachesARealServer()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var log = new List<string>();
        using var probe = new DownloadThroughputProbe(log: line => { lock (log) log.Add(line); });
        var result = await probe.MeasureAsync(StrategyTuner.DefaultThroughputBytesPerCandidate);

        log.ForEach(line => output.WriteLine($"engine: speed: {line}"));
        Assert.NotNull(result);
        Assert.True(result.DownlinkMbps > 1);
    }

    private void Say(string line) => output.WriteLine($"engine: speed: {line}");

    private static Task Netsh(string level)
        => ProcessRunner.RunAsync("netsh.exe", ["interface", "tcp", "set", "global", $"autotuninglevel={level}"]);

    private static double Middle(List<double> speeds) => speeds.Order().ElementAt(speeds.Count / 2);

    private static string Describe(List<double> speeds)
        => $"{Middle(speeds):F0} Mbit/s ({string.Join(", ", speeds.Select(speed => speed.ToString("F0")))})";

    /// <summary>Megabits per second over the given time, not counting the first half second.</summary>
    private static async Task<double> DownloadAsync(int connections, double seconds)
    {
        var source = await Source.Value;
        long received = 0;
        using var stop = new CancellationTokenSource();
        var transfers = Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
        {
            using var client = new HttpClient { DefaultRequestVersion = HttpVersion.Version11 };
            var buffer = new byte[256 * 1024];
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var body = await client.GetStreamAsync(source, stop.Token);
                    while (await body.ReadAsync(buffer, stop.Token) is > 0 and var read)
                    {
                        Interlocked.Add(ref received, read);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    await Task.Delay(100);
                }
            }
        })).ToArray();

        await Task.Delay(500);
        var (from, clock) = (Interlocked.Read(ref received), Stopwatch.StartNew());
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        var speed = (Interlocked.Read(ref received) - from) * 8 / clock.Elapsed.TotalSeconds / 1e6;
        await stop.CancelAsync();
        await Task.WhenAll(transfers);
        Assert.True(speed > 0, $"nothing arrived from {source.Host}");
        return speed;
    }
}

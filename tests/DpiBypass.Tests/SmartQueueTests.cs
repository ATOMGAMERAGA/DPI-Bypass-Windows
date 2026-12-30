using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using DpiBypass.Core.Network.Latency;
using DpiBypass.Core.Network.SmartQueue;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>When the smart queue takes the line, when it lets go, and what it then claims.</summary>
/// <remarks>How well it holds a line is simulated in <c>native/engine/tests/line.rs</c>.</remarks>
public sealed class SmartQueueTests
{
    [Fact]
    public async Task AQuietLineIsLeftAlone()
    {
        var line = new Line();
        var queue = line.Queue();
        await line.Run(queue, seconds: 600);

        Assert.Empty(line.Held);
        Assert.Equal(SmartQueueState.Waiting, queue.View.State);
        Assert.Equal(20, queue.View.QuietMs);
        // Five to begin with, then one a minute.
        Assert.InRange(line.Measured, 13, 16);
        Assert.InRange(line.Steps, 590, 610);
    }

    [Fact]
    public async Task ABusyLineWhosePingStaysDownIsLeftAlone()
    {
        var line = new Line();
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (80e6, 26);
        await line.Run(queue, 60);

        Assert.Empty(line.Held);
        Assert.Equal(SmartQueueState.Watching, queue.View.State);
        Assert.Null(queue.View.SavedMs);
    }

    [Fact]
    public async Task AFullLineIsHeldAndBothSidesOfTheClaimAreMeasured()
    {
        var line = new Line { WhenHeld = 24 };
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (50e6, 180);
        await line.Run(queue, 2.5);

        var shaper = Assert.Single(line.Held);
        Assert.Equal(20, shaper.Start.QuietMs);
        Assert.Equal(180, shaper.Start.BusyMs);
        Assert.InRange(shaper.Start.DownloadBps, 49e6, 51e6);
        Assert.Equal(180, queue.View.BusyBeforeMs);
        Assert.Null(queue.View.BusyAfterMs);
        Assert.False(LatencyHeadline.FromQueue(queue.View, DateTimeOffset.UtcNow).ShowsReduction);

        await line.Run(queue, 10);
        Assert.Equal(24, queue.View.BusyAfterMs);
        Assert.Equal(156, queue.View.SavedMs);
        Assert.True(shaper.Reports > 30);
        var card = LatencyHeadline.FromQueue(queue.View, DateTimeOffset.UtcNow);
        Assert.Equal(("180 ms", "24 ms", "156 ms", true), (card.Before, card.After, card.Gain, card.ShowsReduction));

        // Quiet again: Windows gets its traffic back, and the figures stay as history.
        (line.DownloadBps, line.Ping, line.WhenHeld) = (0, 20, null);
        await line.Run(queue, 20);
        Assert.True(shaper.Disposed);
        Assert.Equal(SmartQueueState.Waiting, queue.View.State);
        Assert.Equal(156, queue.View.SavedMs);

        // The next transfer is held from its start, at the speed found last time.
        (line.DownloadBps, line.WhenHeld) = (50e6, 24);
        await line.Run(queue, 1.5);
        Assert.Equal(2, line.Held.Count);
        Assert.InRange(line.Held[1].Start.DownloadBps, 44e6, 46e6);
        Assert.Equal(180, queue.View.BusyBeforeMs);
    }

    [Fact]
    public async Task ALineFilledBySomethingElseIsLetGoWithoutAClaim()
    {
        var line = new Line();
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (5e6, 200);
        await line.Run(queue, 3);
        var shaper = Assert.Single(line.Held);
        shaper.IsHelpless = true;
        await line.Run(queue, 60);

        Assert.True(shaper.Disposed);
        Assert.Single(line.Held);
        Assert.Equal(SmartQueueState.NotOurs, queue.View.State);
        Assert.Null(queue.View.SavedMs);
        await line.Run(queue, 90);
        Assert.Equal(2, line.Held.Count);
    }

    /// <summary>A phone's ping rises by itself. That must not become a limit at the speed of a web page.</summary>
    [Fact]
    public async Task ALineThatCarriesFarLessThanItCanIsNotHeld()
    {
        var line = new Line();
        var queue = line.Queue();
        await line.Run(queue, 5);
        line.DownloadBps = 40e6;
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (3e6, 70);
        await line.Run(queue, 20);
        Assert.Empty(line.Held);

        line.DownloadBps = 40e6;
        await line.Run(queue, 3);
        Assert.Single(line.Held);
    }

    [Fact]
    public async Task ASpeedRememberedWrongDoesNotSlowTheNextTransfer()
    {
        var line = new Line { WhenHeld = 24 };
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (5e6, 180);
        await line.Run(queue, 10);
        (line.DownloadBps, line.Ping, line.WhenHeld) = (0, 20, null);
        await line.Run(queue, 20);
        Assert.Single(line.Held);

        line.DownloadBps = 40e6;
        await line.Run(queue, 20);
        Assert.Single(line.Held);
        Assert.Equal(SmartQueueState.Watching, queue.View.State);
    }

    [Fact]
    public async Task ADriverThatWillNotStartIsReportedAndRetriedLater()
    {
        var line = new Line { Refuse = true };
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (50e6, 200);
        await line.Run(queue, 60);
        Assert.Equal(1, line.Refused);
        Assert.Equal(SmartQueueState.Unavailable, queue.View.State);
        await line.Run(queue, 80);
        Assert.Equal(2, line.Refused);
    }

    [Fact]
    public async Task ALineThatNeverAnswersIsNeverHeld()
    {
        var line = new Line { Ping = null, DownloadBps = 50e6 };
        var queue = line.Queue();
        await line.Run(queue, 30);
        line.DownloadBps = 0;
        await line.Run(queue, 60);
        Assert.Empty(line.Held);
        Assert.Equal(SmartQueueState.Unavailable, queue.View.State);
    }

    [Fact]
    public async Task AQueueTooLongToAnswerInTimeCountsAsOne()
    {
        var line = new Line();
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.UploadBps, line.Ping) = (1e6, null);
        await line.Run(queue, 15);
        Assert.Single(line.Held);
    }

    [Fact]
    public async Task ATestOfTheRawLineAndAnotherNetworkBothMakeItLetGo()
    {
        var line = new Line { WhenHeld = 24 };
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (50e6, 180);
        await line.Run(queue, 3);
        queue.Suspended = true;
        await line.Run(queue, 3);
        Assert.True(Assert.Single(line.Held).Disposed);

        queue.Suspended = false;
        await line.Run(queue, 5);
        Assert.False(line.Held[1].Disposed);
        queue.Adopt(new NetworkFingerprint { AdapterId = "b", GatewayAddress = "10.0.0.1", InterfaceIndex = 9 });
        await line.Run(queue, 1);
        Assert.True(line.Held[1].Disposed);
        Assert.Null(queue.View.SavedMs);
    }

    [Fact]
    public async Task SwitchingOffPutsEverythingBack()
    {
        var line = new Line { WhenHeld = 24 };
        var queue = line.Queue();
        await line.Run(queue, 5);
        (line.DownloadBps, line.Ping) = (50e6, 180);
        await line.Run(queue, 3);
        queue.Start();
        await queue.StopAsync();
        Assert.All(line.Held, shaper => Assert.True(shaper.Disposed));
        Assert.Equal(SmartQueueState.Off, queue.View.State);
    }

    [Fact]
    public void TheCardClaimsNothingItDidNotMeasure()
    {
        foreach (var state in Enum.GetValues<SmartQueueState>().Where(state => state != SmartQueueState.Off))
        {
            var card = LatencyHeadline.FromQueue(new SmartQueueView { State = state, QuietMs = 20, NowMs = 21 }, DateTimeOffset.UtcNow);
            Assert.Equal((LatencyHeadline.NotMeasured, LatencyHeadline.NotMeasured, false), (card.Before, card.Gain, card.ShowsReduction));
        }

        Assert.Null(new SmartQueueView { BusyBeforeMs = 40, BusyAfterMs = 38 }.SavedMs);
        Assert.Null(new SmartQueueView { BusyBeforeMs = 40, BusyAfterMs = 60 }.SavedMs);
    }

    [Fact]
    public void TheDriverAcceptsTheFilter()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(AppContext.BaseDirectory, "WinDivert.dll"))) return;
        Assert.True(WinDivertHandle.TryCompileFilter(DriverLineShaper.BuildFilter(7), WinDivertLayer.Network, out var error), error);
    }

    private sealed class Line : ILine
    {
        private double _received, _sent;
        private TimeSpan _now = TimeSpan.FromSeconds(1);

        public double DownloadBps { get; set; }
        public double UploadBps { get; set; }
        public double? Ping { get; set; } = 20;

        /// <summary>The ping once something holds the line, when that helps.</summary>
        public double? WhenHeld { get; set; }

        public bool Refuse { get; set; }
        public int Refused { get; private set; }
        public int Measured { get; private set; }
        public int Steps { get; private set; }
        public List<Shaper> Held { get; } = [];

        public SmartQueue Queue()
        {
            var queue = new SmartQueue(_ => this);
            queue.Adopt(new NetworkFingerprint { AdapterId = "a", GatewayAddress = "192.168.1.1", InterfaceIndex = 7 });
            return queue;
        }

        public async Task Run(SmartQueue queue, double seconds)
        {
            var end = _now + TimeSpan.FromSeconds(seconds);
            while (_now < end)
            {
                var step = await queue.StepAsync(_now, default);
                Steps++;
                _now += step;
                _received += DownloadBps / 8 * step.TotalSeconds;
                _sent += UploadBps / 8 * step.TotalSeconds;
            }
        }

        public (long Received, long Sent)? Counters() => ((long)_received, (long)_sent);

        public Task<double?> MeasureAsync(CancellationToken cancellationToken)
        {
            Measured++;
            return Task.FromResult(Held is [.., { Disposed: false }] && WhenHeld is { } held ? held : Ping);
        }

        public ILineShaper Hold(LineStart start)
        {
            if (Refuse)
            {
                Refused++;
                throw new WinDivertException(5, "no");
            }

            Held.Add(new Shaper(start));
            return Held[^1];
        }
    }

    private sealed class Shaper(LineStart start) : ILineShaper
    {
        public LineStart Start => start;
        public int Reports { get; private set; }
        public bool Disposed { get; private set; }
        public (double Download, double Upload) Limits => (start.DownloadBps * 0.9, 0);
        public bool IsHelpless { get; set; }
        public bool HasEnded { get; set; }
        public void Report(double roundTripMs) => Reports++;
        public void Dispose() => Disposed = true;
    }
}

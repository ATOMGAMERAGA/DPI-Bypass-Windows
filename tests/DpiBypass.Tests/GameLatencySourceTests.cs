using System.Net;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using DpiBypass.Tests.Latency;
using Xunit;

namespace DpiBypass.Tests;

public sealed class GameLatencySourceTests
{
    [Theory]
    [InlineData("Network RTT: 27 ms", 27d)]
    [InlineData(" 104 ", 104d)]
    [InlineData("no value", null)]
    [InlineData("9999", null)]
    public void ValorantOcrParserAcceptsOnlyPlausibleNumericRtt(string text, double? expected)
        => Assert.Equal(expected, ValorantHudLatencySource.ParseRtt(text));

    /// <summary>The reader itself, with the files that ship beside the app.</summary>
    [Theory]
    [InlineData("42", false)]
    [InlineData("7", false)]
    [InlineData("138", false)]
    [InlineData("24", true)]
    [InlineData("5", true)]
    [InlineData("104", true)]
    public void TheNumberInAPictureOfTheGameIsRead(string shown, bool sceneBehind)
    {
        if (!OperatingSystem.IsWindows()) return;

        using var picture = new System.Drawing.Bitmap(60, 24);
        using (var graphics = System.Drawing.Graphics.FromImage(picture))
        using (var font = new System.Drawing.Font("Segoe UI", 11, System.Drawing.FontStyle.Bold))
        {
            graphics.Clear(System.Drawing.Color.FromArgb(24, 28, 34));
            if (sceneBehind)
            {
                using var scene = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new System.Drawing.Rectangle(0, 0, 60, 24),
                    System.Drawing.Color.FromArgb(120, 105, 80),
                    System.Drawing.Color.FromArgb(30, 50, 60),
                    35f);
                graphics.FillRectangle(scene, 0, 0, 60, 24);
                graphics.FillEllipse(System.Drawing.Brushes.DimGray, 20, -6, 26, 20);
            }

            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            graphics.DrawString(shown, font, System.Drawing.Brushes.White, 6, 1);
        }

        using var source = new ValorantHudLatencySource();
        Assert.Equal(double.Parse(shown, System.Globalization.CultureInfo.InvariantCulture), source.ReadPicture(picture));
    }

    /// <summary>A panel with no number on it is not turned into one.</summary>
    [Fact]
    public void APictureWithoutANumberIsNotRead()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var picture = new System.Drawing.Bitmap(60, 24);
        using var source = new ValorantHudLatencySource();
        Assert.Null(source.ReadPicture(picture));

        using (var graphics = System.Drawing.Graphics.FromImage(picture))
        using (var font = new System.Drawing.Font("Segoe UI", 11, System.Drawing.FontStyle.Bold))
        {
            graphics.Clear(System.Drawing.Color.FromArgb(24, 28, 34));
            graphics.DrawString("ms", font, System.Drawing.Brushes.White, 6, 1);
        }

        Assert.Null(source.ReadPicture(picture));
    }

    /// <summary>What is behind the number goes black, the number stays.</summary>
    [Fact]
    public void OnlyTheBrightPartOfAPictureIsKept()
    {
        // Two rows of two pixels, each row padded to eight bytes.
        byte[] pixels =
        [
            20, 20, 20, 90, 90, 90, 7, 7,
            220, 220, 220, 200, 200, 200, 7, 7,
        ];

        ValorantHudLatencySource.KeepBright(pixels, stride: 8, rowBytes: 6);

        Assert.Equal(0, pixels[0]);
        Assert.Equal(0, pixels[3]);
        Assert.Equal(255, pixels[8]);
        Assert.InRange(pixels[11], 150, 254);
        Assert.Equal(7, pixels[6]);

        byte[] even = [30, 30, 30, 40, 40, 40];
        ValorantHudLatencySource.KeepBright(even, stride: 6, rowBytes: 6);
        Assert.Equal([30, 30, 30, 40, 40, 40], even);
    }

    [Fact]
    public async Task GameDisplayNeedsAtLeastEightyPercentValidFramesAndNeverInventsLoss()
    {
        var source = new StubGameSource(new GameLatencySeries
        {
            Instrument = "VALORANT Network RTT (ekran)",
            FramesRead = 5,
            Samples = [20, 21, 22, 23],
        });
        var probe = new GameAwareLatencyProbe(new StubProbe(), source, new EmptyLoadSampler());

        var measurement = await probe.MeasureAsync(
            Fake.Network("valorant"),
            new LatencyProbeRequest { ProbeCount = 5, WarmupCount = 0 }.For(ValorantEndpoint()));

        Assert.Equal(LatencySampleSource.GameDisplay, measurement.Source);
        Assert.Equal(0.8, measurement.ValidSampleShare);
        Assert.Equal(4, measurement.RemoteReplies);
        Assert.Equal(0, measurement.RemoteAttempts);
        Assert.Null(measurement.PacketLossPercent);
        Assert.True(measurement.HasRemoteConnectivity);

        source.Series = source.Series with { Samples = [20, 21, 22] };
        measurement = await probe.MeasureAsync(
            Fake.Network("valorant-low-share"),
            new LatencyProbeRequest { ProbeCount = 5, WarmupCount = 0 }.For(ValorantEndpoint()));

        Assert.False(measurement.HasRemoteConnectivity);
        Assert.Equal(0.6, measurement.ValidSampleShare);
        Assert.Null(measurement.PacketLossPercent);
    }

    [Fact]
    public void AnOpenMinecraftJavaConnectionUsesItsExistingTcpEStatsTuple()
    {
        var local = new IPEndPoint(IPAddress.Parse("192.0.2.4"), 50123);
        var remote = new IPEndPoint(IPAddress.Parse("203.0.113.18"), 25565);

        var candidate = Assert.Single(GameEndpointDiscovery.Rank(
            "javaw",
            new HashSet<uint> { 42 },
            [],
            [new ProcessTcpConnection(local, remote)],
            DateTimeOffset.UtcNow));

        Assert.Equal(LatencyProtocol.TcpEStats, candidate.Endpoint.Protocol);
        Assert.Equal(local, candidate.Endpoint.LocalEndpoint);
        Assert.True(candidate.Endpoint.MeasuresApplicationRoundTrip);
    }

    private static LatencyEndpoint ValorantEndpoint() => new()
    {
        Address = IPAddress.Parse("203.0.113.10"),
        Port = 7000,
        Protocol = LatencyProtocol.Icmp,
        ApplicationProtocol = LatencyProtocol.Udp,
        Kind = LatencyTargetKind.Application,
        Label = "VALORANT-Win64-Shipping → 203.0.113.10:7000",
        RouteReferenceOnly = true,
    };

    private sealed class StubGameSource(GameLatencySeries series) : IGameLatencySource
    {
        public GameLatencySeries Series { get; set; } = series;

        public bool CanMeasure(LatencyEndpoint endpoint) => true;

        public Task<GameLatencySeries> MeasureAsync(
            LatencyEndpoint endpoint,
            LatencyProbeRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(Series);
    }

    private sealed class StubProbe : ILatencyProbe
    {
        public Task<LatencyMeasurement> MeasureAsync(
            NetworkFingerprint network,
            LatencyProbeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Fake.Measurement(99));

        public Task<LatencyConnectivity> CheckConnectivityAsync(
            NetworkFingerprint network,
            string remoteEndpoint,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new LatencyConnectivity(true, true));
    }

    private sealed class EmptyLoadSampler : INetworkLoadSampler
    {
        public NetworkCounters? Read(NetworkFingerprint network) => null;
    }
}

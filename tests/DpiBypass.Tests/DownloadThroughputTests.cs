using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using DpiBypass.Core.Diagnostics;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>What one speed measurement downloads, and what it makes of it.</summary>
public sealed class DownloadThroughputTests
{
    /// <summary>
    /// Hands out bytes at a fixed speed, and optionally stops or breaks part way. What was
    /// not fetched in time is handed out all at once, as Windows does.
    /// </summary>
    private sealed class Trickle(double mbps, long stopsAfter, bool breaks, TimeSpan pause) : Stream
    {
        private readonly System.Diagnostics.Stopwatch _clock = new();
        private long _given;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _clock.Start();
            if (_given > 0 && pause > TimeSpan.Zero)
            {
                await Task.Delay(pause, cancellationToken);
                pause = TimeSpan.Zero;
            }

            while (true)
            {
                if (_given >= stopsAfter)
                {
                    if (breaks)
                    {
                        throw new IOException("connection reset");
                    }

                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                var ready = (long)(_clock.Elapsed.TotalSeconds * mbps * 125_000) - _given;
                if (ready > 0)
                {
                    var now = (int)Math.Min(Math.Min(ready, buffer.Length), stopsAfter - _given);
                    _given += now;
                    return now;
                }

                await Task.Delay(5, cancellationToken);
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Server(bool installer, double mbps, long stopsAfter = long.MaxValue, bool breaks = false, TimeSpan pause = default) : HttpMessageHandler
    {
        public List<(string Host, string? Range, string Query)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (Requests)
            {
                Requests.Add((uri.Host, request.Headers.Range?.ToString(), uri.Query));
            }

            if (uri.Host != DownloadThroughputProbe.SpeedTest.Host && !installer)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            }

            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new StreamContent(new Trickle(mbps, stopsAfter, breaks, pause), 64 * 1024),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 100_000_000);
            return Task.FromResult(response);
        }
    }

    private const long Budget = 1024 * 1024;

    [Fact]
    public async Task TheSpeedIsMeasuredThroughDiscordItselfWithSeveralConnections()
    {
        using var server = new Server(installer: true, mbps: 10);
        var protectedHosts = new List<string?>();
        using var probe = new DownloadThroughputProbe(protect: protectedHosts.Add, handler: server);

        var result = await probe.MeasureAsync(Budget);

        // Four connections of 10 Mbit/s each. Real time passes, and a busy machine makes it
        // less; nothing may make it more than the quarter that is left out.
        Assert.InRange(result!.DownlinkMbps, 5, 60);
        Assert.InRange(result.Bytes, Budget, Budget + (256 * 1024));
        Assert.Equal(5, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.Equal(DownloadThroughputProbe.DiscordInstaller.Host, request.Host));
        Assert.All(server.Requests.Skip(1), request => Assert.Equal($"bytes=0-{Budget - 1}", request.Range));

        // Discord is protected anyway; nothing has to be treated as if it were.
        Assert.Empty(protectedHosts);

        // Where the file is was settled by the first candidate.
        await probe.MeasureAsync(Budget);
        Assert.Equal(9, server.Requests.Count);
    }

    /// <summary>
    /// The machine is busy for longer than the transfer takes, and then finds all of it
    /// waiting. The line did not get faster by that.
    /// </summary>
    [Fact]
    public async Task ABusyMomentDoesNotMakeTheLineLookFast()
    {
        using var server = new Server(installer: true, mbps: 10, pause: TimeSpan.FromMilliseconds(600));
        using var probe = new DownloadThroughputProbe(handler: server);

        var result = await probe.MeasureAsync(Budget);

        Assert.InRange(result!.DownlinkMbps, 0, 60);
    }

    [Fact]
    public async Task ASpeedTestServerIsUsedWithTheRecipeAppliedWhenDiscordDoesNotServeTheFile()
    {
        using var server = new Server(installer: false, mbps: 10);
        var protectedHosts = new List<string?>();
        using var probe = new DownloadThroughputProbe(protect: protectedHosts.Add, handler: server);

        Assert.NotNull(await probe.MeasureAsync(Budget));

        Assert.All(server.Requests.Skip(1), request =>
        {
            Assert.Equal(DownloadThroughputProbe.SpeedTest.Host, request.Host);
            Assert.Equal($"?bytes={Budget}", request.Query);
        });
        Assert.Equal([DownloadThroughputProbe.SpeedTest.Host, null], protectedHosts);
    }

    /// <summary>
    /// The case the measurement exists for: the connection is let through and then slowed
    /// down or left hanging. That is a very low speed and not a failed measurement.
    /// </summary>
    [Fact]
    public async Task ATransferThatStallsIsSlowRatherThanUnmeasured()
    {
        using var server = new Server(installer: true, mbps: 10, stopsAfter: 16 * 1024);
        using var probe = new DownloadThroughputProbe(handler: server);

        var result = await probe.MeasureAsync(Budget);

        Assert.InRange(result!.DownlinkMbps, 0, 0.5);
        Assert.Equal(4 * 16 * 1024, result.Bytes);
    }

    [Fact]
    public async Task ATransferThatBreaksMeasuresNothing()
    {
        using var server = new Server(installer: true, mbps: 10, stopsAfter: 32 * 1024, breaks: true);
        using var probe = new DownloadThroughputProbe(handler: server);

        Assert.Null(await probe.MeasureAsync(Budget));
    }

    [Fact]
    public async Task CancellingTheSweepCancelsTheTransfer()
    {
        using var server = new Server(installer: true, mbps: 1);
        using var probe = new DownloadThroughputProbe(handler: server);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.MeasureAsync(Budget, cancellation.Token));
    }
}

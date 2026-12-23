using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace DpiBypass.Core.Diagnostics;

/// <summary>Measures how much a link actually carries, at the cost of the user's data.</summary>
/// <remarks>
/// An interface because the cost is the whole point: a sweep that runs whenever a network
/// changes must not be able to spend somebody's mobile allowance, so the probe is absent
/// unless the user asked for it and the selection policy is built to say "hız testi
/// yapılmadı" rather than to guess.
/// </remarks>
public interface IThroughputProbe
{
    /// <summary>
    /// Transfers roughly <paramref name="bytes"/> and reports what the link sustained.
    /// </summary>
    /// <returns>
    /// The result, or null when the transfer could not be completed. Null is "not
    /// measured" and must never be rendered as a zero.
    /// </returns>
    Task<ThroughputResult?> MeasureAsync(long bytes, CancellationToken cancellationToken = default);
}

/// <summary>
/// Downloads part of a file through several connections at once and times it.
/// </summary>
/// <remarks>
/// <para>
/// A recipe changes nothing about a transfer that is already running, so there is one way
/// it can cost speed: the filter recognises the site after all and slows that connection
/// down. A transfer from a site the filter does not care about - which is what a speed test
/// server is - can therefore not tell two recipes apart. This one downloads from Discord
/// itself, the installer anybody can fetch, and only uses a speed test server when that
/// does not answer; the recipe is applied there too, so the figure is at least taken with
/// it in place.
/// </para>
/// <para>
/// Several connections, because a single one on a fast or distant line is limited by its
/// own window rather than by the line. The first quarter is not counted: that is the
/// connections getting up to speed. A transfer ends at the byte limit or after
/// <see cref="Limit"/>, whichever comes first, so a slow line costs less data than the
/// interface said and a throttled one is a small number rather than a failed measurement.
/// </para>
/// </remarks>
public sealed class DownloadThroughputProbe : IThroughputProbe, IDisposable
{
    /// <summary>Discord's own download link. It redirects to the current installer.</summary>
    public static readonly Uri DiscordInstaller = new(
        "https://discord.com/api/downloads/distributions/app/installers/latest?channel=stable&platform=win&arch=x64");

    public static readonly Uri SpeedTest = new("https://speed.cloudflare.com/__down");

    /// <summary>The most this will ever move in one call, whatever it is asked for.</summary>
    public const long MaximumBytes = 16 * 1024 * 1024;

    /// <summary>How long bytes are counted for, from the first one that arrives.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    private const int Connections = 4;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    private readonly HttpClient _client;
    private readonly Action<string?>? _protect;
    private readonly Action<string>? _log;

    /// <summary>Settled by the first transfer, so that every candidate is measured with the same one.</summary>
    private Uri? _source;

    /// <param name="resolve">
    /// The app's own name resolution, so the transfer reaches the same servers the rest of
    /// the sweep measured. The system's is used without it.
    /// </param>
    /// <param name="protect">
    /// Told the name of a site that is not a protected one for as long as it has to be
    /// treated as one, and null afterwards.
    /// </param>
    public DownloadThroughputProbe(
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>>? resolve = null,
        Action<string?>? protect = null,
        Action<string>? log = null,
        HttpMessageHandler? handler = null)
    {
        _protect = protect;
        _log = log;

        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = Patience,

            // A pooled connection was set up with the previous candidate. Every transfer
            // opens its own, or it would measure that one again.
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = resolve is null ? null : (context, token) => ConnectAsync(resolve, context, token),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("DpiBypass/1.0");
        _client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
        {
            NoCache = true,
            NoStore = true,
        };
    }

    public async Task<ThroughputResult?> MeasureAsync(long bytes, CancellationToken cancellationToken = default)
    {
        var budget = Math.Clamp(bytes, 256 * 1024, MaximumBytes);

        // Settled even if this first transfer then fails: that is the candidate's doing, and no
        // reason to compare the others over a site the filter does not care about.
        _source ??= await FindInstallerAsync(budget, cancellationToken).ConfigureAwait(false) ?? SpeedTest;
        return await TransferAsync(_source, budget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Where the installer is right now, when it can be fetched in parts.</summary>
    private async Task<Uri?> FindInstallerAsync(long budget, CancellationToken cancellationToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(Patience);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, DiscordInstaller);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, patience.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange?.Length >= budget
                && response.RequestMessage?.RequestUri is { Scheme: "https" } found)
            {
                return found;
            }

            _log?.Invoke($"throughput: the installer answered {(int)response.StatusCode}; using the speed test server.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"throughput: the installer could not be reached ({ex.Message}); using the speed test server.");
        }

        return null;
    }

    private async Task<ThroughputResult?> TransferAsync(Uri source, long budget, CancellationToken cancellationToken)
    {
        var speedTest = source == SpeedTest;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(Patience);

        var clock = Stopwatch.StartNew();
        var arrivals = new List<(TimeSpan At, long Bytes)>();
        TimeSpan? answered = null;
        long total = 0;

        Exception? failure = null;

        async Task ReceiveAsync()
        {
            try
            {
                await ReceivePartAsync().ConfigureAwait(false);
            }
            catch (Exception) when (ending.IsCancellationRequested)
            {
                // Ending the transfer is what stops the connections still under way.
            }
            catch (Exception ex)
            {
                failure = ex;
                await ending.CancelAsync().ConfigureAwait(false);
            }
        }

        async Task ReceivePartAsync()
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                speedTest ? new Uri(source, $"?bytes={budget}") : source);
            if (!speedTest)
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, budget - 1);
            }

            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ending.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            lock (arrivals)
            {
                answered ??= clock.Elapsed;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ending.Token).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];

            while (await stream.ReadAsync(buffer, ending.Token).ConfigureAwait(false) is > 0 and var read)
            {
                lock (arrivals)
                {
                    if (arrivals.Count == 0)
                    {
                        ending.CancelAfter(Limit);
                    }

                    total += read;
                    arrivals.Add((clock.Elapsed, read));
                    if (total < budget)
                    {
                        continue;
                    }
                }

                await ending.CancelAsync().ConfigureAwait(false);
                return;
            }
        }

        try
        {
            if (speedTest)
            {
                _protect?.Invoke(source.Host);
            }

            await Task.WhenAll(Enumerable.Range(0, Connections).Select(_ => ReceiveAsync())).ConfigureAwait(false);
        }
        finally
        {
            if (speedTest)
            {
                _protect?.Invoke(null);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The bytes that did arrive before a connection broke, divided by the time they took,
        // would be a number with no meaning attached to it.
        if (failure is not null)
        {
            _log?.Invoke($"throughput: transfer failed after {total:N0} bytes ({failure.Message}); no measurement taken.");
            return null;
        }

        lock (arrivals)
        {
            if (arrivals.Count == 0)
            {
                _log?.Invoke("throughput: nothing arrived in time; no measurement taken.");
                return null;
            }

            // On a line that never got going there may be a single arrival; the wait for more
            // counts then, which is what makes a stalled transfer slow instead of unmeasured.
            var ended = total >= budget ? arrivals[^1].At : arrivals[0].At + Limit;

            // The first quarter is where every connection is still speeding up. A quarter of
            // the time and not of the bytes: when this computer is busy for a moment, what
            // came meanwhile is handed over all at once, and counting from somewhere inside
            // that burst makes any line look like a gigabit.
            var began = answered!.Value;
            var warm = began + ((ended - began) / 4);
            var span = ended - warm;
            if (span <= TimeSpan.Zero)
            {
                return null;
            }

            var mbps = arrivals.Where(arrival => arrival.At > warm).Sum(arrival => arrival.Bytes) * 8d / span.TotalSeconds / 1_000_000d;
            _log?.Invoke($"throughput: {mbps:F1} Mbit/s from {source.Host} ({total:N0} bytes).");
            return new ThroughputResult(mbps, UplinkMbps: null, LoadedLatencyIncreaseMs: null, total, ended - arrivals[0].At);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> resolve,
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = await resolve(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync([.. addresses], context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();
}

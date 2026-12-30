using System.Diagnostics;
using System.Net.NetworkInformation;
using DpiBypass.Core.Interop;

namespace DpiBypass.Core.Network.SmartQueue;

/// <summary>One adapter's way to the internet, as the smart queue needs to see it.</summary>
internal interface ILine
{
    /// <summary>Bytes received and sent so far, or null when they cannot be read.</summary>
    (long Received, long Sent)? Counters();

    Task<double?> MeasureAsync(CancellationToken cancellationToken);

    /// <exception cref="WinDivertException">The driver would not start.</exception>
    ILineShaper Hold(LineStart start);
}

/// <summary>
/// Keeps the ping down while the line is busy, for everything on this computer.
/// </summary>
/// <remarks>
/// <para>
/// A distant server is as far away as it is, and no program shortens that. What a program
/// can remove is the wait that comes on top: when a download, an upload or an update fills
/// the line, the modem queues it all in one row and every game and call packet stands
/// behind it, typically for 100-300 ms. That is what people feel as lag, and it is what
/// this takes away.
/// </para>
/// <para>
/// While the line is quiet it reads two counters a second and touches nothing. When
/// something large starts moving it measures the round trip, and only when that has really
/// risen does it hold the transfers just below the speed of the line
/// (<see cref="DriverLineShaper"/>). If that turns out not to help - another device in the
/// house is filling the line - it lets go again and says so.
/// </para>
/// </remarks>
public sealed class SmartQueue : IAsyncDisposable
{
    private const double BusyDownloadBps = 1_000_000;
    private const double BusyUploadBps = 300_000;

    /// <summary>Extra round trip that counts as a queue. Matches <c>HIGH</c> in pace.rs.</summary>
    private const double RaisedMs = 15;

    /// <summary>A direction that carries less than this share of its best is not full.</summary>
    private const double Full = 0.4;

    private static readonly TimeSpan QuietStep = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BusyStep = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan QuietMeasureEvery = TimeSpan.FromMinutes(1);
    /// <summary>Taken one after another, to see how even the ping is by itself.</summary>
    private const int FirstMeasurements = 5;

    private static readonly TimeSpan LetGoAfter = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(3);

    private readonly Func<NetworkFingerprint, ILine?> _open;
    private readonly Action<string>? _log;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stopping;
    private Task _loop = Task.CompletedTask;
    private volatile NetworkFingerprint _network = new();
    private volatile bool _suspended;
    private volatile SmartQueueView _view = SmartQueueView.Off;

    // Everything below belongs to the loop.
    private string? _lineKey;
    private ILine? _line;
    private ILineShaper? _shaper;
    private (long Received, long Sent)? _counters;
    private TimeSpan _countedAt, _busyAt, _heldAt, _quietAt, _restUntil;
    private TimeSpan _rest = TimeSpan.FromMinutes(2);
    private readonly Queue<double> _quiet = new(), _recent = new(), _held = new();
    private double? _before;
    private int _failures;

    /// <summary>What each direction carries, averaged over about a second, and the most of it lately.</summary>
    private (double Download, double Upload) _speed, _best;

    /// <summary>The speeds the line turned out to have, so the next transfer is held from its start.</summary>
    private readonly Dictionary<string, (double Download, double Upload)> _known = [];

    public SmartQueue(Action<string>? log = null)
        : this(network => WindowsLine.TryOpen(network, log), log)
    {
    }

    internal SmartQueue(Func<NetworkFingerprint, ILine?> open, Action<string>? log = null)
    {
        _open = open;
        _log = log;
    }

    /// <summary>Raised when what the card shows has changed, at most every other second.</summary>
    public event Action? Changed;

    public SmartQueueView View => _view;

    /// <summary>Lets go for the length of a test that has to see the line as it is.</summary>
    public bool Suspended { get => _suspended; set => _suspended = value; }

    public void Adopt(NetworkFingerprint network) => _network = network;

    public void Start()
    {
        lock (_gate)
        {
            if (_stopping is not null)
            {
                return;
            }

            _stopping = new CancellationTokenSource();
            var token = _stopping.Token;
            var previous = _loop;
            _loop = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await RunAsync(token).ConfigureAwait(false);
            });
        }
    }

    /// <summary>Lets go of the line. Returns once the traffic is Windows' own again.</summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopping?.Cancel();
            _stopping = null;
            return _loop;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task RunAsync(CancellationToken stopping)
    {
        var clock = Stopwatch.StartNew();
        Reset();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var started = clock.Elapsed;
                TimeSpan step;
                try
                {
                    step = await StepAsync(started, stopping).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An adapter that disappears mid-read, mostly. Never worth more than a pause.
                    _log?.Invoke($"smartqueue: {ex.Message}");
                    Release();
                    step = TimeSpan.FromSeconds(10);
                }

                var left = started + step - clock.Elapsed;
                if (left > TimeSpan.Zero)
                {
                    await Task.Delay(left, stopping).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Switched off.
        }
        finally
        {
            Release();
            Show(SmartQueueView.Off);
        }
    }

    private void Reset()
    {
        Release();
        (_line, _lineKey, _counters, _before) = (null, null, null, null);
        (_busyAt, _quietAt, _restUntil) = (TimeSpan.MinValue, TimeSpan.MinValue, TimeSpan.Zero);
        (_rest, _failures) = (TimeSpan.FromMinutes(2), 0);
        (_speed, _best) = (default, default);
        _quiet.Clear();
        _recent.Clear();
        _held.Clear();
    }

    private void Release()
    {
        if (_shaper is { } shaper)
        {
            shaper.Dispose();
            _log?.Invoke($"smartqueue: let go of the line ({shaper}).");
        }

        _shaper = null;
    }

    /// <summary>One look at the line. Returns how long after its start the next one is due.</summary>
    internal async Task<TimeSpan> StepAsync(TimeSpan now, CancellationToken cancellationToken)
    {
        var network = _network;
        var key = $"{network.Key}/{network.InterfaceIndex}";
        if (key != _lineKey)
        {
            Reset();
            _lineKey = key;
            _line = network.IsOnline ? _open(network) : null;
            Show(new SmartQueueView { State = SmartQueueState.Waiting });
        }

        if (_line is null && network.IsOnline)
        {
            // Connected, but the adapter could not be read yet. Look again shortly.
            _lineKey = null;
            return TimeSpan.FromSeconds(10);
        }

        if (_line is not { } line || _suspended || line.Counters() is not { } counters)
        {
            Release();
            _counters = null;
            return QuietStep;
        }

        var (previous, since) = (_counters, now - _countedAt);
        (_counters, _countedAt) = (counters, now);
        if (previous is not { } last || since <= TimeSpan.Zero)
        {
            return QuietStep;
        }

        var download = Math.Max(0, counters.Received - last.Received) * 8 / since.TotalSeconds;
        var upload = Math.Max(0, counters.Sent - last.Sent) * 8 / since.TotalSeconds;
        var part = Math.Min(1, since.TotalSeconds);
        _speed = (_speed.Download + (download - _speed.Download) * part, _speed.Upload + (upload - _speed.Upload) * part);
        // Forgotten slowly, as the line itself may have become slower: down to a half in about a minute.
        var kept = Math.Pow(0.99, since.TotalSeconds);
        _best = (Math.Max(_best.Download * kept, _speed.Download), Math.Max(_best.Upload * kept, _speed.Upload));

        var busy = download > BusyDownloadBps || upload > BusyUploadBps;
        if (busy)
        {
            _busyAt = now;
        }

        if (_shaper is not null)
        {
            return await HoldAsync(line, busy, now, cancellationToken).ConfigureAwait(false);
        }

        if (now < _restUntil)
        {
            return QuietStep;
        }

        if (!busy)
        {
            _recent.Clear();
            // Not straight after a transfer, while what it queued may still be draining.
            var settled = _busyAt == TimeSpan.MinValue || now - _busyAt > TimeSpan.FromSeconds(2);
            if (settled && (_quietAt == TimeSpan.MinValue || now - _quietAt > QuietMeasureEvery || (_failures == 0 && _quiet.Count < FirstMeasurements)))
            {
                await MeasureQuietAsync(line, now, cancellationToken).ConfigureAwait(false);
            }

            return QuietStep;
        }

        return await WatchAsync(line, download, upload, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task MeasureQuietAsync(ILine line, TimeSpan now, CancellationToken cancellationToken)
    {
        _quietAt = now;
        if (await line.MeasureAsync(cancellationToken).ConfigureAwait(false) is not { } trip)
        {
            // Three in a row, or a single lost packet would call the line unmeasurable.
            if (++_failures == 3)
            {
                Show(_view with { State = SmartQueueState.Unavailable, NowMs = null });
            }

            _quietAt -= QuietMeasureEvery - TimeSpan.FromSeconds(5 * Math.Min(_failures, 12));
            return;
        }

        _failures = 0;
        Remember(_quiet, trip, 10);
        Show(_view with { State = SmartQueueState.Waiting, QuietMs = _quiet.Min(), NowMs = trip, DownloadLimitMbps = null, UploadLimitMbps = null });
    }

    /// <summary>Something large is moving: is anything else waiting for it?</summary>
    private async Task<TimeSpan> WatchAsync(ILine line, double download, double upload, TimeSpan now, CancellationToken cancellationToken)
    {
        // The line has shown before what it can carry, and this is most of it: hold it now
        // rather than after the first second of delay.
        // Faster than that means it was remembered wrong, or the line has changed.
        if (_known.TryGetValue(_lineKey!, out var known) && (Exceeds(download, known.Download) || Exceeds(upload, known.Upload)))
        {
            _known.Remove(_lineKey!);
            known = default;
        }

        if (_quiet.Count > 0
            && (Fills(download, known.Download) || Fills(upload, known.Upload)))
        {
            Hold(line, new LineStart(_quiet.Min(), _quiet.Min() + RaisedMs + 1, Told(download, known.Download), Told(upload, known.Upload), Uneven()), now);
            return BusyStep;
        }

        if (await MeasureBusyAsync(line, cancellationToken).ConfigureAwait(false) is not { } trip)
        {
            return BusyStep;
        }

        Remember(_recent, trip, 5);
        var quiet = Math.Min(_quiet.Count > 0 ? _quiet.Min() : double.MaxValue, _recent.Min());
        // A phone's connection answers unevenly even when nothing waits; what it does by
        // itself is no queue.
        var uneven = _quiet.Count > 0 ? Math.Max(0, Median(_quiet) - quiet) : 0;
        if (_recent.Count(sample => sample > quiet + uneven + RaisedMs) < 4)
        {
            if (_recent.Count == 5)
            {
                Show(_view with { State = SmartQueueState.Watching, QuietMs = quiet, NowMs = Median(_recent) });
            }

            return BusyStep;
        }

        if (_quiet.Count == 0)
        {
            _quiet.Enqueue(quiet);
        }

        // It has carried far more than this, so it is not full. Something else raises the
        // ping, and a limit at this speed would only make everything slow.
        if (!IsFull(Math.Min(download, _speed.Download), _best.Download, BusyDownloadBps)
            && !IsFull(Math.Min(upload, _speed.Upload), _best.Upload, BusyUploadBps))
        {
            return BusyStep;
        }

        _before = Median(_recent);
        Hold(line, new LineStart(quiet, _before.Value, download, upload, Uneven()), now);
        return BusyStep;

        static bool IsFull(double speed, double best, double busy) => speed > busy && speed >= best * Full;
        static bool Exceeds(double speed, double limit) => limit > 0 && speed > limit * 1.3;
        static bool Fills(double speed, double limit) => limit > 0 && speed > limit * 0.6;
        static double Told(double speed, double limit) => limit > 0 ? limit : speed;
    }

    /// <summary>
    /// A measurement on a busy line. One that never came back is the worst answer there is
    /// - on a slow upload the queue can be seconds long - unless the line has never
    /// answered at all, which says nothing about a queue.
    /// </summary>
    private async Task<double?> MeasureBusyAsync(ILine line, CancellationToken cancellationToken)
        => await line.MeasureAsync(cancellationToken).ConfigureAwait(false) ?? (_quiet.Count > 0 ? LineProbe.TimeoutMs : null);

    private void Hold(ILine line, LineStart start, TimeSpan now)
    {
        try
        {
            _shaper = line.Hold(start);
        }
        catch (Exception ex) when (ex is WinDivertException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _log?.Invoke($"smartqueue: could not start ({ex.Message}).");
            Rest(now, SmartQueueState.Unavailable);
            return;
        }

        _heldAt = now;
        _held.Clear();
        _log?.Invoke($"smartqueue: holding the line; ping {start.QuietMs:F0} -> {start.BusyMs:F0} ms at "
            + $"{start.DownloadBps / 1e6:F1}/{start.UploadBps / 1e6:F1} Mbit/s.");
        Show(_view with { State = SmartQueueState.Working, QuietMs = start.QuietMs, NowMs = start.BusyMs, BusyAfterMs = _before is null ? _view.BusyAfterMs : null, BusyBeforeMs = _before ?? _view.BusyBeforeMs });
        _before = null;
    }

    private async Task<TimeSpan> HoldAsync(ILine line, bool busy, TimeSpan now, CancellationToken cancellationToken)
    {
        var shaper = _shaper!;
        var limits = shaper.Limits;
        if (shaper.HasEnded || shaper.IsHelpless)
        {
            _log?.Invoke($"smartqueue: {(shaper.HasEnded ? "the queue ended" : "slowing down did not help")}.");
            var state = shaper.HasEnded ? SmartQueueState.Unavailable : SmartQueueState.NotOurs;
            Release();
            _known.Remove(_lineKey!);
            Rest(now, state);
            return QuietStep;
        }

        if (now - _busyAt > LetGoAfter)
        {
            Release();
            if (_held.Count >= 10 && Median(_held) < _view.QuietMs + 2 * RaisedMs)
            {
                _known[_lineKey!] = limits;
                _rest = TimeSpan.FromMinutes(2);
            }

            _recent.Clear();
            (_quietAt, _shownAt) = (TimeSpan.MinValue, TimeSpan.Zero);
            Show(_view with { State = SmartQueueState.Waiting, DownloadLimitMbps = null, UploadLimitMbps = null });
            return QuietStep;
        }

        if (await MeasureBusyAsync(line, cancellationToken).ConfigureAwait(false) is not { } trip)
        {
            return BusyStep;
        }

        shaper.Report(trip);
        if (busy && now - _heldAt > Settling)
        {
            Remember(_held, trip, 50);
        }

        if (now - _shownAt >= TimeSpan.FromSeconds(2))
        {
            _shownAt = now;
            // Ten measurements, two seconds of them, before it is called a result.
            var measured = _held.Count >= 10;
            Show(_view with
            {
                State = SmartQueueState.Working,
                NowMs = trip,
                BusyAfterMs = measured ? Median(_held) : _view.BusyAfterMs,
                MeasuredAt = measured ? DateTimeOffset.UtcNow : _view.MeasuredAt,
                DownloadLimitMbps = limits.Download > 0 ? limits.Download / 1e6 : null,
                UploadLimitMbps = limits.Upload > 0 ? limits.Upload / 1e6 : null,
            });
        }

        return BusyStep;
    }

    private TimeSpan _shownAt;

    private void Rest(TimeSpan now, SmartQueueState state)
    {
        _restUntil = now + _rest;
        _rest = TimeSpan.FromMinutes(Math.Min(30, _rest.TotalMinutes * 2));
        _recent.Clear();
        Show(_view with { State = state, NowMs = null, BusyBeforeMs = null, BusyAfterMs = null, MeasuredAt = null, DownloadLimitMbps = null, UploadLimitMbps = null });
    }

    private void Show(SmartQueueView view)
    {
        if (view != _view)
        {
            _view = view;
            Changed?.Invoke();
        }
    }

    private static void Remember(Queue<double> samples, double value, int keep)
    {
        samples.Enqueue(value);
        while (samples.Count > keep)
        {
            samples.Dequeue();
        }
    }

    /// <summary>What the ping does without any queue; a phone's when there is too little to tell.</summary>
    private double Uneven() => _quiet.Count >= 3 ? Median(_quiet) - _quiet.Min() : 6;

    private static double Median(Queue<double> samples) => samples.Order().ElementAt(samples.Count / 2);
}

/// <summary>The real adapter, the real driver and the real internet.</summary>
internal sealed class WindowsLine : ILine
{
    private readonly NetworkInterface _adapter;
    private readonly LineProbe _probe = new();
    private readonly int _index;
    private readonly int _mtu;
    private readonly Action<string>? _log;

    private WindowsLine(NetworkInterface adapter, int index, int mtu, Action<string>? log)
        => (_adapter, _index, _mtu, _log) = (adapter, index, mtu, log);

    public static WindowsLine? TryOpen(NetworkFingerprint network, Action<string>? log)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(candidate => string.Equals(candidate.Id, network.AdapterId, StringComparison.OrdinalIgnoreCase));
        return adapter is null || network.InterfaceIndex <= 0
            ? null
            : new WindowsLine(adapter, network.InterfaceIndex, MtuOf(adapter), log);
    }

    private static int MtuOf(NetworkInterface adapter)
    {
        try
        {
            return adapter.GetIPProperties().GetIPv4Properties()?.Mtu ?? 1500;
        }
        catch (NetworkInformationException)
        {
            // An adapter with IPv6 only.
            return 1500;
        }
    }

    public (long Received, long Sent)? Counters()
    {
        try
        {
            // One call for one adapter: the object is kept so that nothing is enumerated.
            var statistics = _adapter.GetIPStatistics();
            return (statistics.BytesReceived, statistics.BytesSent);
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    public Task<double?> MeasureAsync(CancellationToken cancellationToken) => _probe.MeasureAsync(cancellationToken);

    public ILineShaper Hold(LineStart start) => new DriverLineShaper(_index, _mtu, start, _log);
}

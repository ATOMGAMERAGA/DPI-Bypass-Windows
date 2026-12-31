using System.Net;
using DpiBypass.Core.Logging;

using DpiBypass.Core.Startup;

namespace DpiBypass.Core.Network;

/// <summary>How thorough a run is allowed to be, and what it is allowed to measure.</summary>
public sealed record LatencyOptimizerOptions
{
    public static readonly LatencyOptimizerOptions Default = new();

    /// <summary>Paired A/B cycles every candidate gets before a verdict is possible.</summary>
    public int MinimumCycles { get; init; } = 2;

    /// <summary>Extra cycles a noisy network is allowed, before the answer is "no".</summary>
    public int MaximumCycles { get; init; } = 4;

    /// <summary>Re-runs allowed when the link was busy for one half of a pair only.</summary>
    public int MaximumLoadRetries { get; init; } = 2;

    public LatencyProbeRequest Survey { get; init; } = LatencyProbeRequest.Survey;

    public LatencyProbeRequest Benchmark { get; init; } = LatencyProbeRequest.Benchmark;

    /// <summary>Skip candidates a fresh profile already measured and rejected here.</summary>
    public bool UseProfileCache { get; init; } = true;

    /// <summary>What to measure. The default is the general-internet reference.</summary>
    public LatencyTargetSpec Target { get; init; } = LatencyTargetSpec.Reference;

    /// <summary>Fixes the A/B ordering sequence, so a run can be reproduced exactly.</summary>
    public int Seed { get; init; }

    /// <summary>Wall-clock ceiling for one candidate's experiment.</summary>
    public TimeSpan CandidateBudget { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>
    /// Wall-clock ceiling for a whole run, across every candidate.
    /// </summary>
    /// <remarks>
    /// A driver offering seven candidates on a link that never settles could otherwise
    /// spend half an hour proving nothing. Candidates not reached inside the budget are
    /// simply not measured this time; the run still commits whatever it did verify, and
    /// the rest are tried again on the next pass.
    /// </remarks>
    public TimeSpan TotalBudget { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long to let the adapter settle after a rollback before measuring again.
    /// </summary>
    /// <remarks>
    /// Restoring a driver property is not instant and the first seconds after one are not
    /// representative - a link that has just renegotiated is measuring the renegotiation.
    /// A run that rolled back has to say what the connection reads now, so it waits and
    /// then measures rather than reusing the reading that caused the rollback.
    /// </remarks>
    public TimeSpan RollbackSettleDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Ceiling on the settle wait plus the reading that follows it.
    /// </summary>
    /// <remarks>
    /// The re-measurement runs while the run still holds the latency gate, so a probe that
    /// does not come back holds up everything queued behind it - including the user turning
    /// the mode off. Saying what the connection reads now is worth a few seconds and is not
    /// worth blocking on.
    /// </remarks>
    public TimeSpan RemeasureBudget { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// When the connection is looked at again after settings were kept, each counted from
    /// the one before. Settings are taken back when it no longer works.
    /// </summary>
    public IReadOnlyList<TimeSpan> ChecksAfterCommit { get; init; } =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(3),
    ];

    /// <summary>Sample size an inconclusive experiment grows to before giving up.</summary>
    public int AdaptiveProbeCount { get; init; } = LatencyProbeRequest.Deep.ProbeCount;

    /// <summary>The acceptance rules. Production keeps every guard on.</summary>
    public LatencyEvaluationOptions Evaluation { get; init; } = LatencyEvaluationOptions.Strict;

    /// <summary>
    /// What this run may do to a live adapter to make a setting take effect.
    /// </summary>
    /// <remarks>
    /// Off by default. A keyword Windows offers no operational query for cannot be proved
    /// to be in effect without restarting the miniport, and restarting the miniport drops
    /// every connection on it - so without consent such a candidate is reported as
    /// needing a restart and is never measured.
    /// </remarks>
    public AdapterRestartPolicy Restart { get; init; } = AdapterRestartPolicy.Never;
}

/// <summary>
/// Measures, applies and independently verifies safe NIC changes, one at a time.
/// </summary>
/// <remarks>
/// <para>
/// The shape of a run is measure, change one thing, measure again, keep or put back -
/// never apply a list of settings and assume. Each candidate is judged by repeated
/// alternating cycles against the same pinned endpoint under the same load and the same
/// machine conditions, and the aggregate has to beat how much the cycles disagree with
/// each other before anything is kept. See <see cref="LatencyComparison"/> for the rule
/// and <see cref="PairedLatencyExperimentRunner"/> for how a cycle is run.
/// </para>
/// <para>
/// Accepting each change on its own does not prove the machine is better with all of
/// them, so the accepted set is re-measured as a bundle, alternating original against
/// optimised, before anything is committed.
/// </para>
/// <para>
/// This subsystem never touches the packet path. It has no WinDivert handle, opens no
/// filter, and cannot divert a single packet: game traffic, voice and ICMP stay on the
/// ordinary OS path whether latency mode is on or off. What it changes are reversible
/// adapter properties, and every one of them is written to a snapshot before it is
/// written to the adapter so an interrupted run can be undone on the next launch.
/// </para>
/// </remarks>
public sealed class LatencyOptimizer : IAsyncDisposable
{
    private readonly ILatencyAdapterController _controller;
    private readonly ILatencyProbe _probe;
    private readonly ILatencySnapshotStore _snapshots;
    private readonly ILatencyProfileStore _profiles;
    private readonly ILatencyTargetResolver _targets;
    private readonly ILatencyEnvironmentSampler _environmentSampler;
    private readonly ILatencyExperimentRunner _runner;
    private readonly LatencySnapshotRestorer _restorer;
    private readonly Func<INetworkWatch> _monitorFactory;
    private readonly LatencyOptimizerOptions _options;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<IPAddress, IPAddress?, NetworkFingerprint> _captureRoute;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly bool _routeLookupAvailable;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Lock _cancellationGate = new();

    private INetworkWatch? _monitor;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _operationCancellation;
    private string? _lastNetworkKey;

    /// <summary>The network key the run in flight was asked about, before any route re-pin.</summary>
    /// <remarks>
    /// A run identifies itself to <see cref="_lastNetworkKey"/> by the network the caller
    /// reported, not by the adapter the route table later pinned the endpoint to. Storing
    /// the re-pinned key instead meant the dedupe below could never match on a multi-homed
    /// machine, so every repeated "the network changed" notification re-ran a benchmark
    /// that can take half an hour. Only one run holds the operation gate at a time, which
    /// is what makes a single field enough.
    /// </remarks>
    private string? _requestedNetworkKey;

    private bool _enabled;
    private bool _disposed;
    private bool _ignoreCacheOnce;

    // Counts the runs and restores, so a check left over from an earlier one stops.
    private int _generation;

    public LatencyOptimizer(
        ILatencyAdapterController? controller = null,
        ILatencyProbe? probe = null,
        ILatencySnapshotStore? snapshots = null,
        Func<INetworkWatch>? monitorFactory = null,
        Action<string>? log = null,
        ILatencyProfileStore? profiles = null,
        LatencyOptimizerOptions? options = null,
        Func<DateTimeOffset>? now = null,
        ILatencyTargetResolver? targets = null,
        ILatencyEnvironmentSampler? environmentSampler = null,
        ILatencyExperimentRunner? runner = null,
        IReadOnlyList<ILatencyResourceRestorer>? resourceRestorers = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<IPAddress, IPAddress?, NetworkFingerprint>? captureRoute = null)
    {
        _log = log ?? AppLog.InfoSink;
        var adapters = new WindowsLatencyAdapterController(_log);
        _controller = controller ?? (StoreEdition.IsCurrent ? new UntouchedAdapterController(adapters) : adapters);
        _probe = probe ?? new LatencyProbe();
        _snapshots = snapshots ?? new LatencySnapshotStore();
        _profiles = profiles ?? new LatencyProfileStore(log: _log);
        _targets = targets ?? new LatencyTargetResolver(log: _log);
        _environmentSampler = environmentSampler ?? new WindowsLatencyEnvironmentSampler(_log);
        _delay = delay ?? Task.Delay;
        _runner = runner ?? new PairedLatencyExperimentRunner(_probe, _environmentSampler, delay, _log);
        _restorer = new LatencySnapshotRestorer(
            _snapshots,
            _controller,
            resourceRestorers ?? [new QosResourceRestorer(new WindowsQosController(_log), _log)],
            _log,
            snapshots is null ? new LatencySnapshotStore(AppPaths.LatencyAbsentAdaptersFile) : null);
        _monitorFactory = monitorFactory ?? (() => new NetworkMonitor(log: _log));
        _options = options ?? LatencyOptimizerOptions.Default;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _captureRoute = captureRoute ?? NetworkFingerprint.CaptureFor;
        _routeLookupAvailable = captureRoute is not null || OperatingSystem.IsWindows();
        Target = _options.Target;
        Restart = _options.Restart;
    }

    public LatencyOptimizationResult Current { get; private set; } = new()
    {
        Status = LatencyOptimizationStatus.Disabled,
        StatusLine = "Kapalı.",
    };

    public bool IsBusy => Current.Status is LatencyOptimizationStatus.Measuring
        or LatencyOptimizationStatus.Optimizing
        or LatencyOptimizationStatus.QuickTesting
        or LatencyOptimizationStatus.LoadTesting
        or LatencyOptimizationStatus.Restoring;

    /// <summary>
    /// What to measure. Changing it invalidates nothing by itself; the profile cache is
    /// keyed on the target, so the next run simply finds no saved answer for the new one.
    /// </summary>
    public LatencyTargetSpec Target { get; set; }

    /// <summary>
    /// What the next run may do to a live adapter, as the user has currently set it.
    /// </summary>
    /// <remarks>
    /// Settable rather than fixed at construction because the consent lives in the user's
    /// settings and can be withdrawn between runs, and a run that started before it was
    /// withdrawn must not go on restarting adapters.
    /// </remarks>
    public AdapterRestartPolicy Restart { get; set; }

    public event Action<LatencyOptimizationResult>? Changed;

    /// <summary>Starts the independent network-change lifecycle and performs the first run.</summary>
    public async Task<LatencyOptimizationResult> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_enabled)
        {
            _enabled = true;
            _lifetime?.Dispose();
            _lifetime = new CancellationTokenSource();

            _monitor = _monitorFactory();
            _monitor.Changed += OnNetworkChanged;
            _monitor.Start();
        }

        var network = _monitor?.Current ?? NetworkFingerprint.Capture();
        return await RunForNetworkAsync(network, force: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs one explicit pass. Tests and the CLI use this without creating a monitor.</summary>
    public Task<LatencyOptimizationResult> OptimizeAsync(
        NetworkFingerprint network,
        CancellationToken cancellationToken = default)
    {
        _enabled = true;
        return RunForNetworkAsync(network, force: true, cancellationToken);
    }

    /// <summary>
    /// Runs again from scratch, ignoring anything already saved for this network.
    /// </summary>
    /// <remarks>
    /// The cache exists so a returning user does not wait through a benchmark they have
    /// already paid for. It is also the one thing that can hide a change in conditions
    /// the app did not notice, so there has to be a way to say "measure it again anyway".
    /// </remarks>
    public Task<LatencyOptimizationResult> RetestAsync(
        NetworkFingerprint network,
        CancellationToken cancellationToken = default)
    {
        _ignoreCacheOnce = true;
        _lastNetworkKey = null;
        return OptimizeAsync(network, cancellationToken);
    }

    /// <summary>Forgets the saved answer for one network and adapter.</summary>
    public Task ForgetProfileAsync(string networkKey, string adapterId, CancellationToken cancellationToken = default)
        => _profiles.RemoveAsync(networkKey, adapterId, cancellationToken);

    internal Task<LatencyOptimizationResult> OptimizeNetworkChangeAsync(
        NetworkFingerprint network,
        CancellationToken cancellationToken = default)
    {
        _enabled = true;
        return RunForNetworkAsync(network, force: false, cancellationToken);
    }

    /// <summary>
    /// Undoes an interrupted run. Called on every launch, whatever the mode is set to.
    /// </summary>
    /// <remarks>
    /// A machine that crashed, lost power or was killed while a candidate was applied has
    /// adapter values on it that nothing ever proved were wanted, and the setting that
    /// says whether latency mode is on has no bearing on that. Recovery is therefore not
    /// gated on the mode: a snapshot whose state is anything but
    /// <see cref="LatencyTransactionState.Committed"/> is put back before the app does
    /// anything else, and one that is committed is left alone for the mode to own.
    /// </remarks>
    public async Task<bool> RecoverAsync(CancellationToken cancellationToken = default)
    {
        LatencyOptimizationSnapshot? snapshot;

        try
        {
            snapshot = await _snapshots.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.recovery: anlık görüntü okunamadı ({ex.Message}).");
            return false;
        }

        if (snapshot is null || !snapshot.IsIncomplete)
        {
            return true;
        }

        _log?.Invoke(
            $"latency.recovery.started: yarım kalmış ayarlama bulundu (durum {snapshot.State}, "
            + $"{snapshot.Settings.Count} ayar, {snapshot.Resources.Count} kaynak, "
            + $"bekleyen '{snapshot.PendingProperty ?? "-"}').");

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Read again now the gate is held. A run holds it for its whole length, so
            // reaching here means none is in progress - and a run that started and
            // committed while this was waiting has left a snapshot that is no longer
            // incomplete, which must not be rolled back out from under it.
            snapshot = await _snapshots.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is null || !snapshot.IsIncomplete)
            {
                _log?.Invoke("latency.recovery.completed: kurtarılacak bir şey kalmamıştı.");
                return true;
            }

            var restored = await _restorer.RestoreAllAsync(cancellationToken).ConfigureAwait(false);
            _log?.Invoke(restored
                ? "latency.recovery.completed: özgün NIC ayarları geri yüklendi."
                : "latency.recovery.failed: bazı ayarlar geri yüklenemedi; anlık görüntü korundu.");

            if (!restored)
            {
                SetCurrent(new LatencyOptimizationResult
                {
                    Status = LatencyOptimizationStatus.Failed,
                    StatusLine = "Yarım kalmış bir ayarlama tamamen geri alınamadı; "
                        + "geri alma bilgisi saklandı ve yeni ölçüm başlatılmayacak.",
                });
            }

            return restored;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Stops monitoring and puts back every value changed by this app.</summary>
    public async Task<LatencyOptimizationResult> StopAndRestoreAsync(CancellationToken cancellationToken = default)
    {
        _enabled = false;
        _lastNetworkKey = null;

        var lifetime = _lifetime;
        _lifetime = null;
        if (lifetime is not null)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }

        if (_monitor is not null)
        {
            _monitor.Changed -= OnNetworkChanged;
            _monitor.Dispose();
            _monitor = null;
        }

        CancelActiveOperation();

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetCurrent(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Restoring,
                StatusLine = "Özgün ağ kartı ayarları geri yükleniyor…",
            });
            Interlocked.Increment(ref _generation);

            var restored = await _restorer.RestoreAllAsync(cancellationToken).ConfigureAwait(false);
            var result = new LatencyOptimizationResult
            {
                Status = restored ? LatencyOptimizationStatus.Disabled : LatencyOptimizationStatus.Failed,
                StatusLine = restored
                    ? "Kapalı · özgün ağ kartı ayarları geri yüklendi."
                    : "Bazı ağ kartı ayarları geri yüklenemedi; geri alma bilgisi saklandı.",
            };
            SetCurrent(result);
            return result;
        }
        finally
        {
            _operationGate.Release();
            lifetime?.Dispose();
        }
    }

    /// <summary>Recovery entry point used by the CLI and uninstaller.</summary>
    public async Task<LatencyOptimizationResult> RestoreAsync(CancellationToken cancellationToken = default)
    {
        CancelActiveOperation();

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetCurrent(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Restoring,
                StatusLine = "Özgün ağ kartı ayarları geri yükleniyor…",
            });
            Interlocked.Increment(ref _generation);

            var restored = await _restorer.RestoreAllAsync(cancellationToken).ConfigureAwait(false);
            var result = new LatencyOptimizationResult
            {
                Status = restored ? LatencyOptimizationStatus.Disabled : LatencyOptimizationStatus.Failed,
                StatusLine = restored
                    ? "Özgün ağ kartı ayarları geri yüklendi."
                    : "Bazı ağ kartı ayarları geri yüklenemedi; geri alma bilgisi saklandı.",
            };
            SetCurrent(result);
            return result;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Measures only; it never captures or changes a NIC property.</summary>
    public Task<LatencyOptimizationResult> TestAsync(CancellationToken cancellationToken = default)
        => TestAsync(null, cancellationToken);

    /// <summary>
    /// The quick test: where the delay is right now, against a target the user chose.
    /// </summary>
    /// <remarks>
    /// Nothing is applied and nothing is captured, so this is safe to run at any time and
    /// in any state. What it cannot do is say anything about latency under load, which is
    /// where most of a home connection's worst numbers live - that needs the user to
    /// start a transfer, and therefore needs the deep test.
    /// </remarks>
    public async Task<LatencyOptimizationResult> TestAsync(
        LatencyTargetSpec? target,
        CancellationToken cancellationToken = default)
    {
        var network = NetworkFingerprint.Capture();
        if (!network.IsOnline)
        {
            return new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Offline,
                StatusLine = "Aktif internet bağlantısı bulunamadı.",
                NetworkKey = network.Key,
            };
        }

        var spec = target ?? Target;
        var resolution = await _targets.ResolveAsync(spec, cancellationToken).ConfigureAwait(false);
        resolution = PrepareResolution(resolution);
        if (!resolution.Succeeded)
        {
            return new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Offline,
                StatusLine = resolution.Failure ?? "Ölçüm hedefi çözümlenemedi.",
                NetworkKey = network.Key,
                TargetLabel = spec.Describe(),
            };
        }

        var (measurement, endpoint) = await MeasureTargetAsync(network, resolution, cancellationToken)
            .ConfigureAwait(false);
        (network, measurement) = await RepinToRouteAsync(network, measurement, endpoint, cancellationToken)
            .ConfigureAwait(false);
        var path = LatencyPathAnalysis.Describe(measurement);

        return new LatencyOptimizationResult
        {
            Status = measurement.HasRemoteConnectivity
                ? LatencyOptimizationStatus.NeedsDeepTest
                : LatencyOptimizationStatus.Offline,
            StatusLine = LatencyReport.Measurement(network, measurement, path, endpoint, resolution.Notice),
            AdapterName = network.AdapterName ?? network.DisplayName,
            NetworkKey = network.Key,
            After = measurement,
            Path = path,
            TargetLabel = endpoint.Label,
            TargetProtocol = endpoint.ProtocolLabel,
            RouteReferenceOnly = endpoint.RouteReferenceOnly,
            Notices = resolution.Notice is null ? [] : [resolution.Notice],
        };
    }

    /// <summary>
    /// Picks the endpoint that answers, then measures it properly.
    /// </summary>
    /// <remarks>
    /// The survey exists to choose; everything after it uses the one endpoint it chose,
    /// because two measurements of two different addresses cannot be subtracted.
    /// </remarks>
    private async Task<(LatencyMeasurement Measurement, LatencyEndpoint Endpoint)> MeasureTargetAsync(
        NetworkFingerprint network,
        LatencyTargetResolution resolution,
        CancellationToken cancellationToken)
    {
        LatencyMeasurement? best = null;
        LatencyEndpoint? chosen = null;

        foreach (var unresolvedCandidate in resolution.Endpoints)
        {
            var candidate = PrepareEndpoint(unresolvedCandidate);
            var survey = await _probe
                .MeasureAsync(network, _options.Survey.For(candidate), cancellationToken)
                .ConfigureAwait(false);

            if (best is null || (survey.HasRemoteConnectivity && !best.HasRemoteConnectivity))
            {
                best = survey;
                chosen = candidate;
            }

            if (survey.HasRemoteConnectivity)
            {
                break;
            }
        }

        var endpoint = chosen ?? resolution.Endpoints[0];
        if (best is null || !best.HasRemoteConnectivity)
        {
            return (best!, endpoint);
        }

        var measurement = await _probe
            .MeasureAsync(network, _options.Benchmark.For(endpoint), cancellationToken)
            .ConfigureAwait(false);

        return (measurement, endpoint);
    }

    private LatencyEndpoint PrepareEndpoint(LatencyEndpoint endpoint)
    {
        return _probe is GameAwareLatencyProbe game ? game.PrepareEndpoint(endpoint) : endpoint;
    }

    private LatencyTargetResolution PrepareResolution(LatencyTargetResolution resolution)
        => _probe is GameAwareLatencyProbe game ? game.PrepareResolution(resolution) : resolution;

    private async Task<LatencyOptimizationResult> RunForNetworkAsync(
        NetworkFingerprint network,
        bool force,
        CancellationToken callerToken)
    {
        if (!force && string.Equals(_lastNetworkKey, network.Key, StringComparison.Ordinal))
        {
            return Current;
        }

        var operation = CreateOperationCancellation(callerToken);
        var token = operation.Token;

        try
        {
            await _operationGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Forgotten as well as disposed: cancelling it once more is what the next run
            // does first, and on a disposed source that throws before the run has begun.
            ClearOperationCancellation(operation);
            return Current;
        }

        try
        {
            if (!_enabled)
            {
                return Current;
            }

            _requestedNetworkKey = network.Key;

            return await RunGuardedAsync(network, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation can arrive between an apply and its measurement. Restore
            // without the cancelled token before allowing the next network through.
            var restored = await TryRestoreAfterFailureAsync().ConfigureAwait(false);

            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Cancelled,
                StatusLine = restored
                    ? "Ölçüm iptal edildi; uygulanan ağ kartı ayarları geri alındı."
                    : "Ölçüm iptal edildi; bazı ağ kartı ayarları geri yüklenemedi ve geri alma bilgisi saklandı.",
                RestoreFailed = !restored,
                AdapterName = network.AdapterName ?? network.DisplayName,
                NetworkKey = network.Key,
            });
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.failed: düşük gecikme optimizasyonu başarısız ({ex.Message}).");
            var restored = await TryRestoreAfterFailureAsync().ConfigureAwait(false);

            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Failed,
                StatusLine = restored
                    ? $"Optimizasyon başarısız oldu; uygulanan değişiklikler geri alındı. {UserMessages.For(ex)}"
                    : $"Optimizasyon başarısız oldu; bazı ağ kartı ayarları geri yüklenemedi ve geri alma bilgisi saklandı. {UserMessages.For(ex)}",
                RestoreFailed = !restored,
                AdapterName = network.AdapterName ?? network.DisplayName,
                NetworkKey = network.Key,
            });
        }
        finally
        {
            _operationGate.Release();
            ClearOperationCancellation(operation);
        }
    }

    /// <summary>The run itself. The caller owns the gate, the cancellation and the rollback.</summary>
    private async Task<LatencyOptimizationResult> RunGuardedAsync(NetworkFingerprint network, CancellationToken token)
    {
        // A crash or an earlier network must be returned to its exact baseline before a
        // fresh baseline is measured. Never overwrite an unrestorable snapshot with
        // values from another adapter.
        //
        // From here on no network has its settings in place. Coming back to the one that
        // had them must not be mistaken for a repeated notification about it.
        _lastNetworkKey = null;
        Interlocked.Increment(ref _generation);
        if (!await _restorer.RestoreAllAsync(token).ConfigureAwait(false))
        {
            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Failed,
                StatusLine = "Önceki ağ kartı ayarları geri yüklenemedi; yeni optimizasyon güvenlik için başlatılmadı.",
                RestoreFailed = true,
                AdapterName = network.AdapterName ?? network.DisplayName,
                NetworkKey = network.Key,
            });
        }

        if (!network.IsOnline)
        {
            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Offline,
                StatusLine = "Aktif internet bağlantısı bulunamadı.",
                NetworkKey = network.Key,
            });
        }

        SetCurrent(new LatencyOptimizationResult
        {
            Status = LatencyOptimizationStatus.Measuring,
            StatusLine = "Şu anki pingin ölçülüyor…",
            AdapterName = network.AdapterName ?? network.DisplayName,
            NetworkKey = network.Key,
        });

        // The adapter lane is one of several, so its absence is established here and
        // acted on after the target has been measured. Ending the run at this point - as
        // an earlier build did - threw away the connection measurement, the path split
        // and the loaded-lane suggestion, none of which need a driver candidate to be
        // useful, and told the user the feature was unsupported when only one part was.
        var resolution = await _targets.ResolveAsync(Target, token).ConfigureAwait(false);
        resolution = PrepareResolution(resolution);
        if (!resolution.Succeeded)
        {
            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Offline,
                StatusLine = resolution.Failure ?? "Ölçüm hedefi çözümlenemedi; hiçbir ağ kartı ayarı değiştirilmedi.",
                AdapterName = network.AdapterName ?? network.DisplayName,
                NetworkKey = network.Key,
                TargetLabel = Target.Describe(),
                Lanes =
                [
                    Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Blocked,
                        resolution.Failure ?? "Ölçüm hedefi çözümlenemedi."),
                ],
            });
        }

        // One short pass settles which endpoint answers here; every later measurement in
        // this run uses that same pinned endpoint so the numbers can be subtracted.
        _log?.Invoke($"latency.baseline.started: {network.AdapterName ?? network.DisplayName} · ağ {network.Key}");
        var (baseline, endpoint) = await MeasureTargetAsync(network, resolution, token).ConfigureAwait(false);
        (network, baseline) = await RepinToRouteAsync(network, baseline, endpoint, token).ConfigureAwait(false);

        var adapter = await _controller.DetectAsync(network, token).ConfigureAwait(false);
        var adapterUsable = adapter is not null && adapter.IsEligible;
        var adapterName = adapter?.AdapterName ?? network.AdapterName ?? network.DisplayName;
        var benchmark = _options.Benchmark.For(endpoint);

        if (!baseline.HasRemoteConnectivity)
        {
            _log?.Invoke("latency.baseline.completed: uzak uç yanıt vermedi.");
            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Offline,
                StatusLine = "Uzak IP gecikmesi ölçülemedi; hiçbir ağ kartı ayarı değiştirilmedi.",
                AdapterName = adapterName,
                NetworkKey = network.Key,
                Before = baseline,
                TargetLabel = endpoint.Label,
                TargetProtocol = endpoint.ProtocolLabel,
                Lanes =
                [
                    Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Incomplete,
                        $"{endpoint.Label} yanıt vermedi, bu yüzden ölçüm tamamlanamadı."),
                ],
            });
        }

        var path = LatencyPathAnalysis.Describe(baseline);
        _log?.Invoke($"latency.baseline.completed: {LatencyReport.Compact(baseline)} · {path.Bottleneck}");

        // No driver candidate is a fact about one lane. The measurement stands, the path
        // split stands, and the loaded lane is still the thing most likely to help.
        if (!adapterUsable)
        {
            _log?.Invoke("latency.adapter: uygun fiziksel bağdaştırıcı adayı yok; ölçüm yolları açık kalıyor.");

            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Unsupported,
                StatusLine = LatencyReport.NoGain(
                    "Bu bilgisayarda değiştirilebilecek bir ağ kartı ayarı bulunamadı; "
                        + "bağlantı ölçümü ve yük testi kullanılabilir.",
                    baseline,
                    [],
                    path),
                AdapterName = adapterName,
                NetworkKey = network.Key,
                Before = baseline,
                Path = path,
                TargetLabel = endpoint.Label,
                TargetProtocol = endpoint.ProtocolLabel,
                RouteReferenceOnly = endpoint.RouteReferenceOnly,
                Candidates = resolution.Candidates,
                Notices = resolution.Notice is null ? [] : [resolution.Notice],
                Lanes =
                [
                    Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Completed,
                        $"{endpoint.Label} ({endpoint.ProtocolLabel})."),
                    Lane(LatencyLane.AdapterSettings, LatencyLaneState.NotApplicable,
                        "Bu makinede ayarı değiştirilebilecek fiziksel bir ağ kartı bulunamadı."),
                    Lane(LatencyLane.LoadedLatency, LatencyLaneState.Available,
                        path.TrafficGuardApplicable
                            ? "Bir şey gönderirken pingin yükseliyor gibi görünüyor; yük altında test et."
                            : "Yük altındaki gecikme henüz ölçülmedi."),
                ],
            });
        }

        var environment = _environmentSampler.Sample(network);
        var context = LatencyProfileContext.From(
            Target,
            environment,
            loadedEvidence: false,
            qosAvailable: false,
            restartAllowed: Restart.Allowed);

        var ignoreCache = _ignoreCacheOnce;
        _ignoreCacheOnce = false;
        if (ignoreCache)
        {
            _log?.Invoke("latency.profile: kullanıcı yeniden ölçüm istedi; kayıtlı sonuçlar atlanıyor.");
            await RemoveProfileSafelyAsync(network, adapter!).ConfigureAwait(false);
        }

        var gameDisplay = endpoint.ProtocolLabelOverride is not null;
        if (gameDisplay)
        {
            _log?.Invoke("latency.profile: oyun içi RTT kaynağı her çalışmada tam eşli deneyle yeniden ölçülüyor.");
        }

        var profile = ignoreCache || gameDisplay
            ? null
            : await LoadUsableProfileAsync(network, adapter!, context, token).ConfigureAwait(false);

        // A profile verified here, on this adapter, against this driver is worth
        // re-applying rather than re-earning: a full paired benchmark on every logon
        // would spend minutes pinging to reach an answer that is already known. It is
        // still applied through the same snapshot and confirmed against a fresh
        // measurement, and a profile that no longer holds up is deleted on the spot.
        if (profile is { AcceptedProperties.Count: > 0 })
        {
            var replayed = await ReplayProfileAsync(
                network, adapter!, profile, baseline, benchmark, path, endpoint, environment, token).ConfigureAwait(false);

            if (replayed is not null)
            {
                return replayed;
            }

            // The replay only returns null after deleting the profile, so what it said
            // about the candidates it turned down is no longer worth anything either:
            // the full benchmark below starts from every candidate again.
            profile = null;
        }

        var candidates = SelectCandidates(adapter!, profile, endpoint, environment, context);
        if (candidates.Count == 0)
        {
            return Publish(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.NoGain,
                StatusLine = LatencyReport.NoGain(
                    $"Etkin · {adapterName} üzerinde denenecek güvenli bir ayar kalmadı.",
                    baseline,
                    [],
                    path),
                AdapterName = adapterName,
                Lanes =
                [
                    Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Completed,
                        $"{endpoint.Label} ({endpoint.ProtocolLabel})."),
                    Lane(LatencyLane.AdapterSettings, LatencyLaneState.Completed,
                        "Bu sürücüde denenebilecek güvenli bir ayar kalmadı."),
                    Lane(LatencyLane.LoadedLatency, LatencyLaneState.Available,
                        "Yük altındaki gecikme henüz ölçülmedi."),
                ],
                NetworkKey = network.Key,
                Before = baseline,
                After = baseline,
                Path = path,
                TargetLabel = endpoint.Label,
                TargetProtocol = endpoint.ProtocolLabel,
                RouteReferenceOnly = endpoint.RouteReferenceOnly,
                Notices = resolution.Notice is null ? [] : [resolution.Notice],
            });
        }

        return await RunCandidatesAsync(
            network, adapter!, baseline, benchmark, path, candidates, endpoint, environment, context, resolution, token)
            .ConfigureAwait(false);
    }

    private async Task<LatencyOptimizationResult> RunCandidatesAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyMeasurement baseline,
        LatencyProbeRequest benchmark,
        LatencyPathAnalysis path,
        IReadOnlyList<LatencyOptimizationCandidate> candidates,
        LatencyEndpoint endpoint,
        LatencyEnvironment environment,
        LatencyProfileContext context,
        LatencyTargetResolution resolution,
        CancellationToken token)
    {
        var snapshot = new LatencyOptimizationSnapshot
        {
            AdapterId = adapter.AdapterId,
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            CreatedAt = _now(),
            State = LatencyTransactionState.SnapshotCreated,
        };

        var verdicts = new List<LatencyVerdict>();
        var accepted = new List<LatencyOptimizationCandidate>();
        var reference = baseline;
        var notices = new List<string>();
        if (resolution.Notice is not null)
        {
            notices.Add(resolution.Notice);
        }

        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        for (var index = 0; index < candidates.Count; index++)
        {
            token.ThrowIfCancellationRequested();

            if (elapsed.Elapsed > _options.TotalBudget)
            {
                _log?.Invoke(
                    $"latency.run.budget: süre sınırına ulaşıldı; kalan {candidates.Count - index} aday "
                    + "bu turda ölçülmedi.");
                notices.Add($"Süre sınırı nedeniyle {candidates.Count - index} aday bu turda ölçülmedi.");
                break;
            }

            var candidate = candidates[index];

            SetCurrent(new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Optimizing,
                StatusLine = $"Ölçülüyor ({index + 1}/{candidates.Count}) · {candidate.Description}",
                AdapterName = adapter.AdapterName,
                NetworkKey = network.Key,
                Before = baseline,

                // Not "After": mid-run, the last optimised reading belongs to a candidate
                // that may yet be rejected and taken back off. Publishing it as the after
                // value is how a rejected number reached the card in the first place.
                After = null,
                AppliedChanges = [.. accepted.Select(entry => entry.Description)],
                Path = path,
                Verdicts = [.. verdicts],
                TargetLabel = endpoint.Label,
                TargetProtocol = endpoint.ProtocolLabel,
            });

            var plan = new LatencyExperimentPlan
            {
                Network = network,
                Candidate = candidate,
                Probe = benchmark,
                MinimumCycles = _options.MinimumCycles,
                MaximumCycles = _options.MaximumCycles,
                MaximumDiscardedCycles = _options.MaximumLoadRetries,
                Budget = _options.CandidateBudget,
                Seed = _options.Seed + index,
                Evaluation = _options.Evaluation,
                AdaptiveProbeCount = _options.AdaptiveProbeCount,
                Reference = environment,
            };

            var arm = new CandidateArm(this, adapter, snapshot, candidate, network, endpoint, environment);
            var outcome = await _runner.RunAsync(plan, arm, token).ConfigureAwait(false);

            if (outcome.LostConnectivity)
            {
                verdicts.Add(outcome.Verdict);
                _log?.Invoke("latency.rollback.started: NIC değişikliğinden sonra ağ yanıt vermedi.");
                var restored = await _restorer.RestoreAllAsync(CancellationToken.None).ConfigureAwait(false);
                _log?.Invoke(restored ? "latency.rollback.completed" : "latency.rollback.failed");

                if (!restored)
                {
                    return Publish(new LatencyOptimizationResult
                    {
                        Status = LatencyOptimizationStatus.Failed,
                        StatusLine = "Bağlantı denetimi başarısız oldu ve bazı ağ kartı ayarları geri yüklenemedi; "
                            + "geri alma bilgisi saklandı.",
                        RestoreFailed = true,
                        AdapterName = adapter.AdapterName,
                        NetworkKey = network.Key,
                        Before = baseline,
                        Path = path,
                        Verdicts = verdicts,
                    });
                }

                // Remembered, or the next launch would take the connection down once more.
                await SaveProfileAsync(network, adapter, baseline, null, verdicts, path, context, token)
                    .ConfigureAwait(false);

                var recovered = await RemeasureAfterRollbackAsync(network, adapter, benchmark, endpoint, token)
                    .ConfigureAwait(false);

                return Publish(NoGain(
                    adapter,
                    network,
                    baseline,
                    recovered.Measurement,
                    path,
                    verdicts,
                    "Bağlantı denetimi başarısız oldu; özgün ağ kartı ayarları geri yüklendi.",
                    endpoint,
                    notices,
                    recovered.State));
            }

            verdicts.Add(outcome.Verdict);
            _log?.Invoke(outcome.Verdict.Accepted
                ? $"latency.candidate.accepted: {candidate.PropertyName} · {outcome.Verdict.Reason}"
                : $"latency.candidate.rejected: {candidate.PropertyName} · {outcome.Verdict.Reason}");

            if (!outcome.Verdict.Accepted)
            {
                continue;
            }

            // Verified: put it back on and leave it there, so the next candidate is
            // measured against the machine as it will actually be left.
            var kept = await ApplyAndVerifyAsync(adapter, snapshot, candidate, network, endpoint, environment, token)
                .ConfigureAwait(false);

            if (!kept.Applied)
            {
                verdicts[^1] = outcome.Verdict with
                {
                    Outcome = LatencyVerdictOutcome.Rejected,
                    Reason = $"doğrulandıktan sonra kalıcı olarak uygulanamadı: {kept.Reason}",
                };
                continue;
            }

            accepted.Add(candidate);
            reference = outcome.LastOptimised ?? reference;
        }

        if (accepted.Count == 0)
        {
            // Restore rather than clear. Every candidate is put back inside its own
            // cycles, so this is normally a no-op - but clearing a snapshot that still
            // described a value on the adapter would abandon it, and the whole point of
            // the file is that this cannot happen.
            if (!await _restorer.RestoreAllAsync(token).ConfigureAwait(false))
            {
                return Publish(new LatencyOptimizationResult
                {
                    Status = LatencyOptimizationStatus.Failed,
                    StatusLine = "Adaylar elendi ancak bazı ağ kartı ayarları geri yüklenemedi; "
                        + "geri alma bilgisi saklandı.",
                    RestoreFailed = true,
                    AdapterName = adapter.AdapterName,
                    NetworkKey = network.Key,
                    Before = baseline,

                    // A restore that did not finish leaves the adapter part-way between two
                    // states, so no reading taken before it describes the machine now -
                    // neither the candidate's nor the baseline's. The card shows the
                    // recovery it needs to show instead of a number nobody can stand behind.
                    After = null,
                    Current = null,
                    Remeasure = LatencyRemeasureState.Failed,
                    Path = path,
                    Verdicts = verdicts,
                });
            }

            await SaveProfileAsync(network, adapter, baseline, null, verdicts, path, context, token).ConfigureAwait(false);

            // "reference" here is whatever the last candidate measured while it was still
            // applied. That candidate has just been taken back off, so it describes a
            // machine that no longer exists; measuring again is the only way to say what
            // this one reads.
            var settled = await RemeasureAfterRollbackAsync(network, adapter, benchmark, endpoint, token)
                .ConfigureAwait(false);

            return Publish(NoGain(
                adapter,
                network,
                baseline,
                settled.Measurement,
                path,
                verdicts,
                "Bu ağda doğrulanmış bir gecikme iyileşmesi bulunamadı. Özgün ayarlar geri yüklendi.",
                endpoint,
                notices,
                settled.State));
        }

        // Everything accepted is on the adapter now. The whole set is re-measured the
        // same way a single candidate is - alternating original against optimised - so
        // the headline is a paired result rather than one reading taken minutes after
        // the baseline it is compared with.
        await SaveSnapshotAsync(snapshot with { State = LatencyTransactionState.Verifying }, token).ConfigureAwait(false);

        var confirmation = await ConfirmBundleAsync(
            network, adapter, snapshot, accepted, benchmark, endpoint, environment, token).ConfigureAwait(false);

        var final = confirmation.Final;
        if (!confirmation.Confirmed)
        {
            _log?.Invoke("latency.verification.completed: eşli paket doğrulaması uçtan uca kazancı doğrulamadı.");
            _log?.Invoke("latency.rollback.started: son doğrulama geçilemedi.");
            var undone = await _restorer.RestoreAllAsync(CancellationToken.None).ConfigureAwait(false);
            _log?.Invoke(undone ? "latency.rollback.completed" : "latency.rollback.failed");

            if (!undone)
            {
                return Publish(new LatencyOptimizationResult
                {
                    Status = LatencyOptimizationStatus.Failed,
                    StatusLine = "Son doğrulama geçilemedi ve bazı ağ kartı ayarları geri yüklenemedi; "
                        + "geri alma bilgisi saklandı.",
                    RestoreFailed = true,
                    AdapterName = adapter.AdapterName,
                    NetworkKey = network.Key,
                    Before = baseline,
                    After = null,
                    Current = null,
                    Remeasure = LatencyRemeasureState.Failed,
                    Path = path,
                    Verdicts = verdicts,
                });
            }

            await SaveProfileAsync(network, adapter, baseline, null, verdicts, path, context, token).ConfigureAwait(false);

            // Same again for the bundle: "final" was measured with the whole accepted set
            // applied, and the set is no longer applied.
            var afterUndo = await RemeasureAfterRollbackAsync(network, adapter, benchmark, endpoint, token)
                .ConfigureAwait(false);

            return Publish(NoGain(
                adapter,
                network,
                baseline,
                afterUndo.Measurement,
                path,
                verdicts,
                final is null
                    ? "Son doğrulamada bağlantı ölçülemedi; özgün ağ kartı ayarları geri yüklendi."
                    : "Tüm paket birlikte ölçüldüğünde anlamlı bir uçtan uca iyileşme kanıtlanamadı; "
                        + "özgün ağ kartı ayarları geri yüklendi.",
                endpoint,
                notices,
                afterUndo.State));
        }

        _log?.Invoke($"latency.verification.completed: {LatencyReport.Compact(final!)}");

        await SaveSnapshotAsync(
            snapshot with { State = LatencyTransactionState.Committed, PendingProperty = null },
            token).ConfigureAwait(false);

        await SaveProfileAsync(network, adapter, baseline, final, verdicts, path, context, token).ConfigureAwait(false);

        _lastNetworkKey = _requestedNetworkKey ?? network.Key;

        // Per-candidate paired deltas remain in Verdicts for diagnostics. The headline is
        // the confirmation's own paired difference: its two arms alternated, so drift
        // over the run cancels instead of being credited to the settings. The plain
        // start-to-finish difference is reported next to it, and never as a causal claim.
        var improvement = confirmation.Verdict.Delta;
        var drift = LatencyDelta.Between(baseline, final!);
        var applied = accepted.Select(candidate => candidate.Description).ToArray();
        var verified = Stamp(
            final,
            LatencyMeasurementRole.Verification,
            network,
            adapter,
            $"uygulanan: {string.Join(" · ", applied)}");

        _log?.Invoke($"latency.committed: {applied.Length} ayar · median {improvement.MedianMs:F1} ms · p95 {improvement.P95Ms:F1} ms");

        WatchAfterCommit(network, adapter, endpoint, baseline, accepted, path, context);

        return Publish(new LatencyOptimizationResult
        {
            Status = LatencyOptimizationStatus.Active,
            StatusLine = LatencyReport.Verified(adapter.AdapterName, baseline, final!, improvement, applied, path, endpoint),
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            Before = Stamp(baseline, LatencyMeasurementRole.Baseline, network, adapter, "özgün ayarlar"),

            // Kept, so this one does describe the machine as it is now, and it is both the
            // "after" of the comparison and the current reading.
            After = verified,
            Current = verified,
            AppliedChanges = applied,
            Path = path,
            Verdicts = verdicts,
            VerifiedImprovement = improvement,
            BaselineComparison = drift,
            ImprovedMetric = confirmation.Verdict.WinningMetric,

            // Which kind of win, so the card can tell "your ping dropped" from "your
            // connection got steadier" instead of printing both as milliseconds off the
            // ping. The confirmation's own winning metric decides it.
            GainKind = LatencyComparison.KindOfMetric(confirmation.Verdict.WinningMetric),
            Lanes =
            [
                Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Completed,
                    $"{endpoint.Label} ({endpoint.ProtocolLabel})."),
                Lane(LatencyLane.AdapterSettings, LatencyLaneState.Completed,
                    $"{applied.Length} ayar ölçüldü, doğrulandı ve uygulandı."),
                Lane(LatencyLane.LoadedLatency, LatencyLaneState.Available,
                    "Yük altındaki gecikme henüz ölçülmedi."),
            ],
            TargetLabel = endpoint.Label,
            TargetProtocol = endpoint.ProtocolLabel,
            RouteReferenceOnly = endpoint.RouteReferenceOnly,
            Notices = notices,
        });
    }

    /// <summary>
    /// Re-measures the whole accepted set against the machine's own original state.
    /// </summary>
    /// <remarks>
    /// Runs through the same experiment machinery as a single candidate, with the
    /// "candidate" being every accepted change at once. That gives the bundle the same
    /// alternating order, the same settling and the same validity checks, and it means
    /// the number the user is shown was measured minutes after the baseline only in the
    /// sense that both halves were.
    /// </remarks>
    private async Task<BundleConfirmation> ConfirmBundleAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyOptimizationSnapshot snapshot,
        IReadOnlyList<LatencyOptimizationCandidate> accepted,
        LatencyProbeRequest benchmark,
        LatencyEndpoint endpoint,
        LatencyEnvironment environment,
        CancellationToken token)
    {
        // The experiment expects to start from the original state, and the accepted set
        // is currently applied, so it is taken off first and put back at the end.
        foreach (var candidate in accepted.AsEnumerable().Reverse())
        {
            await RestoreCandidateAndTrimAsync(snapshot, candidate, token).ConfigureAwait(false);
        }

        var bundle = new LatencyOptimizationCandidate
        {
            Kind = LatencySettingKind.AdvancedProperty,
            PropertyName = "bundle",
            Description = string.Join(" · ", accepted.Select(candidate => candidate.Description)),
            CpuSensitive = accepted.Any(candidate => candidate.CpuSensitive),
            Descriptor = new InterventionDescriptor
            {
                Id = "bundle",
                Title = "Kabul edilen tüm değişiklikler",
                Mechanism = "Tek tek kabul edilen ayarların tamamı birlikte.",
                SettlingTime = accepted.Max(candidate => candidate.Descriptor.SettlingTime),
            },
        };

        var finalProbe = endpoint.ProtocolLabelOverride is null
            ? benchmark
            : benchmark.Widened(60);

        var plan = new LatencyExperimentPlan
        {
            Network = network,
            Candidate = bundle,
            Probe = finalProbe,
            MinimumCycles = endpoint.ProtocolLabelOverride is null
                ? _options.MinimumCycles
                : Math.Max(4, _options.MinimumCycles),
            MaximumCycles = endpoint.ProtocolLabelOverride is null
                ? _options.MaximumCycles
                : Math.Max(4, _options.MaximumCycles),
            MaximumDiscardedCycles = _options.MaximumLoadRetries,
            Budget = endpoint.ProtocolLabelOverride is null
                ? _options.CandidateBudget
                : TimeSpan.FromMinutes(12),
            Seed = _options.Seed,
            Evaluation = _options.Evaluation,
            AdaptiveProbeCount = _options.AdaptiveProbeCount,
            Reference = environment,
        };

        var arm = new BundleArm(this, adapter, snapshot, accepted, network, endpoint, environment);
        var outcome = await _runner.RunAsync(plan, arm, token).ConfigureAwait(false);

        if (!outcome.Verdict.Accepted)
        {
            return new BundleConfirmation(false, outcome.LastOptimised, outcome.Verdict);
        }

        // Confirmed: put the set back on and leave it there.
        foreach (var candidate in accepted)
        {
            var reapplied = await ApplyAndVerifyAsync(adapter, snapshot, candidate, network, endpoint, environment, token)
                .ConfigureAwait(false);

            if (!reapplied.Applied)
            {
                return new BundleConfirmation(
                    false,
                    outcome.LastOptimised,
                    outcome.Verdict with
                    {
                        Outcome = LatencyVerdictOutcome.NotMeasured,
                        Cause = reapplied.Cause,
                        Reason = $"doğrulandıktan sonra kalıcı olarak uygulanamadı: {reapplied.Reason}",
                    });
            }
        }

        return new BundleConfirmation(true, outcome.LastOptimised, outcome.Verdict);
    }

    /// <summary>
    /// What the independent confirmation established, including its own paired delta.
    /// </summary>
    /// <remarks>
    /// The verdict travels back with the measurement because the verdict is where the
    /// causal number lives. Its <see cref="LatencyVerdict.Delta"/> is the mean of the
    /// confirmation's own alternating cycles - baseline against optimised, minutes apart
    /// in both directions - which is the only difference here that the settings can be
    /// said to have caused.
    /// </remarks>
    private readonly record struct BundleConfirmation(
        bool Confirmed,
        LatencyMeasurement? Final,
        LatencyVerdict Verdict);

    /// <summary>Applies and restores one candidate, with the snapshot kept in step.</summary>
    private sealed class CandidateArm : ILatencyExperimentArm
    {
        private readonly LatencyOptimizer _owner;
        private readonly AdapterLatencyCapability _adapter;
        private readonly LatencyOptimizationSnapshot _snapshot;
        private readonly LatencyOptimizationCandidate _candidate;
        private readonly NetworkFingerprint _network;
        private readonly LatencyEndpoint _endpoint;
        private readonly LatencyEnvironment? _reference;

        public CandidateArm(
            LatencyOptimizer owner,
            AdapterLatencyCapability adapter,
            LatencyOptimizationSnapshot snapshot,
            LatencyOptimizationCandidate candidate,
            NetworkFingerprint network,
            LatencyEndpoint endpoint,
            LatencyEnvironment? reference)
        {
            _owner = owner;
            _adapter = adapter;
            _snapshot = snapshot;
            _candidate = candidate;
            _network = network;
            _endpoint = endpoint;
            _reference = reference;
        }

        public Task<LatencyArmOutcome> ApplyAsync(CancellationToken cancellationToken = default)
            => _owner.ApplyAndVerifyAsync(_adapter, _snapshot, _candidate, _network, _endpoint, _reference, cancellationToken);

        public Task RestoreAsync(CancellationToken cancellationToken = default)
            => _owner.RestoreCandidateAndTrimAsync(_snapshot, _candidate, cancellationToken);

        public async Task<bool> IsUsableAsync(CancellationToken cancellationToken = default)
        {
            var connectivity = await _owner._probe
                .CheckConnectivityAsync(_network, _endpoint.Address.ToString(), cancellationToken)
                .ConfigureAwait(false);

            return connectivity.IsUsable;
        }
    }

    /// <summary>Applies and restores the whole accepted set as one unit.</summary>
    private sealed class BundleArm : ILatencyExperimentArm
    {
        private readonly LatencyOptimizer _owner;
        private readonly AdapterLatencyCapability _adapter;
        private readonly LatencyOptimizationSnapshot _snapshot;
        private readonly IReadOnlyList<LatencyOptimizationCandidate> _candidates;
        private readonly NetworkFingerprint _network;
        private readonly LatencyEndpoint _endpoint;
        private readonly LatencyEnvironment? _reference;

        public BundleArm(
            LatencyOptimizer owner,
            AdapterLatencyCapability adapter,
            LatencyOptimizationSnapshot snapshot,
            IReadOnlyList<LatencyOptimizationCandidate> candidates,
            NetworkFingerprint network,
            LatencyEndpoint endpoint,
            LatencyEnvironment? reference)
        {
            _owner = owner;
            _adapter = adapter;
            _snapshot = snapshot;
            _candidates = candidates;
            _network = network;
            _endpoint = endpoint;
            _reference = reference;
        }

        public async Task<LatencyArmOutcome> ApplyAsync(CancellationToken cancellationToken = default)
        {
            foreach (var candidate in _candidates)
            {
                var applied = await _owner
                    .ApplyAndVerifyAsync(_adapter, _snapshot, candidate, _network, _endpoint, _reference, cancellationToken)
                    .ConfigureAwait(false);

                if (!applied.Applied)
                {
                    return applied;
                }
            }

            return LatencyArmOutcome.Success;
        }

        public async Task RestoreAsync(CancellationToken cancellationToken = default)
        {
            foreach (var candidate in _candidates.AsEnumerable().Reverse())
            {
                await _owner.RestoreCandidateAndTrimAsync(_snapshot, candidate, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<bool> IsUsableAsync(CancellationToken cancellationToken = default)
        {
            var connectivity = await _owner._probe
                .CheckConnectivityAsync(_network, _endpoint.Address.ToString(), cancellationToken)
                .ConfigureAwait(false);

            return connectivity.IsUsable;
        }
    }

    /// <summary>
    /// Records the original value, then writes the new one.
    /// </summary>
    /// <remarks>
    /// In that order, always. A crash between the two leaves a snapshot describing a
    /// change that was never made, and undoing that is a write of the value the adapter
    /// already holds. Writing first and recording afterwards would lose a real change.
    /// </remarks>
    private async Task<LatencyArmOutcome> ApplyAndVerifyAsync(
        AdapterLatencyCapability adapter,
        LatencyOptimizationSnapshot snapshot,
        LatencyOptimizationCandidate candidate,
        NetworkFingerprint network,
        LatencyEndpoint endpoint,
        LatencyEnvironment? reference,
        CancellationToken token)
    {
        var captured = candidate.ToSnapshot(adapter);
        snapshot.Settings.Add(captured);

        await SaveSnapshotAsync(
            snapshot with { State = LatencyTransactionState.CandidateApplied, PendingProperty = candidate.PropertyName },
            token).ConfigureAwait(false);

        var applied = await _controller
            .ApplyAsync(adapter, candidate, Restart, token)
            .ConfigureAwait(false);

        if (applied.IsEffective)
        {
            // A restart changes more than the keyword: the interface can come back on a
            // different route or associated to a different access point, and measuring
            // that against a baseline taken before would be comparing two networks.
            var moved = applied.RestartPerformed
                ? await DescribePostRestartProblemAsync(network, endpoint, reference, token).ConfigureAwait(false)
                : null;

            if (moved is null)
            {
                // The operational answer for this keyword is logged next to the state, so
                // a support log shows what the stack said rather than only what we did.
                var reported = applied.Operational.ForKeyword(candidate.PropertyName) switch
                {
                    true => " · işletim sistemi: etkin",
                    false => " · işletim sistemi: etkin değil",
                    null => string.Empty,
                };

                _log?.Invoke(
                    $"latency.candidate.applied: {candidate.PropertyName} · {applied.Describe()}{reported}"
                    + (applied.RestartPerformed ? " (bağdaştırıcı yeniden başlatıldı)" : string.Empty));
                return LatencyArmOutcome.Success;
            }

            _log?.Invoke($"latency.candidate.skipped: {candidate.PropertyName} · {moved}");
            await RestoreCandidateAndTrimAsync(snapshot, candidate, token).ConfigureAwait(false);
            return LatencyArmOutcome.Failed(moved, LatencyOutcomeCause.EnvironmentChanged);
        }

        var reason = applied.Describe();
        _log?.Invoke($"latency.candidate.skipped: {candidate.PropertyName} · {reason}");
        await RestoreCandidateAndTrimAsync(snapshot, candidate, token).ConfigureAwait(false);
        return LatencyArmOutcome.Failed(reason, applied.Cause);
    }

    /// <summary>
    /// Whether the machine that came back from a restart is still the one being measured.
    /// </summary>
    /// <returns>Null when everything checks out; otherwise what failed, for the report.</returns>
    /// <remarks>
    /// The adapter identity and the link itself are checked inside the controller, which
    /// re-finds the interface by GUID and requires an address and a default route before
    /// it reports anything. What is checked here is everything above that: the same
    /// interface index, the same first hop, the same access point, and the target still
    /// answering. Any of those changing means the later measurements belong to a
    /// different experiment.
    /// </remarks>
    private async Task<string?> DescribePostRestartProblemAsync(
        NetworkFingerprint network,
        LatencyEndpoint endpoint,
        LatencyEnvironment? reference,
        CancellationToken token)
    {
        var current = _environmentSampler.Sample(network);

        if (reference is not null)
        {
            if (reference.InterfaceIndex != current.InterfaceIndex)
            {
                return "yeniden başlatmadan sonra farklı bir arabirim etkin oldu";
            }

            if (Moved(reference.RouteHash, current.RouteHash))
            {
                return "yeniden başlatmadan sonra ilk atlama değişti";
            }

            if (Moved(reference.AccessPointHash, current.AccessPointHash))
            {
                return "yeniden başlatmadan sonra farklı bir erişim noktasına bağlanıldı";
            }
        }

        var connectivity = await _probe
            .CheckConnectivityAsync(network, endpoint.Address.ToString(), token)
            .ConfigureAwait(false);

        if (!connectivity.RemoteReachable)
        {
            return "yeniden başlatmadan sonra ölçüm hedefine ulaşılamadı";
        }

        return null;

        static bool Moved(string? first, string? second)
            => first is not null && second is not null && !string.Equals(first, second, StringComparison.Ordinal);
    }

    private async Task RestoreCandidateAndTrimAsync(
        LatencyOptimizationSnapshot snapshot,
        LatencyOptimizationCandidate candidate,
        CancellationToken cancellationToken)
    {
        var setting = snapshot.Settings.LastOrDefault(entry =>
            string.Equals(entry.PropertyName, candidate.PropertyName, StringComparison.OrdinalIgnoreCase));

        if (setting is null)
        {
            return;
        }

        var outcome = await _controller.RestoreAsync(setting, cancellationToken).ConfigureAwait(false);
        if (!LatencySnapshotRestorer.IsTerminal(outcome))
        {
            throw new InvalidOperationException($"'{setting.PropertyName}' özgün değerine geri alınamadı ({outcome}).");
        }

        snapshot.Settings.Remove(setting);

        if (snapshot.IsEmpty)
        {
            await _snapshots.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await SaveSnapshotAsync(
                snapshot with { State = LatencyTransactionState.CandidateApplied, PendingProperty = null },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private Task SaveSnapshotAsync(LatencyOptimizationSnapshot snapshot, CancellationToken cancellationToken)
        => _snapshots.SaveAsync(snapshot, cancellationToken);

    private async Task<bool> TryRestoreAfterFailureAsync()
    {
        try
        {
            _log?.Invoke("latency.rollback.started: hata veya iptal sonrası geri yükleme.");
            var restored = await _restorer.RestoreAllAsync(CancellationToken.None).ConfigureAwait(false);
            _log?.Invoke(restored ? "latency.rollback.completed" : "latency.rollback.failed");
            return restored;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.rollback.failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The saved result for this exact network, adapter, driver and target, if there is one.
    /// </summary>
    /// <remarks>
    /// All of them have to match, and the answer has to be recent. A different adapter, a
    /// driver update, a different game server or a month-old result is treated as unknown
    /// and measured again, because a setting proved on an Ethernet card says nothing about
    /// the Wi-Fi one next to it, and a setting proved against one server says nothing
    /// about the route to another.
    /// </remarks>
    private async Task<LatencyProfile?> LoadUsableProfileAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyProfileContext context,
        CancellationToken token)
    {
        if (!_options.UseProfileCache)
        {
            return null;
        }

        var profile = await _profiles.FindAsync(network.Key, adapter.AdapterId, token).ConfigureAwait(false);
        if (profile is null)
        {
            return null;
        }

        if (!profile.Matches(network.Key, adapter, context) || !profile.IsFresh(_now()))
        {
            _log?.Invoke("latency.profile: kayıtlı sonuç bu bağdaştırıcı/sürücü/hedef için geçersiz; yeniden ölçülecek.");
            return null;
        }

        return profile;
    }

    /// <summary>Drops candidates a matching, still-current profile already turned down.</summary>
    private IReadOnlyList<LatencyOptimizationCandidate> SelectCandidates(
        AdapterLatencyCapability adapter,
        LatencyProfile? profile,
        LatencyEndpoint endpoint,
        LatencyEnvironment environment,
        LatencyProfileContext context)
    {
        var candidates = adapter.BuildSafeCandidates(CandidateContextFor(adapter, endpoint, environment));

        if (candidates.Count == 0 || profile is null)
        {
            return candidates;
        }

        // A rejection is never re-proved, only obeyed, so it expires far sooner than an
        // acceptance and only holds while the conditions it was reached under still do.
        if (!profile.RejectionsUsable(_now(), context))
        {
            _log?.Invoke("latency.profile: eski elemeler bu koşullar için geçerli değil; adaylar yeniden ölçülecek.");
            return candidates;
        }

        var rejected = new HashSet<string>(profile.RejectedProperties, StringComparer.OrdinalIgnoreCase);
        var remaining = candidates.Where(candidate => !rejected.Contains(candidate.PropertyName)).ToArray();

        if (remaining.Length != candidates.Count)
        {
            _log?.Invoke(
                $"latency.profile: {candidates.Count - remaining.Length} aday bu ağda daha önce ölçülüp elendiği için atlandı.");
        }

        return remaining;
    }

    private static LatencyCandidateContext CandidateContextFor(
        AdapterLatencyCapability adapter,
        LatencyEndpoint endpoint,
        LatencyEnvironment environment) => new()
        {
            Scope = ScopeOf(endpoint.Protocol),
            ApplicationScope = ScopeOf(endpoint.ApplicationProtocol ?? endpoint.Protocol),
            Power = environment.Power,
            IsWireless = adapter.AdapterType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211,
            AllowPowerCost = environment.Power != PowerSource.Battery,
            IncludeThroughputSensitive = false,
        };

    private static LatencyTrafficScope ScopeOf(LatencyProtocol protocol) => protocol switch
    {
        LatencyProtocol.Tcp or LatencyProtocol.TcpEStats or LatencyProtocol.MinecraftStatus => LatencyTrafficScope.Tcp,
        LatencyProtocol.Udp => LatencyTrafficScope.Udp,
        _ => LatencyTrafficScope.Icmp,
    };

    /// <summary>
    /// Re-pins a reading to the adapter the chosen endpoint's traffic actually leaves by.
    /// </summary>
    /// <remarks>
    /// The survey and its benchmark run against whichever adapter the caller handed in,
    /// which on a multi-homed machine - a VPN, a second card, a tethered phone - need not
    /// be the one carrying the game. Only once an endpoint is pinned can the route table
    /// name that adapter, and a reading taken against a different one has to be retaken:
    /// every later number in the run is subtracted from it. When the route names the
    /// adapter that was already measured, which is the ordinary case, the reading stands.
    /// Re-measuring then would buy nothing and cost a second full benchmark - which is
    /// what the quick test used to spend on every single run.
    /// </remarks>
    private async Task<(NetworkFingerprint Network, LatencyMeasurement Measurement)> RepinToRouteAsync(
        NetworkFingerprint network,
        LatencyMeasurement measurement,
        LatencyEndpoint endpoint,
        CancellationToken token)
    {
        var routed = RouteNetworkFor(endpoint, network);
        if (string.Equals(routed.AdapterId, network.AdapterId, StringComparison.OrdinalIgnoreCase))
        {
            return (network, measurement);
        }

        _log?.Invoke(
            $"latency.route: {endpoint.Label} trafiği {routed.AdapterName ?? routed.DisplayName} üzerinden gidiyor; "
                + "ölçüm o bağdaştırıcıda yenileniyor.");

        var remeasured = await _probe
            .MeasureAsync(routed, _options.Benchmark.For(endpoint), token)
            .ConfigureAwait(false);

        return (routed, remeasured);
    }

    private NetworkFingerprint RouteNetworkFor(LatencyEndpoint endpoint, NetworkFingerprint fallback)
    {
        if (!_routeLookupAvailable)
        {
            return fallback;
        }

        try
        {
            var routed = _captureRoute(endpoint.Address, endpoint.LocalEndpoint?.Address);
            return routed.IsOnline ? routed : fallback;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.route: oyun hedefinin bağdaştırıcısı çözülemedi ({ex.Message}); mevcut bağdaştırıcı kullanılıyor.");
            return fallback;
        }
    }

    /// <summary>
    /// Re-applies a previously verified profile and freshly proves it is still beneficial.
    /// </summary>
    /// <returns>The published result, or null to fall through to a full benchmark.</returns>
    private async Task<LatencyOptimizationResult?> ReplayProfileAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyProfile profile,
        LatencyMeasurement baseline,
        LatencyProbeRequest benchmark,
        LatencyPathAnalysis path,
        LatencyEndpoint endpoint,
        LatencyEnvironment environment,
        CancellationToken token)
    {
        var wanted = new HashSet<string>(profile.AcceptedProperties, StringComparer.OrdinalIgnoreCase);
        var candidates = adapter.BuildSafeCandidates(CandidateContextFor(adapter, endpoint, environment))
            .Where(candidate => wanted.Contains(candidate.PropertyName))
            .ToArray();

        // The driver no longer offers what the profile is about, so it describes a
        // machine that does not exist any more.
        if (candidates.Length != wanted.Count)
        {
            _log?.Invoke("latency.profile: kayıtlı ayarlar bu sürücüde artık mevcut değil; baştan ölçülecek.");
            await _profiles.RemoveAsync(network.Key, adapter.AdapterId, token).ConfigureAwait(false);
            return null;
        }

        SetCurrent(new LatencyOptimizationResult
        {
            Status = LatencyOptimizationStatus.Optimizing,
            StatusLine = $"Bu ağda daha önce doğrulanan {candidates.Length} ayar yeniden uygulanıyor…",
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            Before = baseline,
            Path = path,
        });

        var snapshot = new LatencyOptimizationSnapshot
        {
            AdapterId = adapter.AdapterId,
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            CreatedAt = _now(),
            State = LatencyTransactionState.SnapshotCreated,
        };

        foreach (var candidate in candidates)
        {
            var replayApplied = await ApplyAndVerifyAsync(
                adapter, snapshot, candidate, network, endpoint, environment, token).ConfigureAwait(false);

            if (!replayApplied.Applied)
            {
                var restored = await _restorer.RestoreAllAsync(CancellationToken.None).ConfigureAwait(false);
                if (!restored)
                {
                    await RemoveProfileSafelyAsync(network, adapter).ConfigureAwait(false);
                    return Publish(ProfileRollbackFailure(network, adapter, baseline, path));
                }

                await RemoveProfileSafelyAsync(network, adapter).ConfigureAwait(false);
                return null;
            }
        }

        await SaveSnapshotAsync(snapshot with { State = LatencyTransactionState.Verifying }, token).ConfigureAwait(false);

        var connectivity = await _probe
            .CheckConnectivityAsync(network, endpoint.Address.ToString(), token)
            .ConfigureAwait(false);

        var confirmation = connectivity.IsUsable
            ? await _probe.MeasureAsync(network, benchmark, token).ConfigureAwait(false)
            : null;

        var cpuSensitive = candidates.Any(candidate => candidate.CpuSensitive);
        if (confirmation is null
            || !LatencyComparison.ConfirmsMeaningfulImprovement(baseline, confirmation, cpuSensitive))
        {
            _log?.Invoke("latency.profile: kayıtlı ayarlar bu oturumda anlamlı kazanç göstermedi; geri alınıp baştan ölçülecek.");
            var restored = await _restorer.RestoreAllAsync(CancellationToken.None).ConfigureAwait(false);
            if (!restored)
            {
                await RemoveProfileSafelyAsync(network, adapter).ConfigureAwait(false);
                return Publish(ProfileRollbackFailure(network, adapter, baseline, path));
            }

            await RemoveProfileSafelyAsync(network, adapter).ConfigureAwait(false);
            return null;
        }

        await SaveSnapshotAsync(
            snapshot with { State = LatencyTransactionState.Committed, PendingProperty = null },
            token).ConfigureAwait(false);

        _lastNetworkKey = _requestedNetworkKey ?? network.Key;
        var applied = candidates.Select(candidate => candidate.Description).ToArray();

        // A replay re-applies a profile that a paired experiment verified on an earlier
        // run and checks it still beats a fresh baseline. That check is a single
        // before/after reading, not an alternating experiment, so it is reported as the
        // baseline comparison it is. The causal claim belongs to the run that earned it.
        var improvement = LatencyDelta.Between(baseline, confirmation);
        var refreshedProfile = profile with
        {
            VerifiedAt = _now(),
            Baseline = LatencySummary.From(baseline),
            Optimized = LatencySummary.From(confirmation),
            Bottleneck = path.Bottleneck,
        };

        await SaveReplayedProfileSafelyAsync(refreshedProfile, token).ConfigureAwait(false);
        _log?.Invoke($"latency.profile.replayed: {applied.Length} ayar yeniden uygulandı ve doğrulandı.");

        WatchAfterCommit(network, adapter, endpoint, baseline, candidates, path, profile.Context);

        return Publish(new LatencyOptimizationResult
        {
            Status = LatencyOptimizationStatus.Active,
            StatusLine = LatencyReport.Replayed(adapter.AdapterName, baseline, confirmation, improvement, applied, path, endpoint),
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            Before = baseline,
            After = confirmation,
            AppliedChanges = applied,
            Path = path,
            BaselineComparison = improvement,
            Lanes =
            [
                Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Completed,
                    $"{endpoint.Label} ({endpoint.ProtocolLabel})."),
                Lane(LatencyLane.AdapterSettings, LatencyLaneState.Completed,
                    $"Bu ağda daha önce doğrulanan {applied.Length} ayar yeniden uygulandı ve kontrol edildi."),
                Lane(LatencyLane.LoadedLatency, LatencyLaneState.Available,
                    "Yük altındaki gecikme henüz ölçülmedi."),
            ],
            TargetLabel = endpoint.Label,
            TargetProtocol = endpoint.ProtocolLabel,
            RouteReferenceOnly = endpoint.RouteReferenceOnly,
        });
    }

    private void WatchAfterCommit(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyEndpoint endpoint,
        LatencyMeasurement baseline,
        IReadOnlyList<LatencyOptimizationCandidate> applied,
        LatencyPathAnalysis path,
        LatencyProfileContext context)
    {
        var generation = Volatile.Read(ref _generation);
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var wait in _options.ChecksAfterCommit)
                {
                    await _delay(wait, CancellationToken.None).ConfigureAwait(false);
                    if (_disposed || generation != Volatile.Read(ref _generation))
                    {
                        return;
                    }

                    if (!await AnswersAsync(network, endpoint).ConfigureAwait(false))
                    {
                        await UndoAfterLossAsync(generation, network, adapter, endpoint, baseline, applied, path, context)
                            .ConfigureAwait(false);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"latency.watch: bağlantı denetimi yarıda kaldı ({ex.Message}).");
            }
        });
    }

    /// <summary>Whether the target or, for one that has gone quiet, a public address answers.</summary>
    private async Task<bool> AnswersAsync(NetworkFingerprint network, LatencyEndpoint endpoint)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                await _delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            }

            foreach (var address in new[] { endpoint.Address.ToString(), "1.1.1.1", "8.8.8.8" })
            {
                var answer = await _probe.CheckConnectivityAsync(network, address, CancellationToken.None)
                    .ConfigureAwait(false);
                if (answer.RemoteReachable)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Takes the kept settings back after the connection stopped working under them.
    /// </summary>
    /// <remarks>
    /// An outage of the line looks the same at first, and taking the settings back does no
    /// harm in it. They are only blamed, and left out for the next days, when the connection
    /// returns without them.
    /// </remarks>
    private async Task UndoAfterLossAsync(
        int generation,
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyEndpoint endpoint,
        LatencyMeasurement baseline,
        IReadOnlyList<LatencyOptimizationCandidate> applied,
        LatencyPathAnalysis path,
        LatencyProfileContext context)
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || generation != Volatile.Read(ref _generation))
            {
                return;
            }

            Interlocked.Increment(ref _generation);
            _log?.Invoke("latency.rollback.started: ayarlar kaldıktan sonra internet yanıt vermedi.");
            var restored = await _restorer.RestoreAllAsync(CancellationToken.None).ConfigureAwait(false);
            _log?.Invoke(restored ? "latency.rollback.completed" : "latency.rollback.failed");

            await _delay(_options.RollbackSettleDelay, CancellationToken.None).ConfigureAwait(false);
            var blamed = await AnswersAsync(network, endpoint).ConfigureAwait(false);
            var verdicts = applied.Select(candidate => new LatencyVerdict
            {
                Outcome = LatencyVerdictOutcome.Rejected,
                Cause = LatencyOutcomeCause.ConnectivityLost,
                PropertyName = candidate.PropertyName,
                Description = candidate.Description,
                Reason = "ayar kaldıktan sonra bağlantı koptu",
                Cycles = 0,
            }).ToArray();

            if (blamed)
            {
                await SaveProfileAsync(network, adapter, baseline, null, verdicts, path, context, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                // The line itself is down. When it is back the settings may be tried again.
                _lastNetworkKey = null;
            }

            Publish(new LatencyOptimizationResult
            {
                Status = restored ? LatencyOptimizationStatus.NoGain : LatencyOptimizationStatus.Failed,
                StatusLine = restored
                    ? "İnternet yanıt vermeyince ağ kartı ayarları kendiliğinden geri alındı."
                    : "İnternet yanıt vermiyor ve bazı ağ kartı ayarları geri yüklenemedi; geri alma bilgisi saklandı.",
                RestoreFailed = !restored,
                AdapterName = adapter.AdapterName,
                NetworkKey = network.Key,
                Before = baseline,
                Path = path,
                Verdicts = blamed ? verdicts : [],
            });
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private LatencyOptimizationResult ProfileRollbackFailure(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyMeasurement baseline,
        LatencyPathAnalysis path) => new()
        {
            Status = LatencyOptimizationStatus.Failed,
            StatusLine = "Kayıtlı profil doğrulanamadı ve bazı ağ kartı ayarları geri yüklenemedi; "
                + "geri alma bilgisi saklandı ve yeni ölçüm başlatılmadı.",
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            Before = baseline,
            Path = path,
        };

    private async Task RemoveProfileSafelyAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter)
    {
        try
        {
            await _profiles.RemoveAsync(network.Key, adapter.AdapterId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.profile: geçersiz kayıt silinemedi ({ex.Message}).");
        }
    }

    private async Task SaveReplayedProfileSafelyAsync(LatencyProfile profile, CancellationToken token)
    {
        try
        {
            await _profiles.SaveAsync(profile, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.profile: yeniden doğrulanan kayıt yenilenemedi ({ex.Message}).");
        }
    }

    /// <summary>A setting that took the connection down is left alone like one that lost.</summary>
    private static bool KeepsOut(LatencyOutcomeCause cause)
        => cause.IsPerformanceEvidence() || cause == LatencyOutcomeCause.ConnectivityLost;

    private async Task SaveProfileAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyMeasurement baseline,
        LatencyMeasurement? optimized,
        IReadOnlyList<LatencyVerdict> verdicts,
        LatencyPathAnalysis path,
        LatencyProfileContext context,
        CancellationToken token)
    {
        try
        {
            await _profiles.SaveAsync(
                new LatencyProfile
                {
                    NetworkKey = network.Key,
                    AdapterId = adapter.AdapterId,
                    AdapterName = adapter.AdapterName,
                    CapabilityFingerprint = adapter.CapabilityFingerprint,
                    VerifiedAt = _now(),
                    AcceptedProperties = [.. verdicts.Where(v => v.Accepted).Select(v => v.PropertyName)],

                    // Only a completed experiment may stop a candidate being tried again.
                    // Everything else - awaiting permission, unsupported, out of budget,
                    // cancelled, network moved - is recorded separately, for the report,
                    // and never consulted when candidates are chosen.
                    RejectedProperties =
                    [
                        .. verdicts
                            .Where(v => !v.Accepted && KeepsOut(v.Cause))
                            .Select(v => v.PropertyName),
                    ],
                    Unmeasured =
                    [
                        .. verdicts
                            .Where(v => !v.Accepted && !KeepsOut(v.Cause))
                            .Select(v => new LatencyUnmeasuredEntry
                            {
                                PropertyName = v.PropertyName,
                                Cause = v.Cause,
                            }),
                    ],
                    Baseline = LatencySummary.From(baseline),
                    Optimized = optimized is null ? null : LatencySummary.From(optimized),
                    Bottleneck = path.Bottleneck,
                    Context = context,
                },
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The profile is a cache. Losing it costs one re-measurement, never a result.
            _log?.Invoke($"latency.profile: sonuç kaydedilemedi ({ex.Message}).");
        }
    }

    /// <summary>
    /// Measures the connection again once a rollback has put the settings back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the fix for the card that reported a rejected candidate's number as the
    /// user's current ping. The old code handed the pre-rollback reading to
    /// <see cref="LatencyOptimizationResult.After"/>, and the status view rendered that as
    /// the idle ping - so a candidate that measured five percent worse, was correctly
    /// rejected and was correctly taken back off still left "+5%" on screen as the state
    /// the user had been left in.
    /// </para>
    /// <para>
    /// A rolled-back run is a run whose answer is "nothing changed", and the only honest
    /// way to say what the connection reads is to read it. Failure is reported as failure:
    /// <see cref="LatencyRemeasureState.Failed"/> and no number, never the previous one
    /// copied forward.
    /// </para>
    /// <para>
    /// It honours cancellation and carries its own budget, and both matter. This runs while
    /// the run still holds the latency gate, so anything it waits on is also waiting for
    /// the user's next instruction - and the instruction that gets here first is usually
    /// "off". An uncancellable benchmark on this path made turning the mode off take as
    /// long as the run it was meant to stop, which is the very thing the switch was fixed
    /// to avoid. A cancelled run therefore does not re-measure at all: it says it could
    /// not, which is true, and gets out of the way.
    /// </para>
    /// </remarks>
    private async Task<(LatencyMeasurement? Measurement, LatencyRemeasureState State)> RemeasureAfterRollbackAsync(
        NetworkFingerprint network,
        AdapterLatencyCapability adapter,
        LatencyProbeRequest benchmark,
        LatencyEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke("latency.remeasure.skipped: çalışma iptal edildi; yeniden ölçüm yapılmadı.");
            return (null, LatencyRemeasureState.Failed);
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_options.RemeasureBudget);
        var token = budget.Token;

        try
        {
            if (_options.RollbackSettleDelay > TimeSpan.Zero)
            {
                await _delay(_options.RollbackSettleDelay, token).ConfigureAwait(false);
            }

            var connectivity = await _probe
                .CheckConnectivityAsync(network, endpoint.Address.ToString(), token)
                .ConfigureAwait(false);

            if (!connectivity.IsUsable)
            {
                _log?.Invoke("latency.remeasure.failed: geri almadan sonra hedefe ulaşılamadı.");
                return (null, LatencyRemeasureState.Failed);
            }

            var measurement = await _probe
                .MeasureAsync(network, benchmark, token)
                .ConfigureAwait(false);

            if (measurement is null || !measurement.HasRemoteConnectivity)
            {
                _log?.Invoke("latency.remeasure.failed: geri almadan sonra ölçüm alınamadı.");
                return (null, LatencyRemeasureState.Failed);
            }

            _log?.Invoke($"latency.remeasure.completed: {LatencyReport.Compact(measurement)}");
            return (
                Stamp(measurement, LatencyMeasurementRole.PostRollback, network, adapter, "özgün ayarlar"),
                LatencyRemeasureState.Completed);
        }
        catch (OperationCanceledException)
        {
            // Either the user stopped the run or the budget ran out. Both mean the same
            // thing to the card: there is no fresh reading, and it must not invent one.
            _log?.Invoke("latency.remeasure.failed: yeniden ölçüm tamamlanamadı.");
            return (null, LatencyRemeasureState.Failed);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.remeasure.failed: {ex.Message}");
            return (null, LatencyRemeasureState.Failed);
        }
    }

    /// <summary>Records what a reading is for, and the conditions it was taken under.</summary>
    /// <remarks>
    /// Stamped here rather than in the probe: the probe measures a link and has no idea
    /// whether the settings in force are a candidate under test, an accepted set or the
    /// user's own. That is the run's knowledge, and it is exactly the knowledge the card
    /// needed and did not have.
    /// </remarks>
    private static LatencyMeasurement? Stamp(
        LatencyMeasurement? measurement,
        LatencyMeasurementRole role,
        NetworkFingerprint network,
        AdapterLatencyCapability? adapter = null,
        string settingsState = "") => measurement is null
        ? null
        : measurement with
        {
            Role = role,
            NetworkKey = network.Key,
            AdapterName = adapter?.AdapterName ?? measurement.AdapterName,
            SettingsState = settingsState.Length > 0 ? settingsState : measurement.SettingsState,
        };

    /// <summary>
    /// A run that finished with nothing applied.
    /// </summary>
    /// <remarks>
    /// <paramref name="current"/> is what the connection reads now, with the original
    /// settings back - never the candidate reading that caused the rollback. It is null
    /// when no fresh reading could be taken, and <paramref name="remeasure"/> says which
    /// of those it is. <see cref="LatencyOptimizationResult.After"/> stays null throughout:
    /// there is no "after" when nothing was kept.
    /// </remarks>
    private static LatencyOptimizationResult NoGain(
        AdapterLatencyCapability adapter,
        NetworkFingerprint network,
        LatencyMeasurement before,
        LatencyMeasurement? current,
        LatencyPathAnalysis path,
        IReadOnlyList<LatencyVerdict> verdicts,
        string headline,
        LatencyEndpoint? endpoint = null,
        IReadOnlyList<string>? notices = null,
        LatencyRemeasureState remeasure = LatencyRemeasureState.NotNeeded) => new()
        {
            Status = LatencyOptimizationStatus.NoGain,
            StatusLine = LatencyReport.NoGain(headline, current ?? before, verdicts, path),
            Lanes =
            [
                Lane(LatencyLane.TargetMeasurement, LatencyLaneState.Completed,
                    endpoint is null
                        ? "Bağlantı ölçüldü."
                        : $"{endpoint.Label} ({endpoint.ProtocolLabel})."),
                Lane(
                    LatencyLane.AdapterSettings,
                    verdicts.Any(verdict => verdict.Cause.IsPerformanceEvidence())
                        ? LatencyLaneState.Completed
                        : LatencyLaneState.Incomplete,
                    DescribeAdapterLane(verdicts)),
                Lane(LatencyLane.LoadedLatency, LatencyLaneState.Available,
                    "Yük altındaki gecikme henüz ölçülmedi."),
            ],
            AdapterName = adapter.AdapterName,
            NetworkKey = network.Key,
            Before = before,

            // Nothing was kept, so there is no "after". What the connection reads now is a
            // separate question with a separate answer, and possibly no answer at all.
            After = null,
            Current = current,
            Remeasure = remeasure,
            Path = path,
            Verdicts = verdicts,
            TargetLabel = endpoint?.Label ?? string.Empty,
            TargetProtocol = endpoint?.ProtocolLabel ?? string.Empty,
            RouteReferenceOnly = endpoint?.RouteReferenceOnly ?? false,
            Notices = notices ?? [],
        };

    private static LatencyLaneReport Lane(LatencyLane lane, LatencyLaneState state, string detail)
        => new() { Lane = lane, State = state, Detail = detail };

    /// <summary>
    /// What the adapter lane actually did, counted rather than summarised as "no gain".
    /// </summary>
    /// <remarks>
    /// A run where four candidates were measured and none helped and a run where four
    /// candidates were skipped for want of consent both used to read "no improvement
    /// found". They call for opposite next steps, so the counts are separated.
    /// </remarks>
    private static string DescribeAdapterLane(IReadOnlyList<LatencyVerdict> verdicts)
    {
        if (verdicts.Count == 0)
        {
            return "Hiçbir ayar ölçülmedi.";
        }

        var measured = verdicts.Count(verdict => verdict.Cause.IsPerformanceEvidence());
        var awaiting = verdicts.Count(verdict => verdict.Cause == LatencyOutcomeCause.AwaitingPermission);
        var unmeasured = verdicts.Count - measured;

        var parts = new List<string>();
        if (measured > 0)
        {
            parts.Add($"{measured} ayar ölçüldü, kazanç çıkmadı");
        }

        if (awaiting > 0)
        {
            parts.Add($"{awaiting} ayar izin verilmediği için denenemedi");
        }

        if (unmeasured - awaiting > 0)
        {
            parts.Add($"{unmeasured - awaiting} ayar ölçülemedi");
        }

        return parts.Count == 0 ? "Hiçbir ayar ölçülmedi." : string.Join(" · ", parts) + ".";
    }

    private LatencyOptimizationResult Publish(LatencyOptimizationResult result)
    {
        SetCurrent(result);
        return result;
    }

    private void SetCurrent(LatencyOptimizationResult result)
    {
        Current = result;
        Changed?.Invoke(result);
    }

    private CancellationTokenSource CreateOperationCancellation(CancellationToken callerToken)
    {
        lock (_cancellationGate)
        {
            _operationCancellation?.Cancel();
            var lifetimeToken = _lifetime?.Token ?? CancellationToken.None;
            _operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, lifetimeToken);
            return _operationCancellation;
        }
    }

    private void CancelActiveOperation()
    {
        lock (_cancellationGate)
        {
            _operationCancellation?.Cancel();
        }
    }

    private void ClearOperationCancellation(CancellationTokenSource operation)
    {
        lock (_cancellationGate)
        {
            if (ReferenceEquals(_operationCancellation, operation))
            {
                _operationCancellation = null;
            }
        }

        operation.Dispose();
    }

    private void OnNetworkChanged(NetworkFingerprint network)
    {
        if (!_enabled || _disposed)
        {
            return;
        }

        _log?.Invoke($"latency.network.changed: '{network.DisplayName}' ({network.Key}); ölçüm yeniden başlatılıyor.");

        CancelActiveOperation();
        _ = Task.Run(async () =>
        {
            try
            {
                await RunForNetworkAsync(network, force: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"latency.network.changed: sonraki ölçüm başarısız ({ex.Message}).");
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await StopAndRestoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Disposal is the last chance to put the adapter back, but throwing here
            // would take the shutdown path down with it and strand everything after.
            // The snapshot survives, so the next launch recovers.
            _log?.Invoke($"latency.rollback.failed: kapatma sırasında geri yükleme tamamlanamadı ({ex.Message}).");
        }
        finally
        {
            _disposed = true;
            _lifetime?.Dispose();
            _operationCancellation?.Dispose();
            _operationGate.Dispose();
        }
    }
}

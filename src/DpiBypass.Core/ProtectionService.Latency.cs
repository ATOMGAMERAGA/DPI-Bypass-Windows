using DpiBypass.Core.Apps;
using DpiBypass.Core.Config;
using DpiBypass.Core.Diagnostics;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Logging;
using DpiBypass.Core.MobileHotspot;
using DpiBypass.Core.Network;
using DpiBypass.Core.Vodafone;

namespace DpiBypass.Core;

/// <content>Ping Düşürme: measuring, applying and undoing latency settings.</content>
public sealed partial class ProtectionService
{
    /// <summary>
    /// Turns the mode on or off, running the full pass under the same gate as every
    /// other latency operation.
    /// </summary>
    /// <remarks>
    /// The gate matters as much here as anywhere. This path starts a paired benchmark
    /// that writes adapter settings, and it used to take no gate at all - so a quick test
    /// or a deep test started at the same moment measured a link whose driver settings
    /// were being changed underneath it, and each run's snapshot could undo the other's.
    /// Rapid on/off is the same story: the second call has to wait for the first to
    /// finish putting the machine back.
    /// </remarks>
    public async Task<LatencyOptimizationResult> SetLowLatencyModeAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        Settings.LowLatencyMode = enabled;
        ReportSave(_store.Save(Settings), "ayarlar");
        Changed?.Invoke();

        // Off means stop, not "queue behind whatever is already going". A paired benchmark
        // runs for minutes, and without this the switch sat on and busy for all of them
        // before anything was put back - which reads as the switch being ignored. The run
        // in flight restores what it applied on its way out, and the restore below then
        // makes sure of it.
        if (enabled)
        {
            _smartQueue?.Start();
        }
        else
        {
            CancelLatencyRun();
            if (_smartQueue is not null)
            {
                await _smartQueue.StopAsync().ConfigureAwait(false);
            }
        }

        await _latencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var run = BeginLatencyRun(cancellationToken);

        try
        {
            if (enabled)
            {
                ApplyLatencyPreferences();

                if (Settings.Latency.TargetKind == LatencyTargetKind.Application)
                {
                    await StartFlowObserverAsync(run.Token).ConfigureAwait(false);
                }

                return PublishLatency(
                    await _latencyOptimizer.StartAsync(run.Token).ConfigureAwait(false),
                    run.Generation);
            }

            // Restoring runs on the caller's token only. A user who switches the mode off
            // wants their original settings back, and abandoning that half way through
            // leaves the adapter holding values nobody chose.
            var stopped = await _latencyOptimizer.StopAndRestoreAsync(cancellationToken).ConfigureAwait(false);
            stopped = await SweepPoliciesAsync(stopped, cancellationToken).ConfigureAwait(false);
            await StopFlowObserverAsync().ConfigureAwait(false);
            return PublishLatency(stopped, run.Generation);
        }
        finally
        {
            await ReleaseFlowObserverAsync().ConfigureAwait(false);
            EndLatencyRun(run);
            _latencyGate.Release();
        }
    }

    /// <summary>Starts a cancellable, stamped latency run. The caller owns the gate.</summary>
    private LatencyRun BeginLatencyRun(CancellationToken callerToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        _latencyRunCancellation = source;
        var generation = Interlocked.Increment(ref _latencyRunGeneration);
        Changed?.Invoke();
        return new LatencyRun(source, generation);
    }

    private void EndLatencyRun(LatencyRun run)
    {
        if (ReferenceEquals(_latencyRunCancellation, run.Source))
        {
            _latencyRunCancellation = null;
        }

        run.Source.Dispose();
        SettleLatencyResult();
        ReleaseIdleLatencyResources();
        Changed?.Invoke();
    }

    /// <summary>
    /// Hands back what a finished latency run was holding only for its own sake.
    /// </summary>
    /// <remarks>
    /// The screen reader's OCR engine is the expensive one: a four megabyte model that
    /// becomes tens of megabytes of native allocations, loaded on the first frame of a
    /// VALORANT measurement and, until now, never let go of again. Runs are minutes
    /// apart at best and usually hours, so holding it between them is the app sitting in
    /// the notification area with a language model resident for nothing.
    /// </remarks>
    private void ReleaseIdleLatencyResources() => _valorantLatency?.ReleaseIdleResources();

    /// <summary>One latency operation: its cancellation source and its stamp.</summary>
    private readonly record struct LatencyRun(CancellationTokenSource Source, int Generation)
    {
        public CancellationToken Token => Source.Token;
    }

    /// <summary>The quick test: idle latency to the chosen target, changing nothing.</summary>
    public async Task<LatencyOptimizationResult> TestLatencyAsync(CancellationToken cancellationToken = default)
    {
        await _latencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var run = BeginLatencyRun(cancellationToken);

        try
        {
            ShowTestRunning(LatencyOptimizationStatus.QuickTesting, "Hızlı test çalışıyor…");

            if (Settings.Latency.TargetKind == LatencyTargetKind.Application)
            {
                await StartFlowObserverAsync(run.Token).ConfigureAwait(false);
            }

            var result = await _latencyOptimizer
                .TestAsync(Settings.Latency.ToSpec(), run.Token)
                .ConfigureAwait(false);

            return PublishLatency(result, run.Generation);
        }
        finally
        {
            await ReleaseFlowObserverAsync().ConfigureAwait(false);
            EndLatencyRun(run);
            _latencyGate.Release();
        }
    }

    /// <summary>
    /// The deep test: latency while the link is genuinely busy, and the Traffic Guard.
    /// </summary>
    /// <remarks>
    /// Runs only when the user asks, because it needs them to start a real transfer.
    /// Nothing is sent by the application; see <see cref="ObservedLoadExperiment"/>.
    /// </remarks>
    public async Task<LatencyOptimizationResult> RunLoadedLatencyTestAsync(CancellationToken cancellationToken = default)
    {
        await _latencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _loadedLatencyBusy = true;

        // This test is about the line as it is, so nothing may be holding it meanwhile.
        if (_smartQueue is not null)
        {
            _smartQueue.Suspended = true;
        }

        // The user's own cancel button and the caller's token are both honoured, and the
        // source is disposed in the finally so a cancelled run cannot leave the card
        // showing a stop button that does nothing.
        var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loadedLatencyCancellation = run;
        _latencyRunCancellation = run;
        var generation = Interlocked.Increment(ref _latencyRunGeneration);

        try
        {
            PublishLatencyStage(new LoadedLaneProgress
            {
                Stage = LoadedLaneStage.VerifyingTarget,
                Title = LoadedLaneProgress.TitleFor(LoadedLaneStage.VerifyingTarget),
                Instruction = string.Empty,
            });

            ShowTestRunning(LatencyOptimizationStatus.LoadTesting, "Derin test başlatılıyor…");

            // Started here rather than at launch: the observer exists for this run and is
            // closed with it, so nothing is watching connections while nobody asked.
            await StartFlowObserverAsync(run.Token).ConfigureAwait(false);


            var result = await _loadedLatency.RunAsync(
                new LoadedLaneRequest
                {
                    Target = Settings.Latency.ToSpec(),
                    RunTrafficGuard = Settings.Latency.TrafficGuardEnabled,
                    BulkApplication = Settings.Latency.TrafficGuardApplication,
                    GuardMode = Settings.Latency.GuardMode,
                    Capacity = Settings.Latency.ToCapacity(),
                },
                run.Token).ConfigureAwait(false);

            return PublishLatency(result, generation);
        }
        finally
        {
            await ReleaseFlowObserverAsync().ConfigureAwait(false);

            _loadedLatencyBusy = false;
            if (_smartQueue is not null)
            {
                _smartQueue.Suspended = false;
            }

            _loadedLatencyCancellation = null;

            if (ReferenceEquals(_latencyRunCancellation, run))
            {
                _latencyRunCancellation = null;
            }

            run.Dispose();
            SettleLatencyResult();
            ReleaseIdleLatencyResources();
            _latencyGate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Stops a running deep test. The run itself puts everything back.</summary>
    public void CancelLoadedLatencyTest() => CancelLatencyRun();

    /// <summary>
    /// Stops whichever latency run is in flight, of any kind.
    /// </summary>
    /// <remarks>
    /// Every latency path restores what it changed on cancellation, so this is safe from
    /// any of them: the optimizer rolls its snapshot back and the loaded lane sweeps its
    /// own QoS policies. Cancelling is a state the user chose, not a failure.
    /// </remarks>
    public void CancelLatencyRun()
    {
        var run = _latencyRunCancellation;
        if (run is { IsCancellationRequested: false })
        {
            AppLog.Info("latency.cancelled: kullanıcı çalışan gecikme işlemini durdurdu.");
            run.Cancel();
        }
    }

    private async Task StartFlowObserverAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _flowObserver.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not fatal: the run reports what it therefore cannot establish rather than
            // producing a result it has no evidence for.
            AppLog.Info($"latency.flow: gözlem başlatılamadı ({ex.Message}).");
        }
    }

    /// <summary>
    /// Closes the observer unless the idle lane still needs it.
    /// </summary>
    /// <remarks>
    /// An application target is re-resolved on every network change, and the flow layer
    /// cannot report a connection created before the handle opened - so closing it while
    /// the mode is on and pointed at an application would mean the next run rediscovers
    /// nothing. Any other target has no use for it and it is closed.
    /// </remarks>
    private async Task ReleaseFlowObserverAsync()
    {
        if (Settings.LowLatencyMode && Settings.Latency.TargetKind == LatencyTargetKind.Application)
        {
            return;
        }

        await StopFlowObserverAsync().ConfigureAwait(false);
    }

    private async Task StopFlowObserverAsync()
    {
        try
        {
            await _flowObserver.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Info($"latency.flow: gözlem durdurulamadı ({ex.Message}).");
        }
    }

    private void PublishLatencyStage(LoadedLaneProgress progress)
    {
        lock (_latencyStageGate)
        {
            _latencyStage = progress;
        }

        LatencyStageChanged?.Invoke(progress);
    }

    /// <summary>Programs holding a live remote connection, for the target picker.</summary>
    /// <remarks>
    /// Reads the connection table and the process list, both of which take long enough to
    /// be noticed on a UI thread, so it is deliberately asynchronous.
    /// </remarks>
    public Task<IReadOnlyList<string>> ListConnectedProcessesAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<string>>(() =>
        {
            var names = new SortedSet<string>(
                new WindowsProcessEndpointProvider(AppLog.InfoSink).ConnectedProcesses(),
                StringComparer.OrdinalIgnoreCase);

            AddRunning(names, "VALORANT-Win64-Shipping");
            AddRunning(names, "javaw");
            AddRunning(names, "java");
            return [.. names];
        }, cancellationToken);

    private static void AddRunning(ISet<string> names, string processName)
    {
        System.Diagnostics.Process[] processes = [];
        try
        {
            processes = System.Diagnostics.Process.GetProcessesByName(processName);
            if (processes.Length > 0)
            {
                names.Add(processName);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // A process can exit while the list is being read.
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private LatencyOptimizationResult Working(LatencyOptimizationStatus status, string line) => new()
    {
        Status = status,
        StatusLine = line,
        AdapterName = Network.AdapterName ?? Network.DisplayName,
        NetworkKey = Network.Key,
        TargetLabel = Settings.Latency.ToSpec().Describe(),
    };

    /// <summary>What the user has to do for the deep test to have anything to measure.</summary>
    public string LatencyLoadInstruction(LoadDirection direction) => _loadedLatency.Instruction(direction);

    /// <summary>Applications currently running that the Traffic Guard could pace.</summary>
    /// <remarks>
    /// The same list the target picker uses. A QoS match condition is only as good as the
    /// name in it, so the guard's application is chosen from processes that exist rather
    /// than typed.
    /// </remarks>
    public Task<IReadOnlyList<string>> ListBulkApplicationsAsync(CancellationToken cancellationToken = default)
        => ListConnectedProcessesAsync(cancellationToken);

    /// <summary>Measures again from scratch, ignoring any saved answer for this network.</summary>
    public async Task<LatencyOptimizationResult> RetestLatencyAsync(CancellationToken cancellationToken = default)
    {
        await _latencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var run = BeginLatencyRun(cancellationToken);

        try
        {
            if (Settings.Latency.TargetKind == LatencyTargetKind.Application)
            {
                await StartFlowObserverAsync(run.Token).ConfigureAwait(false);
            }

            var result = await _latencyOptimizer
                .RetestAsync(NetworkFingerprint.Capture(), run.Token)
                .ConfigureAwait(false);

            return PublishLatency(result, run.Generation);
        }
        finally
        {
            await ReleaseFlowObserverAsync().ConfigureAwait(false);
            EndLatencyRun(run);
            _latencyGate.Release();
        }
    }

    /// <summary>Applies a new latency target and persists it.</summary>
    public void SetLatencyPreferences(LatencyPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        var targetChanged = !string.Equals(
            Settings.Latency.ToSpec().CacheKey,
            preferences.ToSpec().CacheKey,
            StringComparison.Ordinal)
            || Settings.Latency.ValorantRttRegion != preferences.ValorantRttRegion;

        Settings.Latency = preferences;
        ReportSave(_store.Save(Settings), "ayarlar");
        ApplyLatencyPreferences();

        // A run already measuring the old target is now measuring the wrong thing, so its
        // result is retired before it can be published under the new heading.
        if (targetChanged)
        {
            Interlocked.Increment(ref _latencyRunGeneration);
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Pushes the saved target and restart consent onto the optimizer before a run.
    /// </summary>
    /// <remarks>
    /// Both are read afresh here rather than captured once, because a user can withdraw
    /// restart consent between runs and the next run has to honour that, and because the
    /// remote-session half of the answer can change without any setting changing.
    /// </remarks>
    private void ApplyLatencyPreferences()
    {
        _latencyOptimizer.Target = Settings.Latency.ToSpec();
        _latencyOptimizer.Restart = Settings.Latency.ToRestartPolicy();
        if (_valorantLatency is not null)
        {
            _valorantLatency.Region = Settings.Latency.ValorantRttRegion is { IsValid: true } region
                ? region
                : null;
        }
    }

    public void SetValorantCaptureRegion(ScreenCaptureRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        if (!region.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(region));
        }

        SetLatencyPreferences(Settings.Latency with { ValorantRttRegion = region });
        ClearLatencyProfiles();
    }

    /// <summary>
    /// Puts every latency change back: adapter properties and this app's QoS policies.
    /// </summary>
    /// <remarks>
    /// The policy sweep runs whatever the snapshot says, because a policy created by a
    /// build that crashed before it could record one would otherwise outlive every other
    /// trace of this feature.
    /// </remarks>
    public async Task<LatencyOptimizationResult> RestoreLatencyAsync(CancellationToken cancellationToken = default)
    {
        var result = await _latencyOptimizer.RestoreAsync(cancellationToken).ConfigureAwait(false);
        return PublishLatency(await SweepPoliciesAsync(result, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Takes our send limits off, and lets the result say so when one would not go.</summary>
    private async Task<LatencyOptimizationResult> SweepPoliciesAsync(
        LatencyOptimizationResult result,
        CancellationToken cancellationToken)
    {
        var sweep = await _loadedLatency.SweepOwnedPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return sweep.IsClean
            ? result
            : result with
            {
                Status = LatencyOptimizationStatus.Failed,
                StatusLine = $"Gönderim hızın hâlâ sınırlı olabilir: {sweep.Failure} \"Ayarları geri al\" ile yeniden dene.",
                RestoreFailed = true,
            };
    }

    /// <summary>
    /// Deletes every saved per-network latency result.
    /// </summary>
    /// <remarks>
    /// The file is a cache and nothing else, so removing it costs one re-measurement and
    /// can never leave a machine in a changed state. Anything actually applied lives in
    /// the snapshot, which this does not touch.
    /// </remarks>
    public bool ClearLatencyProfiles()
    {
        try
        {
            if (!File.Exists(AppPaths.LatencyProfilesFile))
            {
                return false;
            }

            File.Delete(AppPaths.LatencyProfilesFile);
            AppLog.Info("latency.profile: kayıtlı sonuçlar kullanıcı isteğiyle silindi.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"latency.profile: kayıtlı sonuçlar silinemedi ({ex.Message}).");
            return false;
        }
    }

    private LatencyOptimizationResult? _testRunning;
    private LatencyOptimizationResult? _beforeTest;

    /// <summary>Says a test is running, remembering what was on screen before it.</summary>
    private void ShowTestRunning(LatencyOptimizationStatus status, string line)
    {
        _beforeTest = _latencyResult;
        _testRunning = Working(status, line);
        PublishLatency(_testRunning);
    }

    /// <summary>
    /// Takes "a test is running" down when the test ended without a result of its own:
    /// stopped by the user, or measuring a target that has been changed since.
    /// </summary>
    private void SettleLatencyResult()
    {
        if (_testRunning is not null && ReferenceEquals(_latencyResult, _testRunning))
        {
            _latencyResult = _beforeTest!;
        }

        _testRunning = null;
        _beforeTest = null;
    }

    private LatencyOptimizationResult PublishLatency(LatencyOptimizationResult result)
    {
        _latencyResult = result;
        Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// Publishes a result only if the run that produced it is still the current one.
    /// </summary>
    /// <remarks>
    /// A run started against one target and finishing after the user picked another must
    /// not overwrite the card: the numbers would be real, and they would be filed under a
    /// heading naming a target they say nothing about. The result is still returned to
    /// the caller, which is what awaited it and can decide for itself.
    /// </remarks>
    private LatencyOptimizationResult PublishLatency(LatencyOptimizationResult result, int generation)
    {
        if (Volatile.Read(ref _latencyRunGeneration) != generation)
        {
            AppLog.Info("latency.stale: sonuç geldiğinde hedef değişmişti; ekrana yazılmadı.");
            return result;
        }

        return PublishLatency(result);
    }
}

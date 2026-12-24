using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DpiBypass.Core.Config;
using DpiBypass.Core.Engine;
using DpiBypass.Core.MobileHotspot;
using DpiBypass.Core.Network;
using DpiBypass.Core.Network.Latency;
using DpiBypass.Core.SocialAccess;

namespace DpiBypass.Core.Ipc;

/// <summary>User-process facade. It never constructs the driver-owning service.</summary>
public sealed partial class RemoteProtectionClient
{
    private readonly Func<CancellationToken, Task<ProtectionRpcClient>> _connect;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _snapshotGate = new();
    private ProtectionRpcClient? _rpc;
    private Task? _updates;
    private ProtectionSnapshot _snapshot;
    private AppSettings _lastSettings;
    private byte[] _lastSettingsDocument = [];
    private long _eventSequence;
    private bool _disposed;
    private volatile bool _connectionLost;
    /// <summary>Consecutive status polls that may fail before the helper is declared gone.</summary>
    private const int SnapshotFailureLimit = 3;
    private const string EngineUnavailable = "Koruma motoru beklenmedik şekilde kapandı. Korumayı yeniden açınca kendini toparlar.";
    private readonly bool _isolatedUiTest;
    private volatile bool _live = true;
    private CancellationTokenSource? _watch;

    /// <summary>How often the counters on screen are refreshed while somebody can see them.</summary>
    private const int LiveInterval = 1000;

    /// <summary>
    /// How long a quiet engine is left alone while the window is in the notification area.
    /// </summary>
    /// <remarks>
    /// Not a delay on news: anything that changes is answered at once. This only bounds how
    /// long a pipe is held open with nothing to say.
    /// </remarks>
    private const int BackgroundInterval = 30_000;

    /// <summary>
    /// Whether anybody can see the numbers. Off, the engine is asked only for news.
    /// </summary>
    public bool Live
    {
        get => _live;
        set
        {
            if (_live == value) return;
            _live = value;
            // Coming back on screen: do not wait out a watch that was started for the tray.
            if (value) try { Volatile.Read(ref _watch)?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
    private Task _saving = Task.CompletedTask;
    private WindowsSocialRuntime? _social;
    public AppSettings Settings { get; }

    public RemoteProtectionClient(Func<CancellationToken, Task<ProtectionRpcClient>> connect, AppSettings? settings = null, bool isolatedUiTest = false)
    {
        _connect = connect;
        _isolatedUiTest = isolatedUiTest;
        Settings = settings ?? new ConfigStore().Load();
        _lastSettings = Clone(Settings);
        var latency = new LatencyOptimizationResult { Status = LatencyOptimizationStatus.Disabled, StatusLine = "Ölçülmedi" };
        _snapshot = new()
        {
            Settings = Settings, Network = new(), Isp = IspCatalog.Unknown, Strategy = StrategyLibrary.Default,
            LearnedDomains = [], LatencyResult = latency, LatencyStatus = LatencyStatusView.From(false, latency),
            ProtectedHosts = BlockedSiteCatalog.All.Concat(Settings.ExtraDomains).Except(Settings.ExcludedDomains, StringComparer.OrdinalIgnoreCase).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            LunarAdBlock = new(Settings.BlockLunarAds, false, false, 0, "Motor henüz bağlanmadı"),
            LatencyStage = LoadedLaneProgress.Off, HotspotView = HotspotStatusView.Empty,
            HotspotStatus = new(false, false, false, 0, "Bilinmeyen ağ", "-", null, null),
            ThroughputCostBytes = Diagnostics.StrategyTuner.DefaultThroughputCostBytes,
        };
    }

    public WindowsSocialRuntime SocialExperiments => _social ??= new WindowsSocialRuntime(new RemoteStrategies(this),
        Settings.SocialAccess, () => State is ProtectionState.Running or ProtectionState.Degraded && !IsFilterDown,
        host => CanProtectHost(host, "chrome.exe"), host => CanProtectHost(host, "DpiBypass.exe"));

    /// <summary>How many times somebody has answered "no" to the permission prompt.</summary>
    private int _refusals;

    /// <param name="refusals">
    /// How many refusals there had been when this was asked for. One answer is enough for
    /// everything that was already waiting for it: at start-up that is several things, and
    /// each used to put the same question up again. Zero means never ask a second time,
    /// which is right for a setting being saved behind the user's back.
    /// </param>
    private async Task<ProtectionRpcClient> ConnectionAsync(CancellationToken token, int refusals)
    {
        // A helper that is known to be gone fails at once. Trying its pipe again cost every
        // later click a five second connect timeout on the UI thread - a frozen window
        // after the helper had already said goodbye - and a silent new UAC launch is
        // exactly what the update loop below promises never to do.
        if (_connectionLost) throw new InvalidOperationException(EngineUnavailable);
        if (_rpc is not null) return _rpc;
        if (_disposed || _isolatedUiTest) throw new ObjectDisposedException(nameof(RemoteProtectionClient));
        await _connectionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_rpc is not null) return _rpc;
            if (_refusals != refusals) throw new InvalidOperationException(PermissionDeclined);
            try
            {
                _rpc = await _connect(token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message == PermissionDeclined)
            {
                Interlocked.Increment(ref _refusals);
                throw;
            }

            _updates = Task.Run(UpdateLoopAsync);
            if (_saveFailedHere) SaveSettingsWithoutBlockingWindow();
            return _rpc;
        }
        finally { _connectionGate.Release(); }
    }

    private const string PermissionDeclined = "PERMISSION_DECLINED";

    /// <summary>
    /// Starts a new helper in place of one that is gone, because the user asked for
    /// protection and there is nothing else that could give it to them.
    /// </summary>
    /// <returns>Whether there was one to replace.</returns>
    private async Task<bool> ReviveAsync(CancellationToken token)
    {
        if (!_connectionLost) return false;
        await _connectionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_connectionLost) return false;
            _rpc = null;

            // A new helper counts from one. Kept, the old numbers would make everything it
            // says look like something already heard.
            lock (_snapshotGate)
            {
                _snapshot = _snapshot with { Sequence = 0 };
                Interlocked.Exchange(ref _eventSequence, 0);
            }

            _connectionLost = false;
        }
        finally { _connectionGate.Release(); }

        try
        {
            await ConnectionAsync(token, Volatile.Read(ref _refusals)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _connectionLost = true;
            throw;
        }

        return true;
    }

    /// <summary>
    /// Protection on. If the engine had died, everything it was doing besides comes back too.
    /// </summary>
    private async Task StartReviving(CancellationToken token)
    {
        var revived = await ReviveAsync(token).ConfigureAwait(false);
        await CallAsync(nameof(StartAsync), [], token).ConfigureAwait(false);
        if (!revived) return;

        _ = Quietly(() => CallAsync(nameof(StartIndependentFeaturesAsync), [], _stopping.Token));
        _ = Quietly(() => CallAsync(nameof(RunStartupHotspotCheckAsync), [], _stopping.Token));

        static async Task Quietly(Func<Task> work)
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception) { /* The switches of both show whether they are on. */ }
        }
    }

    private async Task UpdateLoopAsync()
    {
        var failures = 0;
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await WatchOnceAsync().ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { return; }
            catch (Exception) when (++failures < SnapshotFailureLimit)
            {
                // One poll that collided with a busy pipe or a reply that could not be
                // written is not a dead helper. Declaring it lost on the first miss told
                // the user to restart an engine that was still running fine.
                try { await Task.Delay(500 * failures, _stopping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            catch (Exception)
            {
                // A missing helper is never replaced with a local engine or a silent new UAC launch.
                _connectionLost = true;
                try
                {
                    if (_social is not null) await _social.Coordinator.StopAsync("ENGINE_UNAVAILABLE").ConfigureAwait(false);
                }
                catch (Exception) { /* The engine is gone either way; the state below must still be published. */ }
                lock (_snapshotGate)
                    _snapshot = _snapshot with { State = ProtectionState.Stopped, StatusDetail = EngineUnavailable };
                Changed?.Invoke();
                return;
            }
        }
    }

    private async Task WatchOnceAsync()
    {
        var live = _live;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        Volatile.Write(ref _watch, watch);
        if (live != _live) return;
        try
        {
            if (live)
            {
                Accept(await _rpc!.SendAsync(Request("__snapshot", []), watch.Token).ConfigureAwait(false));
                await Task.Delay(LiveInterval, watch.Token).ConfigureAwait(false);
                return;
            }

            // A floor under the pace: a sweep reports many times a second, and nobody is looking.
            await Task.Delay(LiveInterval, watch.Token).ConfigureAwait(false);
            var request = Request("__watch", [BackgroundInterval]);
            using var release = watch.Token.Register(() => _ = CancelRequestAsync(_rpc!, request.Id));
            Accept(await _rpc!.SendAsync(request, watch.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!_stopping.IsCancellationRequested) { }
        finally { Volatile.Write(ref _watch, null); }
    }

    private ProtectionRequest Request(string method, object?[] arguments) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Method = method, AfterEvent = Interlocked.Read(ref _eventSequence),
        Arguments = arguments.Select(a => JsonSerializer.SerializeToElement(a, a?.GetType() ?? typeof(object), ProtectionWireJson.Options)).ToArray(),
        Settings = method == nameof(SaveSettings) ? Clone(Settings) : null,
    };
    private async Task<ProtectionResponse> InvokeAsync(string method, object?[] arguments, CancellationToken token)
    {
        var refusals = Volatile.Read(ref _refusals);

        // A queued network-settings save may first roll back Alpha. Its rollback
        // RPC must not wait for the save task that is awaiting that same rollback.
        if (method is not (nameof(TryAcquireExperiment) or nameof(TryWriteExperiment)
            or nameof(TryReleaseExperiment) or nameof(CanProtectHost)))
            await _saving.WaitAsync(token).ConfigureAwait(false);
        if (_social is not null && (InvalidatesSocialContext(method)
            || method == nameof(SaveSettings) && (Settings.DnsMode != _lastSettings.DnsMode || Settings.Scope != _lastSettings.Scope)))
            await _social.Coordinator.StopAsync("CONTEXT_CHANGED").ConfigureAwait(false);
        var rpc = await ConnectionAsync(token, refusals).ConfigureAwait(false);
        var request = Request(method, arguments);
        using var registration = token.Register(() => _ = CancelRequestAsync(rpc, request.Id));
        var response = await rpc.SendAsync(request, token).ConfigureAwait(false);
        Accept(response);
        if (!response.Ok) throw new InvalidOperationException(response.Error ?? "HELPER_OPERATION_FAILED");
        return response;
    }
    private async Task CancelRequestAsync(ProtectionRpcClient rpc, string id)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.SendAsync(Request("__cancel", [id]), deadline.Token).ConfigureAwait(false);
        }
        catch (Exception) { }
    }
    private static bool InvalidatesSocialContext(string method) => method is nameof(StopAsync) or nameof(ApplyScope)
        or nameof(ApplyManualStrategy) or nameof(ApplyManualIsp) or nameof(ApplyQuicSetting) or nameof(OnSystemResumed);

    /// <summary>
    /// Sends a fire-and-forget setting change in order, without making the caller wait.
    /// </summary>
    /// <remarks>
    /// These are called from property setters on the UI thread. Waiting there for the
    /// helper meant waiting for whatever was ahead of it - a queued settings save, a
    /// social experiment being rolled back, or the helper's own UAC prompt on the first
    /// connection - and every one of those froze the window until it finished. The change
    /// is mirrored onto <see cref="Settings"/> straight away so the control that made it
    /// reads back what the user chose, and it joins the same queue as settings saves so
    /// every later command still sees it applied first. A change the helper refuses is
    /// put back to the helper's value and reported, rather than left showing as applied.
    /// </remarks>
    private void Post(string method, object?[] arguments, Action<AppSettings>? mirror = null, params string[] touched)
    {
        lock (_snapshotGate)
        {
            mirror?.Invoke(Settings);
            if (_isolatedUiTest) return;
            var previous = _saving;
            _saving = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); }
                catch (Exception) { /* Each queued item reports its own failure. */ }
                try
                {
                    if (_social is not null && InvalidatesSocialContext(method))
                        await _social.Coordinator.StopAsync("CONTEXT_CHANGED").ConfigureAwait(false);
                    var rpc = await ConnectionAsync(_stopping.Token, refusals: 0).ConfigureAwait(false);
                    var response = await rpc.SendAsync(Request(method, arguments), _stopping.Token).ConfigureAwait(false);
                    Accept(response);
                    if (!response.Ok) throw new InvalidOperationException(response.Error ?? "HELPER_OPERATION_FAILED");
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
                catch (Exception)
                {
                    lock (_snapshotGate)
                    {
                        foreach (var property in SettingProperties)
                        {
                            if (Array.IndexOf(touched, property.Name) < 0) continue;
                            var serverValue = JsonSerializer.SerializeToUtf8Bytes(
                                property.GetValue(_lastSettings), property.PropertyType, ProtectionWireJson.Options);
                            property.SetValue(Settings, JsonSerializer.Deserialize(serverValue, property.PropertyType, ProtectionWireJson.Options));
                        }
                        _snapshot = _snapshot with
                        {
                            StatusDetail = _connectionLost ? EngineUnavailable : "Ayar koruma motoruna iletilemedi; tekrar dene.",
                        };
                    }
                    Changed?.Invoke();
                }
            });
        }
    }

    /// <summary>
    /// Sends a cancellation straight to the helper, ahead of anything queued.
    /// </summary>
    /// <remarks>
    /// A stop button that first waited for the settings queue - or, worse, held the UI
    /// thread while it did - is a stop button that does not stop. There is nothing to
    /// cancel when no helper is connected, so that case is a no-op.
    /// </remarks>
    private void SendNow(string method)
    {
        if (_isolatedUiTest || _connectionLost || _rpc is not { } rpc) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var response = await rpc.SendAsync(Request(method, []), _stopping.Token).ConfigureAwait(false);
                Accept(response);
            }
            catch (Exception) { /* The next status poll reports whatever the helper is doing. */ }
        });
    }

    private async Task CallAsync(string method, object?[] arguments, CancellationToken token)
        => await InvokeAsync(method, arguments, token).ConfigureAwait(false);
    private async Task<T> CallAsync<T>(string method, object?[] arguments, CancellationToken token)
        => (await InvokeAsync(method, arguments, token).ConfigureAwait(false)).Result.Deserialize<T>(ProtectionWireJson.Options)!;

    private void SaveSettingsWithoutBlockingWindow()
    {
        if (_isolatedUiTest) return;
        // ContentRendered records the first successful window using this void API.
        // Waiting for UAC there would freeze that very window before its next frame.
        var pending = Clone(Settings);
        var changesNetwork = pending.DnsMode != _lastSettings.DnsMode || pending.Scope != _lastSettings.Scope;
        lock (_snapshotGate)
        {
            var previous = _saving;
            _saving = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    if (changesNetwork && _social is not null) await _social.Coordinator.StopAsync("CONTEXT_CHANGED").ConfigureAwait(false);
                    var rpc = await ConnectionAsync(_stopping.Token, refusals: 0).ConfigureAwait(false);
                    var request = Request(nameof(SaveSettings), []) with { Settings = pending };
                    var response = await rpc.SendAsync(request, _stopping.Token).ConfigureAwait(false);
                    Accept(response);
                    if (!response.Ok) throw new InvalidOperationException("SETTINGS_SAVE_FAILED");
                    ClearLocalSaveFailure();
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
                catch (Exception)
                {
                    _saveFailedHere = true;
                    var failure = new ConfigSaveResult(ConfigSaveFailure.AccessDenied, "HELPER_UNAVAILABLE");
                    lock (_snapshotGate) _snapshot = _snapshot with { LastSaveFailure = failure, StatusDetail = "Ayarlar yardımcı sürece kaydedilemedi; tekrar dene." };
                    SaveStatusChanged?.Invoke(failure);
                    Changed?.Invoke();
                }
            });
        }
    }

    private volatile bool _saveFailedHere;

    /// <summary>
    /// The helper only reports a save that changed from working to failing or back. A failure
    /// to reach it at all happened on this side, so this side has to take the warning down.
    /// </summary>
    private void ClearLocalSaveFailure()
    {
        if (!_saveFailedHere) return;
        _saveFailedHere = false;
        SaveStatusChanged?.Invoke(LastSaveFailure);
    }

    /// <summary>
    /// Sends the settings as they are here and has them written. The helper's own copy is
    /// not enough: what could not be saved may never have reached it.
    /// </summary>
    private async Task<bool> SendAndSaveAsync()
    {
        await CallAsync(nameof(SaveSettings), [], default).ConfigureAwait(false);
        var saved = await CallAsync<bool>(nameof(RetrySave), [], default).ConfigureAwait(false);
        if (saved) ClearLocalSaveFailure();
        return saved;
    }

    private static readonly PropertyInfo[] SettingProperties = typeof(AppSettings).GetProperties()
        .Where(p => p.CanRead && p.SetMethod?.IsPublic == true && p.GetIndexParameters().Length == 0
            && p.GetCustomAttribute<JsonIgnoreAttribute>() is null).ToArray();
    private static AppSettings Clone(AppSettings value) => JsonSerializer.Deserialize<AppSettings>(
        JsonSerializer.SerializeToUtf8Bytes(value, ProtectionWireJson.Options), ProtectionWireJson.Options)!;
    private void Accept(ProtectionResponse response)
    {
        List<ProtectionEvent> events;
        bool networkChanged = false;
        lock (_snapshotGate)
        {
            if (response.Snapshot is { } snapshot && snapshot.Sequence > _snapshot.Sequence)
            {
                networkChanged = _snapshot.Network.Key != snapshot.Network.Key;
                // Preserve unsaved GUI edits while importing independently changed helper settings.
                // Settings change a few times a day and snapshots arrive every second, so the
                // property-by-property comparison runs only when the two documents differ.
                var settingsDocument = JsonSerializer.SerializeToUtf8Bytes(snapshot.Settings, ProtectionWireJson.Options);
                if (!settingsDocument.AsSpan().SequenceEqual(_lastSettingsDocument))
                foreach (var property in SettingProperties)
                {
                    if (property.Name == nameof(AppSettings.SocialAccess)) continue; // active one-session consent is GUI-owned
                    var current = JsonSerializer.Serialize(property.GetValue(Settings), property.PropertyType, ProtectionWireJson.Options);
                    var previous = JsonSerializer.Serialize(property.GetValue(_lastSettings), property.PropertyType, ProtectionWireJson.Options);
                    if (current == previous) property.SetValue(Settings, property.GetValue(snapshot.Settings));
                }
                if (!settingsDocument.AsSpan().SequenceEqual(_lastSettingsDocument))
                {
                    _lastSettings = Clone(snapshot.Settings);
                    _lastSettingsDocument = settingsDocument;
                }
                _snapshot = snapshot;
            }
            events = response.Events.Where(e => e.Sequence > _eventSequence).OrderBy(e => e.Sequence).ToList();
            if (events.Count > 0) Interlocked.Exchange(ref _eventSequence, events[^1].Sequence);
        }
        if (networkChanged && _social is not null) _ = _social.Coordinator.StopAsync("NETWORK_CHANGED");
        foreach (var item in events) Publish(item);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_social is not null) try { await _social.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        try { await _saving.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        try
        {
            if (_rpc is not null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _rpc.SendAsync(Request(nameof(StopAsync), []), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* The owning helper also disposes its service when this GUI exits. */ }
        if (_updates is not null) try { await _updates.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        _stopping.Dispose();
    }
    private sealed class RemoteStrategies(RemoteProtectionClient client) : IExperimentStrategyControl
    {
        public BypassStrategy CurrentStrategy => client.Strategy;
        public bool TryAcquire(string operationId, string expectedBeforeId) => client.TryAcquireExperiment(operationId, expectedBeforeId);
        public bool TryWrite(string operationId, string strategyId) => client.TryWriteExperiment(operationId, strategyId);
        public bool TryRelease(string operationId, string beforeId, string installedId) => client.TryReleaseExperiment(operationId, beforeId, installedId);
    }
}

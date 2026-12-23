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

public enum ProtectionState
{
    Stopped = 0,
    Starting = 1,
    Running = 2,

    /// <summary>Running, but discord.com still does not answer.</summary>
    Degraded = 3,
    Stopping = 4,
}

/// <summary>Where the Lunar Client advertisement block stands, layer by layer.</summary>
/// <param name="Enabled">The switch, as the user set it.</param>
/// <param name="ResolverActive">
/// Whether the loopback resolver is up and refusing the names. This is the layer that
/// covers subdomains, and it needs protection to be running.
/// </param>
/// <param name="HostsFileActive">
/// Whether the machine's hosts file carries the block. This layer does not need anything
/// to be running, and it is what keeps the launcher's slot empty with the app closed.
/// </param>
/// <param name="BlockedAnswers">Questions the resolver has answered locally this session.</param>
/// <param name="Detail">Why a layer is not in place, when one is not. Empty otherwise.</param>
public sealed record LunarAdBlockState(
    bool Enabled,
    bool ResolverActive,
    bool HostsFileActive,
    long BlockedAnswers,
    string Detail);

/// <summary>What the mobile hotspot feature is doing right now.</summary>
/// <param name="TtlActive">
/// Whether the TTL rewrite is installed on the adapter under us. This is the difference
/// between the mode being switched on and the mode doing anything, and the card says
/// which of the two it is looking at.
/// </param>
/// <param name="TtlValue">The value outgoing packets are being rewritten to.</param>
/// <param name="RewrittenPackets">
/// Packets the rule has actually changed. A rule that is installed and has rewritten
/// nothing is the shape of a fault - wrong adapter, or no traffic - so the number is
/// carried rather than inferred.
/// </param>
/// <param name="DroppedIPv6Packets">Outbound IPv6 packets dropped on the shared adapter.</param>
/// <param name="ForwardedIPv6Packets">
/// Outbound IPv6 packets the drop deliberately let through: neighbour discovery and the
/// rest of the link-scoped plumbing, and name resolution. Carried so the card can show
/// that the exemption is live, rather than leaving a user to work it out from DNS having
/// stopped failing.
/// </param>
/// <param name="DropIPv6Active">
/// Whether the running rule is dropping outbound IPv6. Carried so the card can say that an
/// IPv6 family with no traffic on it is this feature doing its job, rather than reporting
/// the user's own setting back to them as a fault.
/// </param>
/// <param name="TtlFailure">Why the rule is not installed, when it should have been.</param>
public sealed record HotspotStatus(
    bool VodafoneModeEnabled,
    bool DiagnosticsEnabled,
    bool RegisteredHere,
    int RegisteredNetworks,
    string NetworkName,
    string AdapterName,
    DateTimeOffset? LegacyCleanedAt,
    HotspotDiagnosticResult? LastResult,
    bool TtlActive = false,
    int TtlValue = TtlFixSettings.DefaultTimeToLive,
    long RewrittenPackets = 0,
    long DroppedIPv6Packets = 0,
    long ForwardedIPv6Packets = 0,
    bool DropIPv6Active = false,
    string? TtlFailure = null);

/// <summary>
/// The one object the UI talks to. Owns the engine, the encrypted resolver, the
/// network watcher and the auto-tuner, and keeps them consistent with each other.
/// </summary>
public sealed partial class ProtectionService : IProtectionController
{
    private readonly ConfigStore _store;
    private readonly LearnedDomainStore _learned;
    private readonly TargetMatcher _matcher = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _hotspotDiagnosticsGate = new();
    private readonly Lock _networkWatchGate = new();
    private readonly IMobileHotspotDiagnostics _hotspot;
    private readonly IHotspotTtlFix _ttlFix;

    /// <summary>One thread at a time deciding whether the TTL rule should be up.</summary>
    /// <remarks>
    /// The decision is reached from three directions at once - a network change on an
    /// OS notification thread, the user's switch on the UI thread, and the startup pass -
    /// and each one both reads the settings and opens or closes a driver handle. Without
    /// the gate, two of them interleaving can leave the rule installed on the adapter the
    /// machine has just left.
    /// </remarks>
    private readonly Lock _ttlFixGate = new();
    private readonly LatencyOptimizer _latencyOptimizer;
    private readonly LoadedLatencyLane _loadedLatency;
    private readonly ValorantHudLatencySource? _valorantLatency;

    /// <summary>
    /// One latency operation at a time, across both lanes.
    /// </summary>
    /// <remarks>
    /// The optimizer guards its own runs, but the loaded lane is a separate object that
    /// measures the same link and can create a QoS policy while the optimizer is
    /// alternating adapter settings. Two of those at once would measure each other.
    /// </remarks>
    private readonly SemaphoreSlim _latencyGate = new(1, 1);

    /// <summary>
    /// The passive flow observer the deep test needs, started only while it is running.
    /// </summary>
    /// <remarks>
    /// Two things need it and neither can work without it: finding a UDP game's server,
    /// and proving a QoS policy attached to a genuinely new connection. It observes and
    /// nothing else - a SNIFF|RECV_ONLY handle on WinDivert's FLOW layer, which carries
    /// connection events rather than packets - and it is closed the moment the run ends
    /// so nothing is listening while the user is not asking for anything.
    /// </remarks>
    private readonly IProcessFlowObserver _flowObserver;

    private readonly Lock _latencyStageGate = new();

    /// <summary>
    /// The one place the engine's strategy is written from.
    /// </summary>
    /// <remarks>
    /// The first start, a network change, the periodic re-check and the user's re-tune
    /// button all reach strategy selection, and they used to do it concurrently through
    /// one shared engine field. A sweep begun on the cafe's wifi could therefore install
    /// its winner - and file it under the phone hotspot's key - seconds after the machine
    /// had already moved. Every one of those paths now runs under a lease from here, and
    /// a lease that has been superseded writes nothing.
    /// </remarks>
    private readonly StrategyCoordinator _strategies;

    /// <summary>
    /// Background work that must be finished before the objects it uses are disposed.
    /// </summary>
    /// <remarks>
    /// Cancelling is a request, not a completion. Teardown used to cancel the lifetime
    /// token and then immediately dispose the engine, the resolver and the DNS proxy,
    /// which is a race the tuner loses roughly as often as it is mid-probe: an
    /// ObjectDisposedException on a thread nobody awaits.
    /// </remarks>
    private readonly TrackedWork _background = new();

    /// <summary>
    /// The hosts file half of the Lunar Client advertisement block.
    /// </summary>
    /// <remarks>
    /// Held for the life of the service rather than made per call so the path is resolved
    /// once, and so a test can point the whole feature at a file of its own.
    /// </remarks>
    private readonly HostsFileBlocklist _hostsBlocklist;

    /// <summary>
    /// Whether the hosts file was carrying the block the last time it was written.
    /// </summary>
    /// <remarks>
    /// Remembered rather than re-read, because the status it feeds is rebuilt on every
    /// service notification - a counter tick, a learned domain - and reading a file from
    /// the UI thread a few times a second to answer a question that only changes when
    /// this class changes it would be a cost with nothing to show for it.
    /// </remarks>
    private bool _hostsBlockApplied;

    /// <summary>Why the hosts layer is not in place, or empty when it is.</summary>
    private string _hostsBlockDetail = string.Empty;

    private DohResolver? _resolver;
    private DnsProxyServer? _dnsProxy;
    private DnsConfigurator? _dnsConfigurator;

    /// <summary>
    /// Whether the resolvers last installed were chosen with outbound IPv6 being dropped:
    /// 1 yes, 0 no, -1 nothing has been installed this run.
    /// </summary>
    /// <remarks>
    /// The right IPv6 resolver for a machine depends on the hotspot rule, and that rule
    /// goes up and down on network changes long after the DNS configuration was written.
    /// Without remembering which way it was written, a rule coming up left Windows
    /// pointed at public IPv6 servers this process had started dropping.
    /// </remarks>
    private int _dnsWrittenForIpv6Drop = -1;
    private ProcessPortMap? _portMap;
    private BypassEngine? _engine;
    private NetworkMonitor? _monitor;
    private ConnectivityTester? _tester;
    private StrategyTuner? _tuner;
    private string? _lastChosenStrategyId;
    private BlockedSiteDiscovery? _discovery;
    private CancellationTokenSource? _lifetime;
    private Task? _networkWork;
    private Task? _recheckWork;
    private Task? _healthWork;

    /// <summary>
    /// Wakes the health loop before its next tick.
    /// </summary>
    /// <remarks>
    /// The loop's own cadence is what catches a part that died quietly. This is for the
    /// cases where something announced itself - the engine raising its fault - and waiting
    /// out the rest of the interval would leave the machine unprotected for no reason.
    /// </remarks>
    private readonly SemaphoreSlim _healthWake = new(0, 1);

    private readonly RecoverySchedule _engineRecovery = new();
    private readonly RecoverySchedule _portMapRecovery = new();
    private readonly RecoverySchedule _dnsProxyRecovery = new();
    private readonly RecoverySchedule _vodafoneRecovery = new();
    private CancellationTokenSource? _hotspotDiagnosticsCancellation;
    private CancellationTokenSource? _loadedLatencyCancellation;

    /// <summary>
    /// The cancellation source of whichever latency run is in flight, of any kind.
    /// </summary>
    /// <remarks>
    /// Only the deep test used to be interruptible. Turning the mode on runs a full
    /// paired benchmark that can take minutes, and a quick test still pings for several
    /// seconds; both left the card with a disabled stop button and no way out but waiting.
    /// One source covers all three, and the run that owns it clears it on the way out.
    /// </remarks>
    private CancellationTokenSource? _latencyRunCancellation;

    /// <summary>
    /// Which run's results the card is allowed to accept.
    /// </summary>
    /// <remarks>
    /// Incremented whenever a run starts or the target changes. A run whose stamp is
    /// stale by the time it finishes has been superseded - the user switched targets, or
    /// started another test - and publishing it would put an answer about the old target
    /// under the new one's heading.
    /// </remarks>
    private int _latencyRunGeneration;

    public ProtectionService(
        ConfigStore? store = null,
        LearnedDomainStore? learnedDomains = null,
        LatencyOptimizer? latencyOptimizer = null,
        IMobileHotspotDiagnostics? hotspotDiagnostics = null,
        LoadedLatencyLane? loadedLatency = null,
        IProcessFlowObserver? flowObserver = null,
        IHotspotTtlFix? ttlFix = null,
        HostsFileBlocklist? hostsBlocklist = null)
    {
        _store = store ?? new ConfigStore();
        _hostsBlocklist = hostsBlocklist ?? new HostsFileBlocklist();
        _learned = learnedDomains ?? new LearnedDomainStore();
        _flowObserver = flowObserver ?? new WinDivertFlowObserver(AppLog.InfoSink);

        // Both lanes resolve application targets, so both need the observer: without it
        // the idle lane would still be unable to find a UDP game's server, which is the
        // thing the observer exists for.
        ILatencyProbe? defaultLatencyProbe = null;
        if (latencyOptimizer is null)
        {
            _valorantLatency = new ValorantHudLatencySource();
            defaultLatencyProbe = new GameAwareLatencyProbe(new LatencyProbe(), _valorantLatency);
            _latencyOptimizer = new LatencyOptimizer(
                probe: defaultLatencyProbe,
                monitorFactory: ShareNetworkWatch,
                log: AppLog.InfoSink,
                targets: new LatencyTargetResolver(log: AppLog.InfoSink, flows: _flowObserver));
        }
        else
        {
            _latencyOptimizer = latencyOptimizer;
        }
        _latencyOptimizer.Changed += OnLatencyChanged;
        _loadedLatency = loadedLatency ?? new LoadedLatencyLane(
            probe: defaultLatencyProbe,
            log: AppLog.InfoSink,
            flows: _flowObserver,
            stages: new DelegateStageReporter(PublishLatencyStage));
        _hotspot = hotspotDiagnostics ?? new MobileHotspotDiagnostics(log: AppLog.InfoSink);
        _ttlFix = ttlFix ?? new HotspotTtlFix(AppLog.InfoSink);

        _strategies = new StrategyCoordinator(
            read: () => _engine?.Strategy ?? StrategyLibrary.Default,
            write: strategy =>
            {
                if (_engine is { } engine)
                {
                    engine.Strategy = strategy;
                }
            },
            log: AppLog.InfoSink);

        // Load already disabled the obsolete TTL sub-feature and preserved any reusable
        // Vodafone-mode settings in memory. Persist the one-time migration immediately.
        Settings = _store.Load();
        if (Settings.LegacyHotspotCleaned)
        {
            ReportSave(_store.Save(Settings), "ayarlar");
        }

        // Read once, and only when the switch is on, so the very first status line
        // describes the machine rather than a field initialiser. A settings file with
        // the block switched off costs no file access at all.
        _hostsBlockApplied = Settings.BlockLunarAds && _hostsBlocklist.IsApplied();

        _latencyResult = _latencyOptimizer.Current;
        ApplyLatencyPreferences();

        ApplySettingsToMatcher();
    }

    /// <summary>
    /// Shown to the user as it stands, so the helper passes it across the process boundary
    /// verbatim; every other failure travels as a bare code.
    /// </summary>
    public const string NotOnlineMessage = "Şu anda bir ağa bağlı değilsiniz.";

    public AppSettings Settings { get; }

    public ProtectionState State { get; private set; } = ProtectionState.Stopped;

    public EngineStatistics? Stats => _engine?.Stats;

    public NetworkFingerprint Network { get; private set; } = new();

    public IspProfile Isp { get; private set; } = IspCatalog.Unknown;

    public IspDetection? Detection { get; private set; }

    public BypassStrategy Strategy => _engine?.Strategy ?? StrategyLibrary.Default;

    /// <summary>
    /// When the profile now running was chosen, or null when nothing has chosen one.
    /// </summary>
    /// <remarks>
    /// Feeds the selection policy's dwell rule: a profile that is working is left alone
    /// for a while rather than being replaced by every sweep that finds something a
    /// millisecond better. Kept here rather than in the settings file because it is about
    /// this session's engine, not about what was remembered for this network.
    /// </remarks>
    public DateTimeOffset? StrategyChosenAt { get; private set; }

    /// <summary>
    /// What the last automatic selection decided and why, or null when none has run.
    /// </summary>
    /// <remarks>
    /// The interface shows this verbatim. It carries how much was measured as well as what
    /// was chosen, so "hız testi yapılmadı" reaches the user instead of a speed the app
    /// never measured.
    /// </remarks>
    public StrategySelection? LastSelection { get; private set; }

    /// <summary>
    /// True while the service is meant to be protecting but its packet filter is not open.
    /// </summary>
    /// <remarks>
    /// A window that says "Koruma etkin" over a released filter is the most misleading
    /// thing this app can put on screen: the user's traffic is unprotected and the app is
    /// telling them it is not. The watchdog is already reopening it when this is true;
    /// what this exists for is to stop the headline claiming otherwise in the meantime.
    /// </remarks>
    public bool IsFilterDown => (State is ProtectionState.Running or ProtectionState.Degraded)
        && _engine is { IsRunning: false };

    /// <summary>
    /// Whether there is an internet connection to protect at all, as last established.
    /// </summary>
    /// <remarks>
    /// While this is not <see cref="InternetState.Online"/> the engine stays up and waits:
    /// nothing is measured, nothing is concluded about this network, and the health loop
    /// picks the work back up the moment something answers.
    /// </remarks>
    public InternetState Internet { get; private set; } = InternetState.Online;

    /// <summary>The question itself, replaceable so a test does not need a cable to pull.</summary>
    internal Func<NetworkFingerprint, CancellationToken, Task<InternetState>> InternetProbe { get; set; }
        = InternetCheck.CheckAsync;

    /// <summary>The DNS mode that could not be written because no adapter was up.</summary>
    private DnsMode? _deferredDnsMode;

    public DnsMode ActiveDnsMode => _dnsConfigurator?.CurrentMode ?? DnsMode.SystemDefault;

    public string? DnsProviderInUse => _resolver?.ActiveProvider;

    public long DnsQueriesServed => _dnsProxy?.QueriesServed ?? 0;

    public long DnsCacheHits => _dnsProxy?.CacheHits ?? 0;

    /// <summary>
    /// The most recent latency result from either lane.
    /// </summary>
    /// <remarks>
    /// Two things produce one: the idle optimizer, which publishes as it works, and the
    /// loaded lane, which runs on demand. Whichever ran last is what the user is looking
    /// at, so both write here rather than the UI having to know which to read.
    /// </remarks>
    private LatencyOptimizationResult _latencyResult;

    public LatencyOptimizationResult LatencyResult => _latencyResult;

    /// <summary>The whole latency picture, for the UI and for the JSON status command.</summary>
    public LatencyStatusView LatencyStatus => LatencyStatusView.From(Settings.LowLatencyMode, _latencyResult);

    /// <summary>
    /// Whether any latency work is in flight.
    /// </summary>
    /// <remarks>
    /// Includes a run that has been registered but has not yet reached a state the
    /// optimizer calls busy. Without that window the card's progress area flickered off
    /// between the user pressing the button and the first measurement starting, which is
    /// also the window in which the stop button would have read as disabled.
    /// </remarks>
    public bool IsLatencyBusy => _latencyOptimizer.IsBusy || _loadedLatencyBusy || CanCancelLatencyRun;

    private volatile bool _loadedLatencyBusy;

    private LoadedLaneProgress _latencyStage = LoadedLaneProgress.Off;

    /// <summary>
    /// Which stage of the deep test is running, and what it is waiting for.
    /// </summary>
    /// <remarks>
    /// The card binds to this rather than to a fixed instruction string. The run asks the
    /// user to start a transfer, stop it, and start a fresh one after the policy exists,
    /// and each of those is a state with its own name, live rate and remaining time.
    /// </remarks>
    public LoadedLaneProgress LatencyStage
    {
        get
        {
            lock (_latencyStageGate)
            {
                return _latencyStage;
            }
        }
    }

    /// <summary>Raised as the deep test moves between stages, off the UI thread.</summary>
    public event Action<LoadedLaneProgress>? LatencyStageChanged;

    /// <summary>Whether any latency run is in flight and can still be stopped.</summary>
    public bool CanCancelLatencyRun => _latencyRunCancellation is { IsCancellationRequested: false };

    /// <summary>Last verification result against discord.com.</summary>
    public ProbeResult? LastProbe { get; private set; }

    /// <summary>When the last verification ran, whatever it concluded.</summary>
    public DateTimeOffset? LastProbeAt { get; private set; }

    /// <summary>
    /// When the target site was last actually reachable through the engine.
    /// </summary>
    /// <remarks>
    /// Deliberately a separate fact from the engine being up. "Koruma etkin" says a driver
    /// handle is open and a strategy is installed; it says nothing about whether
    /// discord.com answers, and presenting the two as one green state is how a user ends
    /// up staring at a reassuring window while nothing loads. This is null until something
    /// has genuinely got through, and it keeps its value afterwards so the card can say
    /// how long ago that was rather than only "yes" or "no".
    /// </remarks>
    public DateTimeOffset? LastVerifiedAt { get; private set; }

    public string? StatusDetail { get; private set; }

    /// <summary>Domains the discovery pass has found to be filtered here.</summary>
    public IReadOnlyList<string> LearnedDomains => _learned.Domains;

    /// <summary>Everything currently protected by hostname: shipped, learned and manual.</summary>
    public IReadOnlyList<string> ProtectedDomains()
    {
        var excluded = new HashSet<string>(Settings.ExcludedDomains, StringComparer.OrdinalIgnoreCase);

        return
        [
            .. BlockedSiteCatalog.All
                .Concat(_learned.Domains)
                .Concat(Settings.ExtraDomains)
                .Where(d => !excluded.Contains(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal),
        ];
    }

    public int ProtectedDomainCount => ProtectedDomains().Count;

    /// <summary>Probes any host through whatever the engine is currently doing.</summary>
    public async Task<ProbeResult> ProbeAsync(string host, CancellationToken cancellationToken = default)
    {
        if (_tester is null)
        {
            return new ProbeResult(ProbeOutcome.DnsFailed, TimeSpan.Zero, "servis çalışmıyor");
        }

        return await _tester.ProbeAsync(host, fetchHttp: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Live state of the mobile hotspot compatibility feature.</summary>
    public HotspotStatus HotspotStatus => new(
        VodafoneModeEnabled: Settings.VodafoneModeEnabled,
        DiagnosticsEnabled: Settings.HotspotDiagnostics,
        RegisteredHere: Settings.VodafoneNetworkRegistered(Network),
        RegisteredNetworks: Settings.VodafoneModeNetworks.Count,
        NetworkName: Network.DisplayName,
        AdapterName: Network.AdapterName ?? "-",
        LegacyCleanedAt: Settings.HotspotLegacyMigratedAt,
        LastResult: LastHotspotDiagnostics,
        TtlActive: _ttlFix.IsActive,
        TtlValue: _ttlFix.IsActive ? _ttlFix.Settings.TimeToLive : Settings.VodafoneTtl,
        RewrittenPackets: _ttlFix.RewrittenPackets,
        DroppedIPv6Packets: _ttlFix.DroppedIPv6Packets,
        ForwardedIPv6Packets: _ttlFix.ForwardedIPv6Packets,
        DropIPv6Active: VodafoneDropsIPv6,
        TtlFailure: LastVodafoneFailure);

    /// <summary>The most recent diagnostics pass, if one has run this session.</summary>
    public HotspotDiagnosticResult? LastHotspotDiagnostics { get; private set; }

    /// <summary>
    /// Why the TTL rule is not up when the settings say it should be.
    /// </summary>
    /// <remarks>
    /// The two ways this feature fails on a user's machine - the app is not elevated, and
    /// the WinDivert driver is missing from the install - are both invisible from the
    /// switch itself. Keeping the reason means the card can say which one happened
    /// instead of showing the mode as on while nothing is running.
    /// </remarks>
    public string? LastVodafoneFailure { get; private set; }

    /// <summary>Whether a check is running now, so the card does not show a stale line.</summary>
    public bool IsHotspotBusy => _hotspotDiagnosticsCancellation is { IsCancellationRequested: false };

    /// <summary>The reason the last check could not finish, when it could not.</summary>
    public string? LastHotspotFailure { get; private set; }

    /// <summary>
    /// The whole Vodafone card as structured values, with no report text to parse.
    /// </summary>
    /// <remarks>
    /// Built here rather than in the view model so the card and any other consumer see
    /// the same state, and so a result belonging to a network we have since left cannot
    /// be shown as if it described the one we are on.
    /// </remarks>
    public HotspotStatusView HotspotView => HotspotStatusView.From(
        HotspotStatus,
        IsHotspotBusy,
        LastHotspotFailure,
        HotspotLegacyMigration.HasResidue(Settings));

    public event Action? Changed;

    public event Action<string, string>? HostRewritten;

    public event Action<string, int, int>? TuningProgress;

    /// <summary>Raised when the discovery pass adds a domain.</summary>
    public event Action<string>? DomainLearned;

    /// <summary>
    /// Starts settings that belong to the application rather than the DPI engine.
    /// </summary>
    /// <remarks>
    /// Recovery runs first and runs unconditionally. A machine that lost power while a
    /// candidate was applied is carrying adapter values nothing ever verified, and
    /// whether the user has since switched the mode off has no bearing on that - gating
    /// the rollback on the setting is how such a machine keeps them forever.
    /// </remarks>
    public async Task StartIndependentFeaturesAsync(CancellationToken cancellationToken = default)
    {
        var recovered = await _latencyOptimizer.RecoverAsync(cancellationToken).ConfigureAwait(false);

        if (!Settings.LowLatencyMode)
        {
            // RecoverAsync deliberately leaves a committed snapshot alone because it
            // describes settings the mode chose. If the persisted mode is now off,
            // nothing owns those settings any more and startup must put them back.
            if (recovered)
            {
                await _latencyOptimizer.RestoreAsync(cancellationToken).ConfigureAwait(false);
            }

            // A QoS policy created by this app outlives the snapshot that recorded it if
            // the machine died between the two. With the mode off, nothing owns one.
            await _loadedLatency.ClearOwnedPoliciesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        ApplyLatencyPreferences();
        await _latencyOptimizer.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts watching which network we are on, whether or not the engine is running.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This used to be built inside <see cref="StartAsync"/> and torn down with the
    /// engine, and that is the whole of why Vodafone Sınırsız Modu looked dead. With
    /// protection stopped nothing knew which network the machine was on -
    /// <see cref="Network"/> was the empty fingerprint from the field initialiser - so
    /// the card compared the user's remembered networks against a blank key, decided
    /// none of them matched, and reported the network they were sitting on as
    /// unregistered. Nothing ran by itself, and the only way to make the card say
    /// anything true was to press the buttons by hand.
    /// </para>
    /// <para>
    /// Idempotent, so the engine's own start can call it without caring whether the
    /// application already did.
    /// </para>
    /// </remarks>
    public void StartNetworkWatch()
    {
        lock (_networkWatchGate)
        {
            if (_monitor is not null)
            {
                return;
            }

            var monitor = new NetworkMonitor(log: AppLog.InfoSink);
            monitor.Changed += OnNetworkChanged;

            try
            {
                monitor.Start();
            }
            catch (Exception ex)
            {
                monitor.Changed -= OnNetworkChanged;
                monitor.Dispose();
                AppLog.Error("Ağ izleyici başlatılamadı", ex);
                return;
            }

            _monitor = monitor;
            AdoptNetwork(monitor.Current);
        }

        // Outside the lock: the card has been showing an empty network name until now,
        // and this is the notification that fills it in.
        Changed?.Invoke();
    }

    /// <summary>
    /// Lends the lifetime network watch to the latency lane instead of it starting a second one.
    /// </summary>
    /// <remarks>
    /// Low latency mode used to create its own <see cref="NetworkMonitor"/>, so a machine
    /// with the mode switched on ran two watches that each enumerated every adapter, its
    /// addresses and its byte counters, asked the wireless stack for the association and
    /// looked the gateway up in the ARP table - every ten seconds, for ever, to reach the
    /// same answer. One watch now serves both. The lane gets a non-owning view, so
    /// switching the mode off no longer takes the network name away from the rest of the
    /// app; and if the lifetime watch could not be started at all the lane still falls
    /// back to one of its own rather than losing roaming detection.
    /// </remarks>
    private INetworkWatch ShareNetworkWatch()
    {
        StartNetworkWatch();

        lock (_networkWatchGate)
        {
            if (_monitor is { } shared)
            {
                return new SharedNetworkWatch(shared);
            }
        }

        return new NetworkMonitor(log: AppLog.InfoSink);
    }

    /// <summary>Ends the lifetime network watch. Safe to call more than once.</summary>
    private void StopNetworkWatch()
    {
        NetworkMonitor? monitor;
        lock (_networkWatchGate)
        {
            monitor = _monitor;
            _monitor = null;
        }

        if (monitor is null)
        {
            return;
        }

        monitor.Changed -= OnNetworkChanged;
        monitor.Dispose();
    }

    /// <summary>
    /// Records the network we are on and reconciles the Vodafone registration with it.
    /// </summary>
    /// <remarks>
    /// A phone hotspot is handed a fresh access point MAC on every session, so the
    /// fingerprint key of "the network the user registered" changes underneath us.
    /// Recognising it by name and then writing the current identity back is what keeps
    /// the saved list pointing at the connection actually in front of the user, instead
    /// of at one expired session of it.
    /// </remarks>
    private void AdoptNetwork(NetworkFingerprint network)
    {
        Network = network;

        // Before anything else: a run still going belongs to the link we just left, and
        // from here on its writes are refused rather than landing on the new network.
        if (_strategies.AdoptNetwork(network.Key))
        {
            // Cached names and endpoint health both describe the previous link. A
            // split-horizon answer or a resolver blocked by the last network's operator
            // is correct where it was learned and wrong here.
            _resolver?.OnNetworkChanged();
            _dnsProxy?.OnNetworkChanged();
        }

        if (Settings.VodafoneModeNetworks.Count > 0
            && network.IsOnline
            && Settings.RefreshVodafoneNetworkIdentity(network))
        {
            ReportSave(_store.Save(Settings), "ayarlar");
            AppLog.Info($"vodafone: '{network.DisplayName}' kayıtlı ağ olarak tanındı.");
        }

        // Last, and unconditionally: the rule is scoped to one adapter index, so a
        // network change either moves it or takes it down. Leaving early on any of the
        // conditions above would leave the previous link's rule installed.
        ApplyVodafoneMode();
    }

    /// <summary>
    /// Brings Vodafone Sınırsız Modu up for a launch that starts on a remembered network,
    /// and runs the checks once.
    /// </summary>
    /// <remarks>
    /// Without this the card only ever filled in after a network transition, so the
    /// common case - the machine boots already connected to the hotspot - showed
    /// "henüz kontrol edilmedi" until the user pressed the button, and the mode did not
    /// start rewriting until the user moved networks.
    /// </remarks>
    public async Task RunStartupHotspotCheckAsync(CancellationToken cancellationToken = default)
    {
        StartNetworkWatch();

        // StartNetworkWatch adopts the network - and with it applies the mode - only on
        // the first call, and does nothing at all if the monitor refused to start. This
        // is idempotent, so it costs nothing and covers both.
        ApplyVodafoneMode();
        Changed?.Invoke();

        var network = Network;
        if (!ShouldRunHotspotDiagnostics(Settings, network)
            || !Settings.VodafoneModeEnabled
            || !network.IsOnline
            || LastHotspotDiagnostics is not null
            || IsHotspotBusy)
        {
            return;
        }

        var operation = CreateHotspotDiagnosticsCancellation(cancellationToken);
        await RunHotspotDiagnosticsOnTransitionAsync(network, operation).ConfigureAwait(false);
    }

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
        if (!enabled)
        {
            CancelLatencyRun();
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
            await _loadedLatency.ClearOwnedPoliciesAsync(cancellationToken).ConfigureAwait(false);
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
            PublishLatency(Working(LatencyOptimizationStatus.QuickTesting, "Hızlı test çalışıyor…"));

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

            PublishLatency(Working(LatencyOptimizationStatus.LoadTesting, "Derin test başlatılıyor…"));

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
            _loadedLatencyCancellation = null;

            if (ReferenceEquals(_latencyRunCancellation, run))
            {
                _latencyRunCancellation = null;
            }

            run.Dispose();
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
        await _loadedLatency.ClearOwnedPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return PublishLatency(result);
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

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? lifetime = null;
        try
        {
            // Degraded is a running engine that cannot reach discord.com, not a stopped
            // one. Leaving it out let a second start build a whole new engine, DNS proxy,
            // socket watcher and network monitor on top of the live ones - two sets of
            // driver handles at the same priority, a second listener fighting for port 53,
            // and the first set leaked because the fields were simply overwritten.
            if (State is ProtectionState.Running or ProtectionState.Starting or ProtectionState.Degraded)
            {
                return;
            }

            // A previous stop that could not put the machine's DNS back left the proxy
            // running on purpose, so names still resolve. Starting again reuses nothing:
            // teardown here is what releases that proxy and its socket before the new
            // start tries to bind the same port.
            if (_dnsProxy is not null || _resolver is not null || _dnsConfigurator is not null)
            {
                await TeardownAsync().ConfigureAwait(false);
            }

            if (!Elevation.IsElevated)
            {
                throw new InvalidOperationException(
                    "DPI Bypass yönetici hakları olmadan çalışamaz. Uygulamayı yönetici olarak başlatın.");
            }

            SetState(ProtectionState.Starting, "Başlatılıyor…");

            // A stop/start cycle would otherwise leave the previous source behind.
            _lifetime?.Dispose();
            lifetime = new CancellationTokenSource();
            _lifetime = lifetime;
            Internet = InternetState.Online;
            _deferredDnsMode = null;

            // Two different lifetimes, and confusing them is how a start used to leave
            // half configured DNS behind. The service's own lifetime is `lifetime`, and
            // everything that outlives this call hangs off it. Cancelling the *call* -
            // the user closing the window mid-start - is a separate thing, so the start
            // body runs on a token linked to both: the caller can abandon the start, the
            // catch below undoes what it managed to do, and the running service is never
            // tied to the token of whichever call happened to start it.
            using var starting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            var startToken = starting.Token;

            // Opening the driver, enumerating the adapters and shelling out to netsh take
            // seconds. The caller is the dispatcher, and an uncontended gate hands control
            // straight back to it, so without a hop the window never gets to paint.
            await Task.Run(async () =>
            {
                _resolver = new DohResolver();
                _dnsConfigurator = new DnsConfigurator(AppPaths.StateDirectory, AppLog.InfoSink);
                _tester = new ConnectivityTester(_resolver);

                // Each of these steps is seconds of work, and until the state said what
                // it was doing they were all one motionless "Başlatılıyor…" - which is
                // the difference between a slow start and an application that looks
                // wedged. The state stays Starting throughout; only the detail moves.
                SetState(ProtectionState.Starting, "Ad çözümleme ayarlanıyor…");
                await ConfigureDnsAsync(startToken).ConfigureAwait(false);

                // The hosts file outlives the process, so a block the user asked for has
                // to be checked rather than assumed: something else may have edited the
                // file, or this may be the first start after they turned the switch on
                // from a settings file copied in from elsewhere.
                if (SyncLunarAdBlock() is { Enabled: true, HostsFileActive: false, Detail.Length: > 0 } refused)
                {
                    AppLog.Warning($"Lunar Client reklam engeli hosts katmanı uygulanamadı: {refused.Detail}");
                }

                SetState(ProtectionState.Starting, "Ağ sürücüsü açılıyor…");
                _portMap = new ProcessPortMap(AppLog.InfoSink);
                if (!_portMap.TryStart())
                {
                    // Without process attribution "Discord only" cannot be honoured, so widen
                    // to hostname matching rather than silently protecting nothing.
                    AppLog.Warning("Süreç eşlemesi başlatılamadı; koruma yalnızca alan adına göre uygulanacak.");
                }

                _engine = new BypassEngine(_matcher, _portMap, AppLog.InfoSink)
                {
                    BlockQuicHandshakes = Settings.BlockQuicHandshakes,
                    Strategy = ResolveInitialStrategy(),
                };
                _engine.HostRewritten += OnHostRewritten;
                _engine.Faulted += OnEngineFaulted;
                _engine.Start();

                // A start is a clean slate: whatever the previous engine had to be
                // rebuilt for is not this one's history.
                _engineRecovery.Reset();
                _portMapRecovery.Reset();
                _dnsProxyRecovery.Reset();
                _vodafoneRecovery.Reset();

                _tuner = CreateTuner(measureThroughput: Settings.MeasureThroughputDuringTuning);

                _discovery = new BlockedSiteDiscovery(_tester, _engine, _learned, _matcher, AppLog.InfoSink)
                {
                    Enabled = Settings.AutoDiscoverBlockedSites,
                };
                _discovery.DomainLearned += OnDomainLearned;

                SetState(ProtectionState.Starting, "Ağ izleniyor…");

                // The watch belongs to the service, not to the engine, so it is started
                // rather than rebuilt: it is already running whenever the app is.
                StartNetworkWatch();

                // The engine exists and the network is known, so runs can be stamped.
                // Anything still unwinding from the previous engine is now superseded.
                _strategies.BeginSession(Network.Key);
            }, startToken).ConfigureAwait(false);

            SetState(ProtectionState.Running, "Koruma etkin");
        }
        catch (Exception ex)
        {
            // A driver that refuses to open would otherwise leave the machine's DNS
            // pointed at us and the state stuck on Starting, which the guard above turns
            // into a start button that does nothing for the rest of the session.
            await TeardownAsync().ConfigureAwait(false);
            SetState(ProtectionState.Stopped, $"Başlatılamadı: {UserMessages.For(ex)}");
            throw;
        }
        finally
        {
            _gate.Release();
        }

        // Detection and tuning are slow; do them after the UI is already responsive. The
        // token is the one this start created, read once here rather than off the field:
        // a stop racing in behind us replaces _lifetime, and a background task that reads
        // it late would attach itself to somebody else's session.
        var sessionToken = lifetime!.Token;
        _networkWork = _background.Track(Task.Run(() => InitialiseNetworkAsync(sessionToken), CancellationToken.None));
        _recheckWork = _background.Track(Task.Run(() => RecheckLoopAsync(sessionToken), CancellationToken.None));
        _healthWork = _background.Track(Task.Run(() => HealthLoopAsync(sessionToken), CancellationToken.None));
    }

    private void OnDomainLearned(string domain)
    {
        DomainLearned?.Invoke(domain);
        Changed?.Invoke();
    }

    private void OnLatencyChanged(LatencyOptimizationResult result)
    {
        _latencyResult = result;
        Changed?.Invoke();
    }

    /// <summary>
    /// Re-verifies the chosen recipe on a timer, so an operator changing its rules
    /// while the machine sits idle is noticed rather than waited out.
    /// </summary>
    private async Task RecheckLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var interval = Settings.RecheckIntervalSeconds;

            try
            {
                // Poll the setting on a fixed cadence so a change takes effect without
                // a restart, rather than sleeping for the old interval first.
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(interval <= 0 ? 300 : interval, 60, 21600)), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Settings.RecheckIntervalSeconds <= 0 || State is not (ProtectionState.Running or ProtectionState.Degraded))
            {
                continue;
            }

            try
            {
                var probe = await VerifyAsync(cancellationToken).ConfigureAwait(false);
                if (probe.Success)
                {
                    continue;
                }

                if (Internet != InternetState.Online)
                {
                    // Not this network's filter: there is no network. The health loop is
                    // already waiting for one.
                    continue;
                }

                AppLog.Warning($"Düzenli denetim başarısız ({DescribeOutcome(probe.Outcome)}); yöntem yeniden aranıyor.");
                await TuneAsync(StrategyWorkKind.Automatic, "düzenli denetim başarısız", cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // Superseded, not shut down: the user pressed re-tune, or the machine moved
                // networks, while this pass was waiting its turn. Returning here would end
                // the periodic check for the rest of the session over somebody else doing
                // the very work it was about to do.
                AppLog.Info("Düzenli denetim, daha yeni bir ayarlama işi tarafından devralındı.");
            }
            catch (Exception ex)
            {
                AppLog.Error("Düzenli denetim hatası", ex);
            }
        }
    }

    /// <summary>How often the watchdog looks at the parts that can stop on their own.</summary>
    private static readonly TimeSpan HealthInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often to look again while there is no internet. A cable being plugged in is
    /// announced by Windows and does not wait for this; a modem finishing its restart is
    /// announced by nobody.
    /// </summary>
    private static readonly TimeSpan OfflineInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How far past its own interval a tick has to be late before the machine is taken
    /// to have been asleep.
    /// </summary>
    private static readonly TimeSpan SleepThreshold = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Watches the three things that can stop without anybody noticing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The packet filter, the socket watcher and the loopback DNS listener all live on
    /// their own threads and can end there. Until this loop existed nothing looked: a
    /// filter released by a driver error left the window saying "Koruma etkin" over
    /// traffic that had not been protected for hours, and a DNS listener that stopped
    /// serving while the machine's resolvers still pointed at 127.0.0.1 read as a
    /// perfectly healthy app with no working internet behind it. Those are precisely the
    /// "it just cuts out sometimes" reports.
    /// </para>
    /// <para>
    /// The tick doubles as a sleep detector. Timers do not run while a laptop is
    /// suspended, so a tick that arrives far later than it was asked for is the clearest
    /// signal available that the machine has been away - and everything the app was
    /// keeping warm across that gap is stale.
    /// </para>
    /// </remarks>
    private async Task HealthLoopAsync(CancellationToken cancellationToken)
    {
        var previousTick = DateTimeOffset.UtcNow;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _healthWake.WaitAsync(
                        Internet == InternetState.Online ? HealthInterval : OfflineInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var elapsed = now - previousTick;
            previousTick = now;

            if (elapsed > HealthInterval + SleepThreshold)
            {
                OnSystemResumed($"{elapsed.TotalMinutes:F0} dakikalık duraklama");
            }

            try
            {
                await CheckHealthAsync(now, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Error("Sağlık denetimi hatası", ex);
            }
        }
    }

    /// <summary>Asks the health loop to run now instead of at its next tick.</summary>
    private void WakeHealthLoop()
    {
        try
        {
            _healthWake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake is already queued, which is all one more would achieve.
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// The machine has just come back from sleep, or from long enough away that it makes
    /// no difference.
    /// </summary>
    /// <remarks>
    /// Public because the application layer hears about this first: Windows raises a
    /// power event on resume, and acting on it is worth several seconds over waiting for
    /// the health tick to work it out from the clock. Safe to call more than once for the
    /// same wake - everything it does is a refresh.
    /// </remarks>
    public void OnSystemResumed(string reason)
    {
        AppLog.Info($"Uyanma algılandı ({reason}); bağlantı durumu yenileniyor.");

        // Every pooled HTTPS connection to the resolvers died while the machine was
        // away, and nothing on this side knows it yet. The first lookup after the lid
        // opens would otherwise be dispatched onto a dead socket and wait out its whole
        // budget, which is the pause people describe as the internet being slow to
        // wake up. The cached answers go with them: they describe the link the machine
        // went to sleep on.
        _resolver?.OnResume();
        _dnsProxy?.OnNetworkChanged();

        // A resume does not always look like a network transition to the poller, and
        // the adapter frequently comes back on a different lease than it went down on.
        NetworkMonitor? monitor;
        lock (_networkWatchGate)
        {
            monitor = _monitor;
        }

        try
        {
            monitor?.CheckNow();
        }
        catch (Exception ex)
        {
            AppLog.Error("Uyanma sonrası ağ denetimi başarısız", ex);
        }

        WakeHealthLoop();
    }

    /// <summary>Raised by the engine when it has let a filter go on its own.</summary>
    private void OnEngineFaulted(string role)
    {
        AppLog.Warning(
            $"{role} paket süzgeci kendiliğinden kapandı; trafik şu an korumasız akıyor. Yeniden açılacak.");

        if (State == ProtectionState.Running)
        {
            SetState(ProtectionState.Degraded, "Paket süzgeci kapandı; yeniden açılıyor…");
        }

        // Do not wait out the rest of the tick with the machine unprotected.
        WakeHealthLoop();
    }

    private async Task CheckHealthAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (State is not (ProtectionState.Running or ProtectionState.Degraded))
        {
            return;
        }

        RestartSocketWatcherIfNeeded(now);
        ReapplyVodafoneModeIfNeeded(now);
        await RestartDnsProxyIfNeededAsync(now, cancellationToken).ConfigureAwait(false);
        await RestartEngineIfNeededAsync(now, cancellationToken).ConfigureAwait(false);
        await ResumeWhenOnlineAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Establishes whether there is an internet connection, and if there is not, says so
    /// and leaves everything as it is.
    /// </summary>
    /// <returns>True when the caller should stop: there is nothing here to measure.</returns>
    private async Task<bool> WaitsForInternetAsync(CancellationToken cancellationToken)
    {
        var state = await InternetProbe(Network, cancellationToken).ConfigureAwait(false);
        var before = Internet;
        Internet = state;

        if (state == InternetState.Online)
        {
            return false;
        }

        if (before != state)
        {
            AppLog.Info(state == InternetState.NoNetwork
                ? "Bilgisayar bir ağa bağlı değil; bağlantı bekleniyor."
                : "Ağ var ama internet yok; bağlantı bekleniyor.");
        }

        if (State is ProtectionState.Running or ProtectionState.Degraded)
        {
            SetState(ProtectionState.Degraded, InternetCheck.NoNetworkTitle);
        }

        return true;
    }

    /// <summary>Picks the work back up once a connection that was missing has returned.</summary>
    private async Task ResumeWhenOnlineAsync(CancellationToken cancellationToken)
    {
        if (Internet == InternetState.Online
            || await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        AppLog.Info("İnternet bağlantısı geri geldi; koruma sürdürülüyor.");
        _resolver?.OnResume();
        SetState(ProtectionState.Running, "Bağlantı geldi · koruma sürdürülüyor");

        // Off this loop, which is also what reopens a filter that has dropped: a sweep
        // takes a minute and the loop has to keep looking.
        _networkWork = _background.Track(Task.Run(async () =>
        {
            try
            {
                if (_deferredDnsMode is not null)
                {
                    await ReapplyDnsForIpv6Async(cancellationToken).ConfigureAwait(false);
                }

                await TuneAsync(StrategyWorkKind.Automatic, "internet geri geldi", cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Error("Bağlantı geri geldikten sonra ayarlama başarısız", ex);
            }
        }, CancellationToken.None));
    }

    /// <summary>
    /// Puts the hotspot rule back up if its worker has gone.
    /// </summary>
    /// <remarks>
    /// The TTL worker removes its own kernel rule when it ends, which is the right thing
    /// to do - a rule with nobody draining it black-holes the adapter - but it leaves the
    /// mode switched on in the settings with nothing running behind it, and the only way
    /// back used to be moving networks or pressing the button. On a phone hotspot that is
    /// the difference between the connection working and not.
    /// </remarks>
    private void ReapplyVodafoneModeIfNeeded(DateTimeOffset now)
    {
        if (!VodafoneModeWanted(Network))
        {
            _vodafoneRecovery.Reset();
            return;
        }

        if (_ttlFix.IsActive)
        {
            _vodafoneRecovery.NoteHealthy(now);
            return;
        }

        if (!_vodafoneRecovery.ShouldAttempt(now))
        {
            return;
        }

        AppLog.Warning("vodafone: TTL kuralı düşmüş; yeniden uygulanıyor.");
        ApplyVodafoneMode();
        _vodafoneRecovery.RecordAttempt(now, _ttlFix.IsActive);
    }

    /// <summary>
    /// Reopens the socket-layer watcher when its reader has gone.
    /// </summary>
    /// <remarks>
    /// Losing it does not stop traffic, so it never announces itself; it just means every
    /// port comes back with no owner, and in the narrow scopes an unknown owner matches
    /// nothing. Protection quietly stops applying to Discord while the app goes on saying
    /// it is protecting Discord.
    /// </remarks>
    private void RestartSocketWatcherIfNeeded(DateTimeOffset now)
    {
        if (_portMap is not { } portMap)
        {
            return;
        }

        if (portMap.IsHealthy)
        {
            _portMapRecovery.NoteHealthy(now);
            return;
        }

        if (!_portMapRecovery.ShouldAttempt(now))
        {
            return;
        }

        AppLog.Warning("Süreç eşlemesi durmuş; yeniden başlatılıyor.");

        var restarted = false;
        try
        {
            restarted = portMap.Restart();
        }
        catch (Exception ex)
        {
            AppLog.Error("Süreç eşlemesi yeniden başlatılamadı", ex);
        }

        var delay = _portMapRecovery.RecordAttempt(now, restarted);
        AppLog.Info(restarted
            ? "Süreç eşlemesi yeniden başlatıldı."
            : $"Süreç eşlemesi yeniden başlatılamadı; {delay.TotalSeconds:F0} sn sonra tekrar denenecek.");
    }

    /// <summary>
    /// Rebuilds the loopback DNS listener, and puts the machine's own resolvers back if
    /// it cannot be rebuilt.
    /// </summary>
    /// <remarks>
    /// This is the one failure in the whole app that takes the internet away outright
    /// rather than degrading it: the adapters point at 127.0.0.1, so a listener that has
    /// stopped serving means nothing on the machine can resolve a name. Rebuilding is the
    /// first answer. If the port cannot be taken again, encrypted DNS is given up rather
    /// than defended - the resolvers go back to what the network handed out, which is the
    /// difference between a working machine and a dead one.
    /// </remarks>
    private async Task RestartDnsProxyIfNeededAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_dnsProxy is not { } proxy || _resolver is null)
        {
            return;
        }

        if (proxy.IsHealthy)
        {
            _dnsProxyRecovery.NoteHealthy(now);
            return;
        }

        if (!_dnsProxyRecovery.ShouldAttempt(now))
        {
            return;
        }

        AppLog.Warning("Yerel DNS sunucusu yanıt vermiyor; yeniden kuruluyor.");

        var port = proxy.Port;
        _dnsProxy = null;
        await proxy.DisposeAsync().ConfigureAwait(false);

        var replacement = CreateDnsProxy();
        if (replacement.TryStart(port))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                // A stop got in between the two. Teardown has already looked at the
                // field and found nothing, so publishing this one now would leave a
                // listener holding port 53 with nobody left to close it.
                await replacement.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _dnsProxy = replacement;
            _dnsProxyRecovery.RecordAttempt(now, true);
            AppLog.Info("Yerel DNS sunucusu yeniden kuruldu.");
            return;
        }

        await replacement.DisposeAsync().ConfigureAwait(false);
        _dnsProxyRecovery.RecordAttempt(now, false);
        AppLog.Warning(
            $"Yerel DNS sunucusu {port} numaralı portu geri alamadı; şifreli DNS bırakılıyor ve "
            + "makinenin kendi çözümleyicileri geri yükleniyor.");

        await FallBackToSystemDnsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Hands name resolution back to the network's own resolvers.
    /// </summary>
    /// <remarks>
    /// Only reached when the loopback listener is gone and cannot be brought back. Doing
    /// nothing here would leave every adapter pointed at a socket nobody is listening on.
    /// </remarks>
    private async Task FallBackToSystemDnsAsync(CancellationToken cancellationToken)
    {
        if (_dnsConfigurator is null)
        {
            return;
        }

        try
        {
            await _dnsConfigurator.RestoreAsync(cancellationToken).ConfigureAwait(false);
            DnsRestorePending = null;
            SetState(State, "Koruma etkin · şifreli DNS kapandı, ad çözümleme ağın kendi sunucularında");
        }
        catch (Exception ex)
        {
            DnsRestorePending = ex.Message;
            AppLog.Error("DNS ayarları geri yüklenemedi", ex);
        }
    }

    /// <summary>Reopens the packet filter after it has released itself.</summary>
    private async Task RestartEngineIfNeededAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_engine is not { } engine)
        {
            return;
        }

        if (!engine.NeedsRestart)
        {
            _engineRecovery.NoteHealthy(now);
            return;
        }

        if (!_engineRecovery.ShouldAttempt(now))
        {
            return;
        }

        AppLog.Warning("Paket süzgeci kapalı bulundu; yeniden açılıyor.");
        SetState(ProtectionState.Degraded, "Paket süzgeci yeniden açılıyor…");

        var reopened = false;
        try
        {
            reopened = await Task.Run(engine.Restart, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error("Paket süzgeci yeniden açılamadı", ex);
        }

        var delay = _engineRecovery.RecordAttempt(now, reopened);

        if (!reopened)
        {
            SetState(
                ProtectionState.Degraded,
                $"Paket süzgeci açılamadı; {delay.TotalSeconds:F0} sn sonra yeniden denenecek");
            return;
        }

        AppLog.Info($"Paket süzgeci yeniden açıldı (deneme {_engineRecovery.Attempts}).");
        SetState(ProtectionState.Running, "Koruma etkin · paket süzgeci yeniden açıldı");

        // Reopening the handle is not the same as the bypass working again, and the
        // window should say which of the two happened.
        try
        {
            await VerifyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error("Yeniden açılan süzgeç doğrulanamadı", ex);
        }
    }

    private async Task ConfigureDnsAsync(CancellationToken cancellationToken)
    {
        // "Leave the system alone" is applied rather than skipped. A run that was killed
        // - by a crash, by the takeover path, or by the machine losing power - leaves the
        // resolvers pointed at our loopback proxy and a snapshot on disk. Returning early
        // here meant that starting with this mode selected left the machine resolving
        // against a socket nobody is listening on: no name resolution at all, and no way
        // out of it from inside the app. Applying it puts the original servers back.
        var mode = Settings.DnsMode;
        var loopbackHasIPv6 = false;

        // A stop whose DNS restore failed deliberately leaves the previous proxy running,
        // so the machine can still resolve names. Starting again replaces it: leaving it
        // behind would leak the socket and hand port 53 to our own predecessor, which the
        // new listener would then fail to bind and quietly fall back from.
        if (_dnsProxy is not null)
        {
            AppLog.Info("Önceki yerel DNS sunucusu kapatılıyor; yerine yenisi açılacak.");
            await _dnsProxy.DisposeAsync().ConfigureAwait(false);
            _dnsProxy = null;
        }

        if (mode == DnsMode.EncryptedLoopback)
        {
            _dnsProxy = CreateDnsProxy();
            if (_dnsProxy.TryStart())
            {
                // The ::1 listeners are best effort, and pointing the machine's IPv6
                // resolver at a socket that never bound stalls name resolution for
                // everything that prefers IPv6 - which on Windows is everything.
                loopbackHasIPv6 = _dnsProxy.HasIPv6;
            }
            else
            {
                await _dnsProxy.DisposeAsync().ConfigureAwait(false);
                _dnsProxy = null;
                mode = DnsMode.PublicResolvers;
                AppLog.Warning("53 numaralı port kullanımda; şifreli DNS yerine genel çözümleyicilere geçiliyor.");
            }
        }

        // The rule can already be up: it is deliberately not gated on the engine, so a
        // start that happens while Vodafone Sınırsız Modu is running must not install the
        // public IPv6 resolvers that rule is dropping.
        var ipv6Blocked = VodafoneDropsIPv6;
        _deferredDnsMode = null;
        if (!await _dnsConfigurator!
            .ApplyAsync(mode, loopbackHasIPv6, ipv6Blocked, cancellationToken)
            .ConfigureAwait(false))
        {
            if (_dnsConfigurator.NoActiveAdapter)
            {
                // No cable, no Wi-Fi. There is nothing wrong with DNS and nothing to
                // protect yet; refusing to start over it is what used to greet somebody
                // whose modem was off with a sentence about address families. The mode is
                // written as soon as an adapter comes up.
                _deferredDnsMode = mode;
                AppLog.Info("Etkin ağ bağdaştırıcısı yok; DNS ayarı bağlantı gelince uygulanacak.");
                return;
            }

            throw new InvalidOperationException("DNS ayarları tüm adres ailelerinde uygulanamadı; kurtarma bilgisi korundu.");
        }
        Volatile.Write(ref _dnsWrittenForIpv6Drop, ipv6Blocked ? 1 : 0);
    }

    /// <summary>
    /// Builds a loopback DNS listener wired to this session.
    /// </summary>
    /// <remarks>
    /// One place, because the watchdog builds one too and a replacement that is missing
    /// the advertisement block, the hotspot's IPv6 rule or the discovery hook would be a
    /// listener that quietly behaves differently from the one it replaced.
    /// </remarks>
    private DnsProxyServer CreateDnsProxy()
    {
        var proxy = new DnsProxyServer(_resolver!, AppLog.InfoSink)
        {
            SuppressIPv6Answers = () => VodafoneDropsIPv6,

            // Read per query rather than captured, so the switch takes effect on the
            // next lookup instead of on the next start of the service.
            Sinkhole = name => Settings.BlockLunarAds && LunarAdBlock.Blocks(name),
        };

        var token = _lifetime?.Token ?? CancellationToken.None;
        proxy.NameResolved += name => _discovery?.Observe(name, token);
        return proxy;
    }

    private async Task InitialiseNetworkAsync(CancellationToken cancellationToken)
    {
        try
        {
            AdoptNetwork(NetworkFingerprint.Capture());
            await TuneAsync(StrategyWorkKind.Automatic, "ilk başlatma", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            AppLog.Error("Ağ hazırlığı başarısız", ex);
        }
    }

    /// <summary>
    /// The single entry point for every re-tune, whoever asked for it.
    /// </summary>
    /// <remarks>
    /// The start-up pass, a network change, the periodic re-check, the re-tune button and
    /// the CLI all come through here. Automatic requests for a network already being
    /// tuned join that run instead of queueing a second sweep behind it; a manual request
    /// supersedes whatever the app decided to do on its own, because the user is standing
    /// in front of it.
    /// </remarks>
    private Task<TuningResult?> TuneAsync(StrategyWorkKind kind, string reason, CancellationToken cancellationToken)
        => _strategies.RunAsync<TuningResult?>(
            kind,
            reason,
            (lease, token) => DetectAndTuneAsync(lease, reason, token),
            coalescedResult: null,
            cancellationToken);

    /// <summary>
    /// Detects the operator, reuses a cached recipe for this network if there is one,
    /// verifies it for real, and only runs the full sweep when verification fails.
    /// </summary>
    /// <remarks>
    /// Everything this writes - the engine's strategy, the network profile - goes through
    /// <paramref name="lease"/>, and the lease knows which network and which engine the
    /// run started on. A pass that is still finishing after the machine has moved
    /// therefore reports its findings to the log and changes nothing.
    /// </remarks>
    /// <summary>
    /// Builds a sweep, with or without the arm that costs the user's data.
    /// </summary>
    /// <remarks>
    /// Rebuilt per sweep rather than configured once, because whether the transfer runs is
    /// the user's decision and they can change it - or ask for one run of it - between
    /// sweeps. The probe is owned by the tuner's lifetime here; it holds one HttpClient and
    /// is disposed with the sweep that made it.
    /// </remarks>
    private StrategyTuner CreateTuner(bool measureThroughput)
    {
        var tuner = new StrategyTuner(_tester!, AppLog.InfoSink)
        {
            Throughput = measureThroughput
                ? new CloudflareThroughputProbe(_tester, log: AppLog.InfoSink)
                : null,
        };

        tuner.Progress += (name, index, total) => TuningProgress?.Invoke(name, index, total);
        return tuner;
    }

    private async Task<TuningResult?> DetectAndTuneAsync(
        StrategyLease lease,
        string reason,
        CancellationToken cancellationToken)
    {
        if (_engine is null || _tuner is null || _resolver is null)
        {
            return null;
        }

        SetState(State, "Ağ inceleniyor…");
        AppLog.Info($"Ağ inceleniyor ({reason}).");

        // Before anything is measured, let alone remembered: on a machine with no
        // internet every method fails, and that says nothing about any of them.
        if (await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await ResolveIspAsync(cancellationToken).ConfigureAwait(false);

        if (Settings.ManualStrategyId is { Length: > 0 } manualStrategy)
        {
            var forced = StrategyLibrary.Find(manualStrategy);
            if (forced is not null)
            {
                if (!lease.TryWrite(forced))
                {
                    return null;
                }

                await VerifyAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
        }

        if (Settings.Networks.TryGetValue(lease.NetworkKey, out var cached)
            && StrategyLibrary.Find(cached.StrategyId) is { } remembered)
        {
            if (!lease.TryWrite(remembered))
            {
                return null;
            }

            SetState(State, $"Kayıtlı yöntem deneniyor: {remembered.Name}");

            if (await _tuner.VerifyCurrentAsync(cancellationToken).ConfigureAwait(false))
            {
                RecordNetworkResult(lease, remembered, success: true, wasUnfiltered: cached.WasUnfiltered);
                SetState(ProtectionState.Running, $"Koruma etkin · {remembered.Name}");
                await VerifyAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            AppLog.Info("Kayıtlı yöntem artık işe yaramıyor; yeni yöntem aranıyor.");
            RecordNetworkResult(lease, remembered, success: false, wasUnfiltered: false);
        }

        if (!Settings.AutoTuneOnNetworkChange && Settings.Networks.ContainsKey(lease.NetworkKey))
        {
            return null;
        }

        var result = await _tuner
            .FindBestAsync(lease, Isp, checkUnfilteredFirst: true, cancellationToken, StrategyChosenAt)
            .ConfigureAwait(false);

        NoteSelection(result);

        if (result.Winner is not null && lease.TryWrite(result.Winner))
        {
            RecordNetworkResult(lease, result.Winner, success: true, result.NetworkWasAlreadyOpen);
            SetState(
                ProtectionState.Running,
                result.NetworkWasAlreadyOpen
                    ? "Bu ağda engel yok · koruma bekleme modunda"
                    : $"Koruma etkin · {result.Winner.Name}");
        }
        else if (result.Winner is null && lease.IsCurrent
            && !await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
        {
            SetState(ProtectionState.Degraded, "Çalışan bir yöntem bulunamadı");
        }

        if (!lease.IsCurrent)
        {
            return result;
        }

        await VerifyAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Settles which operator profile the sweep should be ordered by: the one the user
    /// forced, or the one detection finds.
    /// </summary>
    private async Task ResolveIspAsync(CancellationToken cancellationToken)
    {
        if (Settings.ManualIspProfileId is { Length: > 0 } manualIsp)
        {
            Isp = IspCatalog.ById(manualIsp);
            Detection = new IspDetection(Isp, null, null, null, null, WasAutomatic: false);
        }
        else if (_resolver is not null)
        {
            Detection = await new IspDetector(_resolver, AppLog.InfoSink)
                .DetectAsync(Network, cancellationToken)
                .ConfigureAwait(false);
            Isp = Detection.Profile;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Runs the read-only mobile hotspot checks against the network we are on now.
    /// </summary>
    /// <remarks>
    /// No persistent network state is changed or left behind. The ordinary diagnostic
    /// probes are safe to run at any time, on any network, however many times.
    /// </remarks>
    public async Task<HotspotDiagnosticResult> RunHotspotDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var network = NetworkFingerprint.Capture();
        Network = network;
        var operation = CreateHotspotDiagnosticsCancellation(cancellationToken);

        try
        {
            await ReapplyDnsForIpv6Async(operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            var result = await _hotspot.RunAsync(network, operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();

            // The check took seconds, and the user may have moved networks inside them.
            // A result is only ever shown against the network it was measured on.
            if (string.Equals(Network.Key, network.Key, StringComparison.Ordinal))
            {
                LastHotspotDiagnostics = result;
                LastHotspotFailure = null;
                Changed?.Invoke();
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Kept so the card can say the check did not finish, rather than silently
            // continuing to show the previous network's numbers as if they were fresh.
            if (string.Equals(Network.Key, network.Key, StringComparison.Ordinal))
            {
                LastHotspotFailure = ex.Message;
                Changed?.Invoke();
            }

            throw;
        }
        finally
        {
            ClearHotspotDiagnosticsCancellation(operation);
        }
    }

    /// <summary>
    /// Whether a network change should run the checks by itself.
    /// </summary>
    /// <remarks>
    /// Off by default. When on, moving to a different network costs one short pass -
    /// nine probes and a handful of reachability checks - and writes the result to the
    /// log, which is what turns "it stopped working when I switched to my phone" into
    /// something with a timestamp and an answer next to it. It is switched on for anyone
    /// the migration found using the retired TTL mode, since that is the audience.
    /// </remarks>
    public void SetHotspotDiagnostics(bool enabled)
    {
        if (Settings.HotspotDiagnostics == enabled)
        {
            return;
        }

        Settings.HotspotDiagnostics = enabled;
        ReportSave(_store.Save(Settings), "ayarlar");

        if (!enabled)
        {
            CancelHotspotDiagnostics();
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Whether the hotspot rule is dropping outbound IPv6 on the shared adapter right now.
    /// </summary>
    /// <remarks>
    /// One definition, because three things have to agree about it: the AAAA answers the
    /// local proxy suppresses, the IPv6 resolvers the app installs, and what the
    /// diagnostics card tells the user. Two of those disagreeing is what left a machine
    /// with working IPv4 and no name resolution.
    /// </remarks>
    internal bool VodafoneDropsIPv6 => _ttlFix.IsActive && _ttlFix.Settings.DropIPv6;

    /// <summary>
    /// Brings the TTL rule into line with the settings and the network under us.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one place that decides whether the rule is up. Every path that can change the
    /// answer - the switch, a network change, registering or forgetting a network, a
    /// settings edit, startup - ends here rather than opening or closing the driver
    /// handle itself, so there is a single description of when Vodafone Sınırsız Modu is
    /// actually doing something. This is the Windows counterpart of the Linux daemon's
    /// <c>_apply_vodafone</c>.
    /// </para>
    /// <para>
    /// Deliberately not gated on the engine: the rewrite has nothing to do with DPI
    /// evasion, and somebody looking at this card with protection stopped is exactly the
    /// person who wants to know whether their hotspot connection is being counted.
    /// </para>
    /// </remarks>
    /// <summary>Whether the hotspot rule should be up for the network in front of us.</summary>
    private bool VodafoneModeWanted(NetworkFingerprint network)
        => Settings.VodafoneModeEnabled
            && network.IsOnline
            && Settings.VodafoneNetworkRegistered(network);

    private void ApplyVodafoneMode()
    {
        lock (_ttlFixGate)
        {
            var network = Network;
            var wanted = VodafoneModeWanted(network);

            if (!wanted)
            {
                if (_ttlFix.IsActive)
                {
                    _ttlFix.Clear();
                    RefreshVodafoneDns();
                    AppLog.Info("vodafone: TTL kuralı kaldırıldı.");
                }

                LastVodafoneFailure = null;
                return;
            }

            var rule = new TtlFixSettings
            {
                TimeToLive = TtlFixSettings.CoerceTimeToLive(Settings.VodafoneTtl),
                DropIPv6 = Settings.VodafoneDropIPv6,
            };

            // Exactly this rule on exactly this adapter is already up. Re-applying would
            // close and reopen the driver handle - a gap in which packets leave with the
            // wrong TTL - to arrive at the state we are already in.
            if (_ttlFix.IsActive
                && _ttlFix.InterfaceIndex == network.InterfaceIndex
                && _ttlFix.Settings == rule)
            {
                return;
            }

            try
            {
                _ttlFix.Apply(network.InterfaceIndex, rule);
                RefreshVodafoneDns();
                LastVodafoneFailure = null;
                AppLog.Info($"vodafone: TTL kuralı '{network.DisplayName}' ağında etkin "
                    + $"(bağdaştırıcı {network.InterfaceIndex}, TTL={rule.TimeToLive}, "
                    + $"IPv6 {(rule.DropIPv6 ? "kapalı" : "açık")}).");
            }
            catch (Exception ex)
            {
                // Kept rather than thrown, and deliberately not narrowed to
                // TtlFixException: the caller is often a network-change notification on a
                // thread nobody owns, where an escaping exception ends the process. The
                // card has to be able to say why the mode is on but nothing is running,
                // which is what the message is for.
                LastVodafoneFailure = ex.Message;
                AppLog.Error("Vodafone modu uygulanamadı", ex);
            }
        }
    }

    /// <summary>
    /// Enables Vodafone Sınırsız Modu for the current network.
    /// </summary>
    /// <remarks>
    /// Registers the network and installs the TTL rewrite on it: outgoing packets leave
    /// at <see cref="AppSettings.VodafoneTtl"/> so the phone's own decrement puts them on
    /// the wire at 64, the value the phone's own traffic carries. The rule is scoped to
    /// the one adapter and to the networks the user registered, and it is removed when
    /// either stops being true.
    /// </remarks>
    public void EnableVodafoneModeHere()
        => EnableVodafoneMode(NetworkFingerprint.Capture());

    private void RefreshVodafoneDns()
    {
        if (_dnsProxy is { IsRunning: true } proxy)
        {
            proxy.ClearCache();
        }

        // Which IPv6 resolvers belong on this machine depends on whether the rule that
        // just went up - or just came down - is dropping outbound IPv6. Leaving the old
        // choice in place is exactly how a machine ends up pointed at public IPv6 servers
        // this process is itself black-holing: full IPv4 connectivity, and not one name
        // resolved. The rewrite flushes the cache on its way through, so it stands in for
        // the flush below rather than running alongside it.
        var written = Volatile.Read(ref _dnsWrittenForIpv6Drop);
        if (written >= 0 && (written == 1) != VodafoneDropsIPv6)
        {
            var token = _lifetime?.Token ?? CancellationToken.None;
            _ = Task.Run(() => ReapplyDnsForIpv6Async(token));
            return;
        }

        if (_dnsProxy is not { IsRunning: true })
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await DnsConfigurator.FlushCacheAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Error("Vodafone DNS önbelleği yenilenemedi", ex);
            }
        });
    }

    /// <summary>
    /// Rewrites the machine's resolvers for the hotspot rule's current IPv6 state.
    /// </summary>
    /// <remarks>
    /// Only the resolver list is redone. Restarting the loopback listener would rebind
    /// port 53 - a window in which nothing resolves at all - to arrive at the same DoH
    /// proxy that is already running. Serialised on the start/stop gate so it can never
    /// reinstall our servers underneath a stop that is putting the user's back.
    /// </remarks>
    private async Task ReapplyDnsForIpv6Async(CancellationToken cancellationToken = default)
    {
        var held = false;

        try
        {
            // Inside the try: this runs on a pool thread nobody awaits, and a shutdown
            // that disposed the gate underneath it would otherwise leave an exception
            // with no owner.
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            held = true;

            var configurator = _dnsConfigurator;

            // SystemDefault means nothing of ours is installed, so nothing of ours points
            // at an address the rule is dropping: the network's own servers stay the
            // user's to keep.
            var mode = _deferredDnsMode ?? configurator?.CurrentMode ?? DnsMode.SystemDefault;
            if (configurator is null || mode == DnsMode.SystemDefault)
            {
                return;
            }

            var dropping = VodafoneDropsIPv6;
            var loopbackHasIPv6 = mode == DnsMode.EncryptedLoopback
                && _dnsProxy is { IsRunning: true, HasIPv6: true };

            if (!await configurator
                .ApplyAsync(mode, loopbackHasIPv6, dropping, CancellationToken.None)
                .ConfigureAwait(false))
            {
                AppLog.Warning("DNS sunucuları tüm adres ailelerinde yenilenemedi; kurtarma bilgisi korundu.");
                return;
            }

            _deferredDnsMode = null;
            Volatile.Write(ref _dnsWrittenForIpv6Drop, dropping ? 1 : 0);
            AppLog.Info("vodafone: ad çözümleme sunucuları yenilendi "
                + $"(IPv6 {(dropping ? "düşürülüyor" : "geçiyor")}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown owns the gate and will restore DNS. A queued refresh must
            // finish without waiting for that gate while teardown drains its tasks.
        }
        catch (Exception ex)
        {
            AppLog.Error("Vodafone DNS sunucuları yenilenemedi", ex);
        }
        finally
        {
            if (held)
            {
                _gate.Release();
            }
        }
    }

    internal void EnableVodafoneMode(NetworkFingerprint network)
    {
        ArgumentNullException.ThrowIfNull(network);

        if (!network.IsOnline)
        {
            throw new InvalidOperationException(NotOnlineMessage);
        }

        Network = network;
        Settings.RememberVodafoneNetwork(network);
        Settings.VodafoneModeEnabled = true;
        Settings.HotspotDiagnostics = true;
        ReportSave(_store.Save(Settings), "ayarlar");
        ApplyVodafoneMode();
        Changed?.Invoke();
    }

    /// <summary>
    /// Turns the mode off without erasing remembered networks or removing the
    /// always-available manual diagnostics.
    /// </summary>
    public void DisableVodafoneMode()
    {
        if (!Settings.VodafoneModeEnabled && !Settings.HotspotDiagnostics)
        {
            // The switch is already off, but a rule can still be up: a failed save, or a
            // settings file replaced underneath us. Off has to mean the adapter is clean.
            ApplyVodafoneMode();
            return;
        }

        Settings.VodafoneModeEnabled = false;
        Settings.HotspotDiagnostics = false;
        ReportSave(_store.Save(Settings), "ayarlar");
        ApplyVodafoneMode();
        CancelHotspotDiagnostics();
        Changed?.Invoke();
    }

    /// <summary>
    /// Changes what outgoing packets are rewritten to, and re-applies the rule.
    /// </summary>
    /// <remarks>
    /// A value at or below the guard is refused rather than stored: it would rewrite the
    /// engine's own low-TTL decoy packets, which is how every fake-packet strategy in the
    /// library stops working without anything reporting a failure.
    /// </remarks>
    /// <exception cref="TtlFixException">The value is outside the usable range.</exception>
    public void SetVodafoneTtl(int ttl)
    {
        TtlFixSettings.ValidateTimeToLive(ttl);

        if (Settings.VodafoneTtl == ttl)
        {
            return;
        }

        Settings.VodafoneTtl = ttl;
        ReportSave(_store.Save(Settings), "ayarlar");
        ApplyVodafoneMode();
        Changed?.Invoke();
    }

    /// <summary>Whether outbound IPv6 is dropped on the shared adapter while active.</summary>
    public void SetVodafoneDropIPv6(bool drop)
    {
        if (Settings.VodafoneDropIPv6 == drop)
        {
            return;
        }

        Settings.VodafoneDropIPv6 = drop;
        ReportSave(_store.Save(Settings), "ayarlar");
        ApplyVodafoneMode();
        Changed?.Invoke();
    }

    /// <summary>
    /// Remembers the network we are on now, without changing whether the mode is on.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="EnableVodafoneModeHere"/> because they are separate
    /// intentions. Registering was only reachable by enabling, so a user already running
    /// the mode who moved to a new network was told to switch it off and on again to
    /// record the network they were sitting on - two state changes and a diagnostics
    /// cancellation to achieve a list insertion.
    /// </remarks>
    /// <returns>False when there is no network to remember, or it is already known.</returns>
    public bool RememberCurrentVodafoneNetwork()
    {
        var network = NetworkFingerprint.Capture();
        if (!network.IsOnline)
        {
            throw new InvalidOperationException(NotOnlineMessage);
        }

        Network = network;
        if (Settings.VodafoneNetworkRegistered(network))
        {
            // Already known, but the session identity may have moved on. Writing it back
            // keeps the entry describing this connection rather than an expired one.
            if (Settings.RefreshVodafoneNetworkIdentity(network))
            {
                ReportSave(_store.Save(Settings), "ayarlar");
            }

            // Whether or not the identity moved: this is also the button somebody
            // presses when the mode is on and the rule is not up, so it re-tries.
            ApplyVodafoneMode();
            Changed?.Invoke();
            return false;
        }

        Settings.RememberVodafoneNetwork(network);

        ReportSave(_store.Save(Settings), "ayarlar");

        // Registering the network we are on is what makes the mode apply here, so the
        // rule goes up now rather than on the next network change.
        ApplyVodafoneMode();
        Changed?.Invoke();
        return true;
    }

    /// <summary>Forgets one per-network registration.</summary>
    public void ForgetVodafoneNetwork(string key)
    {
        if (!Settings.ForgetVodafoneNetwork(key))
        {
            return;
        }

        ReportSave(_store.Save(Settings), "ayarlar");

        // Forgetting the network under us un-gates the rule, so it comes down here.
        ApplyVodafoneMode();
        Changed?.Invoke();
    }

    /// <summary>
    /// Removes anything an older build's hotspot TTL mode left behind.
    /// </summary>
    /// <remarks>
    /// Idempotent, and safe on a machine that never had the old mode: the migration is a
    /// pure function of the legacy fields, so calling this twice - or on a clean install -
    /// does nothing the second time. It exists as its own entry point because "off" has
    /// to keep working from the command line and the uninstaller, not only through a
    /// settings load.
    /// </remarks>
    public HotspotMigrationResult CleanUpLegacyHotspotConfiguration()
    {
        var migration = HotspotLegacyMigration.Apply(Settings, DateTimeOffset.UtcNow);

        if (migration.Changed)
        {
            AppLog.Info($"Eski hotspot yapılandırması taşındı. {migration.Summary}");
        }

        // Saved either way: the legacy fields are cleared on every pass, and persisting
        // that is the whole point of an explicit cleanup call.
        ReportSave(_store.Save(Settings), "ayarlar");

        // The pass can switch the mode on, for a file written before the current field
        // names existed. Whatever it decided has to reach the adapter.
        ApplyVodafoneMode();
        Changed?.Invoke();

        return migration;
    }

    /// <summary>
    /// Everything that happens when the machine moves to a different network.
    /// </summary>
    /// <remarks>
    /// Internal rather than private so the transition can be driven in a test: the real
    /// entry point is a Windows notification, and the behaviour that matters here - the
    /// hotspot checks still running with the engine stopped - cannot be reached any
    /// other way off Windows.
    /// </remarks>
    internal void OnNetworkChanged(NetworkFingerprint fingerprint)
    {
        if (_socialRuntime is not null && !string.Equals(Network.Key, fingerprint.Key, StringComparison.Ordinal))
            _ = _socialRuntime.Coordinator.StopAsync("CONTEXT_CHANGED");
        AdoptNetwork(fingerprint);

        // DHCP/RA can replace DNS even when the adapter index and TTL rule did not
        // change. Renew before diagnostics, including networks with diagnostics off.
        var dnsToken = _lifetime?.Token ?? CancellationToken.None;
        var dnsRefresh = _background.Track(Task.Run(async () =>
        {
            if (fingerprint.IsOnline && string.Equals(Network.Key, fingerprint.Key, StringComparison.Ordinal))
            {
                await ReapplyDnsForIpv6Async(dnsToken).ConfigureAwait(false);
            }
        }));

        // A different network means the previous diagnostics describe a link that is no
        // longer under us, so the panel goes back to "not run here yet".
        LastHotspotDiagnostics = null;
        LastHotspotFailure = null;
        Changed?.Invoke();

        // The checks come first and are not gated on the engine's lifetime. They are a
        // description of the connection, not part of protecting it, and tying them to
        // the engine token meant that with protection stopped - which is when somebody
        // is most likely to be looking at why their hotspot is not working - moving
        // networks did nothing at all. CreateHotspotDiagnosticsCancellation still links
        // the engine's token whenever there is a running engine to shut them down with.
        if (ShouldRunHotspotDiagnostics(Settings, fingerprint))
        {
            var diagnostics = CreateHotspotDiagnosticsCancellation(CancellationToken.None);
            // Always enter the delegate so its finally block disposes the linked source,
            // even if shutdown cancels it between creation and queueing.
            _ = Task.Run(() => RunHotspotDiagnosticsOnTransitionAsync(fingerprint, diagnostics, dnsRefresh));
        }
        else
        {
            CancelHotspotDiagnostics();
        }

        var token = _lifetime?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested)
        {
            // No engine to re-tune. Everything above has already run.
            return;
        }

        // Re-tuning happens off the event thread so the OS notification returns at once.
        // Tracked and started with CancellationToken.None: a task the scheduler never ran
        // because its token was already cancelled leaves teardown waiting on something
        // that will not run, and the run's own cancellation is handled inside instead.
        _networkWork = _background.Track(Task.Run(
            async () =>
            {
                try
                {
                    await TuneAsync(
                            StrategyWorkKind.Automatic,
                            $"'{fingerprint.DisplayName}' ağına geçildi",
                            token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    AppLog.Error("Ağ değişikliği sonrası ayarlama başarısız", ex);
                }
            },
            CancellationToken.None));
    }

    internal static bool ShouldRunHotspotDiagnostics(AppSettings settings, NetworkFingerprint fingerprint)
        => settings.HotspotDiagnostics
            && (!settings.VodafoneModeEnabled
                || settings.VodafoneModeNetworks.Count == 0
                || settings.VodafoneNetworkRegistered(fingerprint));

    /// <summary>
    /// Runs the checks after a transition, off the notification thread.
    /// </summary>
    /// <remarks>
    /// Failure here is worth a log line and nothing else: the diagnostics are an
    /// explanation of the network, not a part of making it work, so nothing downstream
    /// waits on them and a network that is still settling simply produces a poor report.
    /// </remarks>
    private async Task RunHotspotDiagnosticsOnTransitionAsync(
        NetworkFingerprint fingerprint,
        CancellationTokenSource operation,
        Task? dnsRefresh = null)
    {
        var token = operation.Token;

        try
        {
            if (dnsRefresh is not null) await dnsRefresh.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!string.Equals(Network.Key, fingerprint.Key, StringComparison.Ordinal)) return;
            AppLog.Info($"hotspot.diagnostics: '{fingerprint.DisplayName}' ağına geçildi; bağlantı inceleniyor.");

            var result = await _hotspot.RunAsync(fingerprint, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // Only if we are still on the network this describes. A second transition
            // while this ran would otherwise leave the panel showing the wrong link.
            if (string.Equals(Network.Key, fingerprint.Key, StringComparison.Ordinal))
            {
                LastHotspotDiagnostics = result;
                Changed?.Invoke();
            }

            AppLog.Info($"hotspot.diagnostics: internet {(result.HasInternet ? "var" : "yok")}, "
                + $"DNS {(result.DnsWorks ? "çalışıyor" : "çalışmıyor")}, IPv6 {(result.Ipv6Works ? "çalışıyor" : "yok")}.");
        }
        catch (OperationCanceledException)
        {
            // Shutting down, or a newer network change took over.
        }
        catch (Exception ex)
        {
            AppLog.Error("Ağ değişikliği sonrası hotspot tanılaması başarısız", ex);
        }
        finally
        {
            ClearHotspotDiagnosticsCancellation(operation);
        }
    }

    private CancellationTokenSource CreateHotspotDiagnosticsCancellation(CancellationToken callerToken)
    {
        var lifetimeToken = State == ProtectionState.Stopped
            ? CancellationToken.None
            : _lifetime?.Token ?? CancellationToken.None;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, lifetimeToken);
        CancellationTokenSource? previous;

        lock (_hotspotDiagnosticsGate)
        {
            previous = _hotspotDiagnosticsCancellation;
            _hotspotDiagnosticsCancellation = operation;
        }

        CancelWithoutRacingDispose(previous);
        return operation;
    }

    private void CancelHotspotDiagnostics()
    {
        CancellationTokenSource? operation;
        lock (_hotspotDiagnosticsGate)
        {
            operation = _hotspotDiagnosticsCancellation;
            _hotspotDiagnosticsCancellation = null;
        }

        CancelWithoutRacingDispose(operation);
    }

    private void ClearHotspotDiagnosticsCancellation(CancellationTokenSource operation)
    {
        lock (_hotspotDiagnosticsGate)
        {
            if (ReferenceEquals(_hotspotDiagnosticsCancellation, operation))
            {
                _hotspotDiagnosticsCancellation = null;
            }
        }

        operation.Dispose();
    }

    private static void CancelWithoutRacingDispose(CancellationTokenSource? operation)
    {
        try
        {
            operation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion can win the race after the source was removed from the field.
        }
    }

    private void OnHostRewritten(string host, string strategyId) => HostRewritten?.Invoke(host, strategyId);

    /// <summary>Runs the full discord.com check and updates the visible status.</summary>
    public async Task<ProbeResult> VerifyAsync(CancellationToken cancellationToken = default)
    {
        if (_tester is null)
        {
            var offline = new ProbeResult(ProbeOutcome.DnsFailed, TimeSpan.Zero, "servis çalışmıyor");
            LastProbe = offline;
            LastVerifiedAt = null;
            return offline;
        }

        var result = await _tester.ProbeAsync(ConnectivityTester.PrimaryHost, fetchHttp: true, cancellationToken)
            .ConfigureAwait(false);

        LastProbe = result;
        LastProbeAt = DateTimeOffset.Now;

        if (result.Success)
        {
            LastVerifiedAt = LastProbeAt;
        }

        if (result.Success)
        {
            Internet = InternetState.Online;
        }
        else if (await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
        {
            return result;
        }

        if (State is ProtectionState.Running or ProtectionState.Degraded)
        {
            SetState(
                result.Success ? ProtectionState.Running : ProtectionState.Degraded,
                result.Success
                    ? $"discord.com erişilebilir · {result.Elapsed.TotalMilliseconds:F0} ms"
                    : $"discord.com erişilemiyor · {DescribeOutcome(result.Outcome)}");
        }

        return result;
    }

    public async Task<IReadOnlyList<(string Host, ProbeResult Result)>> VerifyAllAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<(string, ProbeResult)>();
        if (_tester is null)
        {
            return results;
        }

        foreach (var host in ConnectivityTester.DiscordEndpoints)
        {
            var probe = await _tester.ProbeAsync(host, fetchHttp: false, cancellationToken).ConfigureAwait(false);
            results.Add((host, probe));
        }

        return results;
    }

    /// <summary>Forces a fresh sweep, ignoring anything cached for this network.</summary>
    /// <remarks>
    /// A manual run through the same coordinator every automatic one uses, so the button,
    /// the tray menu and the CLI cannot end up sweeping alongside the timer: this one
    /// supersedes whatever the app had started for itself.
    /// </remarks>
    /// <param name="measureThroughput">
    /// Also measure what each shortlisted candidate does to the link's throughput. This
    /// costs the user's data - see <see cref="ThroughputCostBytes"/> - so it is only ever
    /// true because they asked, either for this run or as a stored preference.
    /// </param>
    public Task<TuningResult?> RetuneAsync(bool measureThroughput, CancellationToken cancellationToken = default)
    {
        if (_engine is null || _tuner is null)
        {
            return Task.FromResult<TuningResult?>(null);
        }

        return _strategies.RunAsync<TuningResult?>(
            StrategyWorkKind.Manual,
            measureThroughput ? "elle yeniden ayarlama (hız ölçümlü)" : "elle yeniden ayarlama",
            (lease, token) => RetuneAsync(lease, measureThroughput, token),
            coalescedResult: null,
            cancellationToken);
    }

    public Task<TuningResult?> RetuneAsync(CancellationToken cancellationToken = default)
        => RetuneAsync(Settings.MeasureThroughputDuringTuning, cancellationToken);

    /// <summary>
    /// Roughly how much data a throughput-measuring sweep would move, so the interface can
    /// say so before the user starts one rather than after.
    /// </summary>
    public long ThroughputCostBytes => StrategyTuner.DefaultThroughputCostBytes;

    private async Task<TuningResult?> RetuneAsync(
        StrategyLease lease,
        bool measureThroughput,
        CancellationToken cancellationToken)
    {
        if (_tuner is null)
        {
            return null;
        }

        if (await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // Persisted straight away: a sweep that ends without a winner used to leave the
        // discarded profile on disk, so the next launch started on the very recipe the
        // user had just asked us to stop using.
        if (Settings.Networks.Remove(lease.NetworkKey))
        {
            ReportSave(_store.SaveNetworks(Settings), "ağ profilleri");
        }

        // The operator is settled again first. Without this, switching back to automatic
        // detection left the sweep ordered by the profile the user had just deselected.
        await ResolveIspAsync(cancellationToken).ConfigureAwait(false);

        // A throughput-measuring sweep gets its own tuner and its own HTTP client, disposed
        // with the run: the long-lived one must not keep a connection pool alive for a
        // measurement the user asked for once.
        using var sweep = measureThroughput ? CreateTuner(measureThroughput: true) : null;
        var tuner = sweep ?? _tuner;

        var result = await tuner
            .FindBestAsync(lease, Isp, checkUnfilteredFirst: true, cancellationToken, StrategyChosenAt)
            .ConfigureAwait(false);

        NoteSelection(result);

        if (result.Winner is not null && lease.TryWrite(result.Winner))
        {
            RecordNetworkResult(lease, result.Winner, success: true, result.NetworkWasAlreadyOpen);
            SetState(ProtectionState.Running, $"Koruma etkin · {result.Winner.Name}");
        }
        else if (result.Winner is null && lease.IsCurrent
            && !await WaitsForInternetAsync(cancellationToken).ConfigureAwait(false))
        {
            SetState(ProtectionState.Degraded, "Çalışan bir yöntem bulunamadı");
        }

        if (!lease.IsCurrent)
        {
            return result;
        }

        await VerifyAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public void ApplyScope(ProtectionScope scope)
    {
        _ = InvalidateSocialSettingsContext();
        Settings.Scope = scope;
        _matcher.Scope = scope;
        ReportSave(_store.Save(Settings), "ayarlar");
        SetState(State, StatusDetail);
        AppLog.Info($"Koruma kapsamı: {DescribeScope(scope)}");
    }

    public void ApplyManualStrategy(string? strategyId)
    {
        var socialStop = InvalidateSocialSettingsContext();
        Settings.ManualStrategyId = strategyId;
        ReportSave(_store.Save(Settings), "ayarlar");

        if (socialStop is not null)
        {
            _background.Track(ApplySelectedStrategyAfterSocialAsync(socialStop, strategyId));
            return;
        }

        if (_engine is not null && StrategyLibrary.Find(strategyId) is { } strategy)
        {
            // Through the coordinator like every other write, and as a supersede: the
            // user picking a recipe by hand outranks a sweep that is still measuring
            // candidates, whose restore on the way out would otherwise undo this.
            _strategies.ApplyImmediate("elle seçilen yöntem", strategy);
            SetState(State, $"Koruma etkin · {strategy.Name}");
        }
    }

    public void ApplyManualIsp(string? ispProfileId)
    {
        _ = InvalidateSocialSettingsContext();
        Settings.ManualIspProfileId = ispProfileId;
        ReportSave(_store.Save(Settings), "ayarlar");

        if (ispProfileId is null)
        {
            // Back to automatic. Keeping the forced profile as the answer is what made
            // "Otomatik algıla" look like it did nothing: the status line went on naming
            // the operator the user had just deselected, and the next sweep was still
            // ordered by it. Cleared here; detection fills it in again.
            Isp = IspCatalog.Unknown;
            Detection = null;
        }
        else
        {
            Isp = IspCatalog.ById(ispProfileId);
            Detection = new IspDetection(Isp, null, null, null, null, WasAutomatic: false);
        }

        Changed?.Invoke();
    }

    public void ApplyQuicSetting(bool blockQuic)
    {
        _ = InvalidateSocialSettingsContext();
        Settings.BlockQuicHandshakes = blockQuic;
        ReportSave(_store.Save(Settings), "ayarlar");

        if (_engine is not null)
        {
            _engine.BlockQuicHandshakes = blockQuic;
        }
    }

    /// <summary>
    /// Turns the Lunar Client advertisement block on or off, and makes it true now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There are two layers and neither of them is on the packet path, which is why this
    /// cannot cost a millisecond of ping or a byte of throughput. The resolver refuses
    /// the names from a hash set, before its own cache and before anything is sent; the
    /// hosts file has the Windows resolver refuse them for every process on the machine,
    /// running or not. Traffic that is not to a blocked name is not looked at by either.
    /// </para>
    /// <para>
    /// Flushing the Windows cache is what makes the switch immediate rather than
    /// eventual: without it a name resolved a minute ago keeps its old answer until that
    /// answer expires, in both directions. The proxy's own cache needs no such treatment,
    /// because a sinkholed answer is returned before the cache is consulted and is never
    /// written into it - so switching the block off cannot leave a stale zero behind.
    /// </para>
    /// </remarks>
    public async Task<LunarAdBlockState> ApplyLunarAdBlockAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        Settings.BlockLunarAds = enabled;
        ReportSave(_store.Save(Settings), "ayarlar");

        var hosts = await Task
            .Run(() => _hostsBlocklist.Apply(enabled, LunarAdBlock.HostsFileNames), cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Unconditional, because the switch has just moved and the Windows cache is
            // holding answers from before it did - a real advertisement address on the
            // way in, a sinkholed one on the way out. Both are wrong now, and neither
            // layer of the block can reach into that cache to say so.
            await DnsConfigurator.FlushCacheAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The block is in place either way; the machine just keeps answering the
            // handful of names it already had until they age out.
            AppLog.Error("Reklam engeli sonrası DNS önbelleği temizlenemedi", ex);
        }

        AppLog.Info(enabled
            ? "Lunar Client reklam engeli açıldı."
            : "Lunar Client reklam engeli kapatıldı.");

        var state = DescribeLunarAdBlock(hosts);
        Changed?.Invoke();
        return state;
    }

    /// <summary>
    /// Puts the hosts file back in line with the setting, without changing the setting.
    /// </summary>
    /// <remarks>
    /// Run on start so a block the user asked for survives anything that edited the file
    /// while the app was not running, and so a block they turned off on another machine's
    /// copy of the settings is not left behind on this one.
    /// </remarks>
    public LunarAdBlockState SyncLunarAdBlock()
        => DescribeLunarAdBlock(_hostsBlocklist.Apply(Settings.BlockLunarAds, LunarAdBlock.HostsFileNames));

    /// <summary>Where the two layers of the advertisement block actually stand.</summary>
    public LunarAdBlockState DescribeLunarAdBlock()
        => DescribeLunarAdBlock(null);

    private LunarAdBlockState DescribeLunarAdBlock(HostsBlocklistResult? hosts)
    {
        var enabled = Settings.BlockLunarAds;

        if (hosts is { } written)
        {
            _hostsBlockApplied = enabled && written.Applied;
            _hostsBlockDetail = written.Detail;
        }

        return new LunarAdBlockState(
            Enabled: enabled,
            ResolverActive: enabled && _dnsProxy is { IsRunning: true },
            HostsFileActive: enabled && _hostsBlockApplied,
            BlockedAnswers: _dnsProxy?.SinkholedAnswers ?? 0,
            Detail: _hostsBlockDetail);
    }

    public void SaveSettings()
    {
        ApplySettingsToMatcher();
        ReportSave(_store.Save(Settings), "ayarlar");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_socialRuntime is not null) await _socialRuntime.Coordinator.StopAsync().ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == ProtectionState.Stopped)
            {
                return;
            }

            SetState(ProtectionState.Stopping, "Durduruluyor…");

            // Putting the DNS back shells out to netsh and closing the driver blocks
            // until the packet threads come out of the kernel. The stop button is on
            // the dispatcher, so this gets the same hop off it that starting does.
            var outcome = await Task.Run(TeardownAsync).ConfigureAwait(false);

            ReportSave(_store.Save(Settings), "ayarlar");

            if (outcome.DnsRestoreFailure is { } dnsFailure)
            {
                // The engine is down but the machine's resolvers are still pointed at our
                // proxy, which is why the proxy is deliberately still running: reporting
                // this as a clean stop would leave the user with working name resolution
                // that disappears the moment they close the app.
                DnsRestorePending = dnsFailure.Message;
                SetState(ProtectionState.Stopped, $"Koruma kapalı · DNS geri yüklenemedi: {UserMessages.For(dnsFailure)}");
                throw new InvalidOperationException(
                    $"Koruma durduruldu, ancak DNS ayarları geri yüklenemedi: {dnsFailure.Message}",
                    dnsFailure);
            }

            DnsRestorePending = null;

            // The verification described traffic going through an engine that is now
            // gone. Keeping it would let a stopped app go on claiming the site was
            // reachable "3 minutes ago" as though the protection were still doing it.
            LastVerifiedAt = null;
            LastProbeAt = null;
            LastProbe = null;
            Internet = InternetState.Online;
            _deferredDnsMode = null;
            SetState(ProtectionState.Stopped, "Koruma kapalı");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Set when a stop could not put the machine's DNS back, cleared when one could.
    /// </summary>
    /// <remarks>
    /// The recovery snapshot is kept on disk and the loopback proxy is left running, so
    /// names still resolve; the separate recovery process and the watchdog handle the
    /// rest. What must not happen is the app reporting a clean shutdown over it.
    /// </remarks>
    public string? DnsRestorePending { get; private set; }

    /// <summary>
    /// Puts everything the start built back the way it was. Each step stands on its own
    /// so a start that fell over half way through can call it with the same result.
    /// </summary>
    /// <remarks>Expects the gate to be held, and never touches it.</remarks>
    private async Task<TeardownOutcome> TeardownAsync()
    {
        // Everything running in the background hangs off this token, so it goes first:
        // nothing should still be reaching for the objects about to be disposed.
        if (_lifetime is not null)
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }

        // The engine is going away, so every lease handed out against it is invalid from
        // here on - including the ones held by work that has not noticed the cancellation
        // yet, and which would otherwise write its findings onto the engine that replaces
        // it during a quick stop/start.
        _strategies.EndSession();

        CancelHotspotDiagnostics();

        // Asking is not finishing. Waiting here is what stops a probe that is still in
        // flight from reaching a disposed resolver; the budget is short because a task
        // wedged in a kernel call must delay shutdown by seconds rather than forever, and
        // anything still running has already lost the right to write anything.
        if (!await _background.DrainAsync(TeardownBudget).ConfigureAwait(false))
        {
            AppLog.Warning(
                $"Arka plan işleri {TeardownBudget.TotalSeconds:F0} saniyede bitmedi; kapatmaya devam ediliyor.");
        }

        if (_discovery is not null)
        {
            _discovery.DomainLearned -= OnDomainLearned;
            _discovery.Dispose();
            _discovery = null;
        }

        if (_engine is not null)
        {
            _engine.HostRewritten -= OnHostRewritten;
            _engine.Faulted -= OnEngineFaulted;
            _engine.Dispose();
            _engine = null;
        }

        _portMap?.Dispose();
        _portMap = null;

        // DNS must go back before the proxy dies, or the machine is left pointing
        // at a socket nobody is listening on.
        Exception? dnsRestoreFailure = null;
        if (_dnsConfigurator is not null)
        {
            try
            {
                await _dnsConfigurator.RestoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Kept and reported rather than thrown from here. Throwing abandoned the
                // rest of the teardown, so the resolver and the tester stayed live under
                // a service that said it was stopping, and the caller got an exception
                // with a half dismantled object behind it.
                dnsRestoreFailure = ex;
                AppLog.Error("DNS ayarları geri yüklenemedi", ex);
            }
        }

        if (dnsRestoreFailure is null)
        {
            if (_dnsProxy is not null)
            {
                await _dnsProxy.DisposeAsync().ConfigureAwait(false);
                _dnsProxy = null;
            }

            _resolver?.Dispose();
            _resolver = null;
            _tester = null;
        }
        else
        {
            // The adapters still point at 127.0.0.1, so closing the listener here would
            // take name resolution off the machine entirely - a far worse outcome than a
            // proxy that outlives the engine until the restore can be retried.
            AppLog.Warning(
                "Yerel DNS sunucusu açık bırakıldı: bağdaştırıcılar hâlâ 127.0.0.1 adresine bakıyor.");
            _tester = null;
        }

        _tuner?.Dispose();
        _tuner = null;
        _dnsConfigurator = dnsRestoreFailure is null ? null : _dnsConfigurator;
        return new TeardownOutcome(dnsRestoreFailure);
    }

    /// <summary>How long a stop waits for background work before carrying on without it.</summary>
    private static readonly TimeSpan TeardownBudget = TimeSpan.FromSeconds(5);

    /// <summary>What a teardown could not finish.</summary>
    private readonly record struct TeardownOutcome(Exception? DnsRestoreFailure);

    private BypassStrategy ResolveInitialStrategy()
    {
        if (StrategyLibrary.Find(Settings.ManualStrategyId) is { } manual)
        {
            return manual;
        }

        var key = NetworkFingerprint.Capture().Key;
        if (Settings.Networks.TryGetValue(key, out var cached) && StrategyLibrary.Find(cached.StrategyId) is { } remembered)
        {
            return remembered;
        }

        return StrategyLibrary.Default;
    }

    /// <summary>
    /// Writes what a run learned into the profile of the network that run was measuring.
    /// </summary>
    /// <remarks>
    /// Keyed off the lease rather than off <see cref="Network"/>. Reading the live field
    /// at write time is what let a sweep begun on one network file its verdict under the
    /// key of the network the machine had since moved to - the numbers were real, the
    /// heading was not, and the next launch started on a recipe measured somewhere else.
    /// </remarks>
    /// <summary>
    /// Keeps the selection and the moment it was made, for the interface and for the
    /// policy's dwell rule.
    /// </summary>
    /// <remarks>
    /// The timestamp moves only when the profile actually changes. A sweep that measured
    /// four candidates and concluded that the one already installed is still the right
    /// answer has confirmed it, not re-chosen it, and restarting its dwell would mean a
    /// profile could be protected from replacement for ever by repeated confirmations.
    /// </remarks>
    private void NoteSelection(TuningResult result)
    {
        if (result.Selection is { } selection)
        {
            LastSelection = selection;
        }

        if (result.Winner is not null && result.Winner.Id != _lastChosenStrategyId)
        {
            _lastChosenStrategyId = result.Winner.Id;
            StrategyChosenAt = DateTimeOffset.UtcNow;
        }
    }

    private void RecordNetworkResult(StrategyLease lease, BypassStrategy strategy, bool success, bool wasUnfiltered)
    {
        if (!lease.IsCurrent)
        {
            AppLog.Info(
                $"network.stale: '{lease.Reason}' işi '{lease.NetworkKey}' ağının profilini yazmak istedi; "
                + "ağ değiştiği için yazılmadı.");
            return;
        }

        var existing = Settings.Networks.GetValueOrDefault(lease.NetworkKey);

        Settings.Networks[lease.NetworkKey] = new NetworkProfile
        {
            Key = lease.NetworkKey,
            DisplayName = Network.DisplayName,
            IspProfileId = Isp.Id,
            StrategyId = strategy.Id,
            WasUnfiltered = wasUnfiltered,
            LastVerified = DateTimeOffset.UtcNow,
            SuccessCount = (existing?.SuccessCount ?? 0) + (success ? 1 : 0),
            FailureCount = (existing?.FailureCount ?? 0) + (success ? 0 : 1),
        };

        ReportSave(_store.SaveNetworks(Settings), "ağ profilleri");
    }

    private void ApplySettingsToMatcher()
    {
        _matcher.Scope = Settings.Scope;

        // Whole lists at a time: the packet path must never see one half emptied.
        _matcher.ExtraDomains.Replace(Settings.ExtraDomains);
        _matcher.ExcludedDomains.Replace(Settings.ExcludedDomains);
        _matcher.LearnedDomains.Replace(_learned.Domains);

        if (_discovery is not null)
        {
            _discovery.Enabled = Settings.AutoDiscoverBlockedSites;
        }
    }

    /// <summary>
    /// The last settings write that did not land, or null when the file is current.
    /// </summary>
    /// <remarks>
    /// The store used to swallow write failures, so a machine whose profile directory was
    /// read-only showed a settings screen that quietly reverted itself on every launch.
    /// The setting still applies for this session - the user asked for it - but they are
    /// now told it is not saved, and can ask for it to be written again.
    /// </remarks>
    public ConfigSaveResult? LastSaveFailure { get; private set; }

    /// <summary>Raised when a save starts or stops failing, never on every repeat.</summary>
    public event Action<ConfigSaveResult?>? SaveStatusChanged;

    private readonly Lock _saveStatusGate = new();

    /// <summary>
    /// Records the outcome of a save and notifies only when the answer changed.
    /// </summary>
    /// <remarks>
    /// The periodic re-check writes profiles, so reporting every failure would put an
    /// identical banner on screen every few minutes for as long as the disk stayed full.
    /// A repeat of the same failure is silent; recovering from one is not.
    /// </remarks>
    private void ReportSave(ConfigSaveResult result, string what)
    {
        bool changed;
        lock (_saveStatusGate)
        {
            var previous = LastSaveFailure;
            if (result.Succeeded)
            {
                changed = previous is not null;
                LastSaveFailure = null;
            }
            else
            {
                changed = previous is null || previous.Value.Failure != result.Failure;
                LastSaveFailure = result;
            }
        }

        if (!changed)
        {
            return;
        }

        if (result.Succeeded)
        {
            AppLog.Info($"config.save: {what} yeniden kaydedilebiliyor.");
        }
        else
        {
            AppLog.Warning($"config.save: {what} kaydedilemedi ({result.Detail}). {result.Describe()}");
        }

        SaveStatusChanged?.Invoke(LastSaveFailure);
        Changed?.Invoke();
    }

    /// <summary>
    /// Tries the failed write again, on the user's request.
    /// </summary>
    /// <returns>True when the settings are on disk again.</returns>
    public bool RetrySave()
    {
        var result = _store.Save(Settings);
        ReportSave(result, "ayarlar");
        return result.Succeeded;
    }

    /// <summary>
    /// Takes a consistent, masked picture of the app as it is right now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reads state that already exists and starts nothing: no probe, no load test, no
    /// connection change. A user asking what their machine looks like must be answered
    /// about the machine they asked about, not about one the question disturbed.
    /// </para>
    /// <para>
    /// Every identifying value goes through the redactor here, at the one point where the
    /// snapshot is assembled, so nothing downstream can leak one by forgetting to call it.
    /// Where there is no measurement the row says "ölçülmedi" rather than a zero.
    /// </para>
    /// </remarks>
    public DiagnosticSnapshot CaptureDiagnostics()
    {
        var redactor = new DiagnosticRedactor();
        var network = Network;

        // Registered first so these values are already aliased when the log tail and the
        // free-text rows below are masked.
        redactor.Register(RedactionKind.Network, network.Ssid, network.DisplayName, network.Key);
        redactor.Register(RedactionKind.Bssid, network.Bssid);
        redactor.Register(RedactionKind.Mac, network.GatewayMac);
        redactor.Register(RedactionKind.Address, network.GatewayAddress);
        redactor.Register(RedactionKind.Adapter, network.AdapterName, network.AdapterId);
        redactor.Register(RedactionKind.Host, Settings.Latency.TargetHost, Settings.Latency.PinnedEndpoint);
        redactor.Register(RedactionKind.Host, [.. Settings.ExtraDomains]);
        redactor.Register(RedactionKind.Host, [.. Settings.ExcludedDomains]);
        redactor.Register(RedactionKind.Network, [.. Settings.VodafoneModeNetworks.Select(n => n.Ssid)]);
        redactor.Register(RedactionKind.Network, [.. Settings.VodafoneModeNetworks.Select(n => n.DisplayName)]);

        var networkAlias = redactor.Alias(RedactionKind.Network, network.Key) ?? "ölçülmedi";

        return new DiagnosticSnapshot
        {
            GeneratedAt = DateTimeOffset.Now,
            AppVersion = BuildVersion(),
            OperatingSystem = Environment.OSVersion.VersionString,
            Architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            Elevated = Elevation.IsElevated,
            RemoteSession = SessionKind.IsRemoteSession(),
            EngineSession = _strategies.Session,
            NetworkAlias = networkAlias,
            Sections =
            [
                ProtectionSection(redactor),
                NetworkSection(redactor, network),
                DnsSection(redactor),
                LatencySection(redactor),
                HotspotSection(redactor),
            ],
            LogExcerpt = DiagnosticReportWriter.MaskedLogTail(redactor, AppLog.Snapshot()),
            MaskedValues = redactor.MaskedValues,
            DroppedLogLines = AppLog.DroppedFileEntries,
        };
    }

    private static string BuildVersion()
        => typeof(ProtectionService).Assembly.GetName().Version?.ToString() ?? "bilinmiyor";

    private static string Measured(string? value) => string.IsNullOrWhiteSpace(value) ? "ölçülmedi" : value;

    private ReportSection ProtectionSection(DiagnosticRedactor redactor) => new(
        "Koruma",
        [
            new("Durum", State.ToString()),
            new("Ayrıntı", Measured(redactor.Redact(StatusDetail))),
            new("Kapsam", DescribeScope(Settings.Scope)),
            new("Etkin yöntem", State == ProtectionState.Stopped ? "ölçülmedi" : Strategy.Name),
            new("Yöntem elle seçildi", Settings.ManualStrategyId is { Length: > 0 } ? "evet" : "hayır"),
            new("Operatör", Isp.DisplayName),
            new("Operatör algılandı", Detection?.WasAutomatic == true ? "otomatik" : "elle seçildi"),
            new("QUIC engelleme", Settings.BlockQuicHandshakes ? "açık" : "kapalı"),
            // Invariant formatting throughout the report: it is a file the user sends on,
            // and a decimal comma that depends on the machine that wrote it makes two
            // reports of the same fault impossible to line up.
            new("Son başarılı doğrulama", LastVerifiedAt is { } verified
                ? FormattableString.Invariant($"{verified:yyyy-MM-dd HH:mm:ss zzz}")
                : "ölçülmedi"),
            new("Son doğrulama", LastProbe is null
                ? "ölçülmedi"
                : FormattableString.Invariant(
                    $"{DescribeOutcome(LastProbe.Outcome)} · {LastProbe.Elapsed.TotalMilliseconds:F0} ms")),
            new("Motor sayaçları", Stats is { } stats
                ? FormattableString.Invariant(
                    $"incelendi {stats.Inspected}, yeniden yazıldı {stats.Rewritten}, hata {stats.Errors}")
                : "ölçülmedi"),
            new("Korunan alan adı sayısı", ProtectedDomainCount.ToString()),
            new("Ayar kaydı", LastSaveFailure is { } failure ? failure.Describe() : "sorunsuz"),
            new("Bekleyen DNS geri yükleme", Measured(DnsRestorePending)),
        ]);

    private static ReportSection NetworkSection(DiagnosticRedactor redactor, NetworkFingerprint network) => new(
        "Ağ",
        [
            new("Ağ", redactor.Alias(RedactionKind.Network, network.Key) ?? "ölçülmedi"),
            new("Görünen ad", redactor.Alias(RedactionKind.Network, network.DisplayName) ?? "ölçülmedi"),
            new("Bağdaştırıcı", redactor.Alias(RedactionKind.Adapter, network.AdapterName) ?? "ölçülmedi"),
            new("Bağdaştırıcı türü", network.AdapterType.ToString()),
            new("Ağ geçidi", redactor.Alias(RedactionKind.Address, network.GatewayAddress) ?? "ölçülmedi"),
            new("Çevrim içi", network.IsOnline ? "evet" : "hayır"),
        ]);

    private ReportSection DnsSection(DiagnosticRedactor redactor)
    {
        var rows = new List<KeyValuePair<string, string>>
        {
            new("Seçilen mod", Settings.DnsMode.ToString()),
            new("Etkin mod", ActiveDnsMode.ToString()),
            new("Son cevaplayan sağlayıcı", Measured(DnsProviderInUse)),
            new("Doğrulanmış sağlıklı sağlayıcı", Measured(_resolver?.VerifiedProvider)),
            new("Sunulan sorgu", _dnsProxy is null ? "ölçülmedi" : DnsQueriesServed.ToString()),
            new("Önbellek isabeti", _dnsProxy is null ? "ölçülmedi" : DnsCacheHits.ToString()),
            new("Kesilen yanıt", _dnsProxy is null ? "ölçülmedi" : _dnsProxy.TruncatedAnswers.ToString()),
            new("Ağ değişiminde atılan yanıt", _dnsProxy is null ? "ölçülmedi" : _dnsProxy.CrossNetworkDrops.ToString()),
            new("Birleştirilen sorgu", _resolver is null ? "ölçülmedi" : _resolver.CoalescedQueries.ToString()),
            new("Lunar Client reklam engeli", Settings.BlockLunarAds ? "açık" : "kapalı"),
            new("Yerel olarak reddedilen sorgu", _dnsProxy is null ? "ölçülmedi" : _dnsProxy.SinkholedAnswers.ToString()),
        };

        if (_resolver is null)
        {
            rows.Add(new("Sağlayıcı sağlığı", "ölçülmedi"));
            return new ReportSection("Ad çözümleme", rows);
        }

        foreach (var endpoint in _resolver.EndpointStatus())
        {
            var state = endpoint.LastFailure is null
                ? FormattableString.Invariant($"sağlıklı · {endpoint.LastLatencyMs} ms")
                : endpoint.PenaltyRemaining is { } remaining
                    ? FormattableString.Invariant(
                        $"{redactor.Redact(endpoint.LastFailure)} · {remaining.TotalSeconds:F0} sn sonra yeniden denenir")
                    : redactor.Redact(endpoint.LastFailure);

            rows.Add(new($"Sağlayıcı: {endpoint.Provider}", state));
        }

        return new ReportSection("Ad çözümleme", rows);
    }

    private ReportSection LatencySection(DiagnosticRedactor redactor)
    {
        var status = LatencyStatus;
        var rows = new List<KeyValuePair<string, string>>
        {
            new("Mod", status.ModeEnabled ? "açık" : "kapalı"),
            new("Durum", status.State.ToString()),
            new("Özet", Measured(redactor.Redact(status.Headline))),
            new("Hedef", Measured(redactor.Redact(status.Target))),
            new("Ölçüm aracı", Measured(status.Protocol)),
            new("Yalnızca yol referansı", status.RouteReferenceOnly ? "evet" : "hayır"),
            new("Bağdaştırıcı", redactor.Alias(RedactionKind.Adapter, status.AdapterName) ?? "ölçülmedi"),
        };

        AppendMeasurement(rows, "Boştayken (önce)", redactor, status.IdleBefore ?? status.Idle);
        AppendMeasurement(rows, "Boştayken (sonra)", redactor, status.IdleAfter);
        AppendMeasurement(rows, "Yük altında (yükleme)", redactor, status.UploadLoaded);
        AppendMeasurement(rows, "Yük altında (yükleme, sonra)", redactor, status.UploadLoadedAfter);
        AppendMeasurement(rows, "Yük altında (indirme)", redactor, status.DownloadLoaded);

        rows.Add(new("Doğrulanmış kazanç", status.Improvement is { } gain
            ? FormattableString.Invariant($"{status.ImprovedMetric ?? "ortanca"} · ortanca {gain.MedianMs:F1} ms, ")
                + FormattableString.Invariant($"p95 {gain.P95Ms:F1} ms, p99 {gain.P99Ms:F1} ms, ")
                + FormattableString.Invariant($"dalgalanma {gain.JitterMs:F1} ms")
                + (gain.LossPercent is { } loss
                    ? FormattableString.Invariant($", kayıp {loss:F1}%")
                    : ", kayıp ölçülmedi")
            : "ölçülmedi"));
        rows.Add(new("Ham başlangıç-son farkı (nedensel değil)", status.BaselineComparison is { } raw
            ? FormattableString.Invariant($"ortanca {raw.MedianMs:F1} ms")
            : "ölçülmedi"));
        rows.Add(new("Uygulanan değişiklikler", status.Applied.Count == 0
            ? "yok"
            : string.Join(" · ", status.Applied.Select(redactor.Redact))));
        rows.Add(new("Elenen adaylar", status.Rejected.Count == 0
            ? "yok"
            : string.Join(" · ", status.Rejected.Select(r => redactor.Redact(r.ToString())))));
        rows.Add(new("Notlar", status.Notices.Count == 0
            ? "yok"
            : string.Join(" · ", status.Notices.Select(redactor.Redact))));
        rows.Add(new("Trafik Koruması", status.TrafficGuard is null
            ? "ölçülmedi"
            : redactor.Redact(status.TrafficGuard.ToString())));
        rows.Add(new("Bir sonraki adım", Measured(redactor.Redact(status.Suggestion))));

        return new ReportSection("Gecikme", rows);
    }

    private static void AppendMeasurement(
        List<KeyValuePair<string, string>> rows,
        string label,
        DiagnosticRedactor redactor,
        LatencyMeasurement? measurement)
    {
        if (measurement is null)
        {
            rows.Add(new(label, "ölçülmedi"));
            return;
        }

        // Loss is only ever printed when the instrument could measure it. Writing a zero
        // for an instrument that does not count attempts would be inventing a result.
        var loss = measurement.PacketLossPercent is { } percent
            ? FormattableString.Invariant($", kayıp {percent:F1}%")
            : ", kayıp ölçülmedi";

        rows.Add(new(
            label,
            FormattableString.Invariant($"{measurement.MedianRttMs:F1} ms ortanca, {measurement.P95RttMs:F1} ms p95, ")
                + FormattableString.Invariant($"{measurement.P99RttMs:F1} ms p99, {measurement.JitterMs:F1} ms dalgalanma{loss} ")
                + FormattableString.Invariant($"· {measurement.RemoteReplies}/{measurement.RemoteAttempts} örnek ")
                + $"· {measurement.Source} · {redactor.Alias(RedactionKind.Host, measurement.RemoteEndpoint)} "
                + FormattableString.Invariant($"· {measurement.MeasuredAt:yyyy-MM-dd HH:mm:ss zzz}")));
    }

    private ReportSection HotspotSection(DiagnosticRedactor redactor)
    {
        var rows = new List<KeyValuePair<string, string>>
        {
            new("Vodafone modu", Settings.VodafoneModeEnabled ? "açık" : "kapalı"),
            new("Otomatik tanılama", Settings.HotspotDiagnostics ? "açık" : "kapalı"),
            new("Kayıtlı ağ sayısı", Settings.VodafoneModeNetworks.Count.ToString()),
            new("Bu ağ kayıtlı", Settings.VodafoneNetworkRegistered(Network) ? "evet" : "hayır"),
        };

        if (LastHotspotDiagnostics is not { } result)
        {
            rows.Add(new("Son tanılama", Measured(redactor.Redact(LastHotspotFailure)) is { } failure && failure != "ölçülmedi"
                ? $"başarısız: {failure}"
                : "ölçülmedi"));
            return new ReportSection("Mobil bağlantı", rows);
        }

        rows.Add(new("Son tanılama", FormattableString.Invariant($"{result.CompletedAt:yyyy-MM-dd HH:mm:ss zzz}")));
        rows.Add(new("Ölçülen ağ", redactor.Alias(RedactionKind.Network, result.NetworkKey) ?? "ölçülmedi"));
        rows.Add(new("İnternet", result.HasInternet ? "var" : "yok"));
        rows.Add(new("DNS", result.DnsWorks ? "çalışıyor" : "çalışmıyor"));
        rows.Add(new("IPv4", result.Ipv4Works ? "çalışıyor" : "çalışmıyor"));
        rows.Add(new("IPv6", result.Ipv6Works ? "çalışıyor" : result.HasIpv6 ? "adres var, çalışmıyor" : "yok"));
        rows.Add(new("Ortanca RTT", result.MedianRttMs is { } rtt
            ? FormattableString.Invariant($"{rtt:F1} ms")
            : "ölçülmedi"));

        return new ReportSection("Mobil bağlantı", rows);
    }

    /// <summary>Adds a domain the user typed in. Returns false when it was already covered.</summary>
    public bool AddDomain(string domain)
    {
        _ = InvalidateSocialSettingsContext();
        var normalised = domain?.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalised) || !normalised.Contains('.'))
        {
            return false;
        }

        Settings.ExcludedDomains.RemoveAll(d => string.Equals(d, normalised, StringComparison.OrdinalIgnoreCase));

        if (Settings.ExtraDomains.Any(d => string.Equals(d, normalised, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        Settings.ExtraDomains.Add(normalised);
        SaveSettings();
        AppLog.Info($"Alan adı listeye eklendi: {normalised}");
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Stops protecting a domain. A shipped or learned entry cannot be deleted, so it
    /// is added to the exclusion list instead - which also stops discovery relearning it.
    /// </summary>
    public bool RemoveDomain(string domain)
    {
        _ = InvalidateSocialSettingsContext();
        var normalised = domain?.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalised))
        {
            return false;
        }

        var removed = Settings.ExtraDomains.RemoveAll(d => string.Equals(d, normalised, StringComparison.OrdinalIgnoreCase)) > 0;
        removed |= _learned.Remove(normalised);

        if (TargetMatcher.IsKnownBlockedDomain(normalised)
            && !Settings.ExcludedDomains.Any(d => string.Equals(d, normalised, StringComparison.OrdinalIgnoreCase)))
        {
            Settings.ExcludedDomains.Add(normalised);
            removed = true;
        }

        if (!removed)
        {
            return false;
        }

        SaveSettings();
        AppLog.Info($"Alan adı listeden çıkarıldı: {normalised}");
        Changed?.Invoke();
        return true;
    }

    /// <summary>Restores a domain that was excluded from the shipped list.</summary>
    public bool RestoreDomain(string domain)
    {
        _ = InvalidateSocialSettingsContext();
        var normalised = domain?.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalised)
            || Settings.ExcludedDomains.RemoveAll(d => string.Equals(d, normalised, StringComparison.OrdinalIgnoreCase)) == 0)
        {
            return false;
        }

        SaveSettings();
        Changed?.Invoke();
        return true;
    }

    public void ApplyDiscoverySetting(bool enabled)
    {
        Settings.AutoDiscoverBlockedSites = enabled;
        ReportSave(_store.Save(Settings), "ayarlar");

        if (_discovery is not null)
        {
            _discovery.Enabled = enabled;
        }
    }

    public void ApplyRecheckInterval(int seconds)
    {
        Settings.RecheckIntervalSeconds = seconds < 0 ? 0 : seconds;
        ReportSave(_store.Save(Settings), "ayarlar");
    }

    private void SetState(ProtectionState state, string? detail)
    {
        State = state;
        StatusDetail = detail;
        Changed?.Invoke();
    }

    public static string DescribeScope(ProtectionScope scope) => scope switch
    {
        ProtectionScope.DiscordOnly => "Yalnızca Discord",
        ProtectionScope.BlockedSites => "Engelli site listesi",
        ProtectionScope.DiscordAndBrowsers => "Discord + tarayıcılar",
        _ => "Tüm sistem",
    };

    public static string DescribeOutcome(ProbeOutcome outcome) => outcome switch
    {
        ProbeOutcome.Reachable => "erişilebilir",
        ProbeOutcome.DnsFailed => "alan adı çözülemedi",
        ProbeOutcome.ConnectRefused => "bağlantı reddedildi",
        ProbeOutcome.ConnectTimedOut => "bağlantı zaman aşımına uğradı",
        ProbeOutcome.HandshakeReset => "el sıkışma sıfırlandı (DPI)",
        ProbeOutcome.HandshakeTimedOut => "el sıkışma yanıtsız kaldı (DPI)",
        ProbeOutcome.CertificateRejected => "sertifika doğrulanamadı (araya girme)",
        _ => "HTTP yanıtı alınamadı",
    };

    public async ValueTask DisposeAsync()
    {
        if (_socialRuntime is not null) await _socialRuntime.DisposeAsync().ConfigureAwait(false);
        CancelHotspotDiagnostics();
        StopNetworkWatch();

        // Before anything that can throw. A WinDivert rule outlives the process that
        // installed it only as far as the handle, and leaving the adapter diverting into
        // a queue nobody drains would black-hole it.
        _ttlFix.Dispose();

        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Error("Kapatma sırasında hata", ex);
        }

        // Everything long lived is registered, so this covers the network change work
        // that used to be missed here: only the two fields were waited for, and a re-tune
        // started by a transition overwrote one of them.
        if (!await _background.DrainAsync(TeardownBudget).ConfigureAwait(false))
        {
            AppLog.Warning("Kapatmada arka plan işleri zamanında bitmedi.");
        }

        // Whatever the mode says, nothing is left listening after the service is gone.
        await _flowObserver.DisposeAsync().ConfigureAwait(false);

        _latencyOptimizer.Changed -= OnLatencyChanged;
        await _latencyOptimizer.DisposeAsync().ConfigureAwait(false);
        _valorantLatency?.Dispose();
        _latencyGate.Dispose();
        _strategies.Dispose();
        _lifetime?.Dispose();
        _healthWake.Dispose();
        _gate.Dispose();
    }
}

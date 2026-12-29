using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using DpiBypass.App.Infrastructure;
using DpiBypass.Core;
using DpiBypass.Core.Apps;
using DpiBypass.Core.Config;
using DpiBypass.Core.Diagnostics;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Logging;
using DpiBypass.Core.MobileHotspot;
using DpiBypass.Core.Network;
using DpiBypass.Core.Network.Latency;
using DpiBypass.Core.Presentation;
using DpiBypass.Core.Startup;

namespace DpiBypass.App.ViewModels;

public sealed record IspOption(string? Id, string Display)
{
    public override string ToString() => Display;
}

public sealed record StrategyOption(string? Id, string Display, string Description)
{
    public override string ToString() => Display;
}

public sealed record ScopeOption(ProtectionScope Scope, string Title, string Description, bool IsRecommended = false)
{
    // What a screen reader says for the row; of a record it would read out every field.
    public override string ToString() => $"{Title}. {Description}";
}

/// <summary>Where a protected domain came from, so the UI can say so.</summary>
public enum DomainOrigin
{
    BuiltIn,
    Learned,
    Manual,
}

public sealed record DomainEntry(string Domain, DomainOrigin Origin)
{
    public string OriginLabel => Origin switch
    {
        DomainOrigin.Learned => "kendiliğinden bulundu",
        DomainOrigin.Manual => "elle eklendi",
        _ => "yerleşik liste",
    };

    public bool CanRemove => true;

    public override string ToString() => $"{Domain}, {OriginLabel}";
}

/// <summary>One remembered network, and whether it is the one we are on now.</summary>
public sealed record VodafoneNetworkEntry(string Key, string Display, bool IsCurrent)
{
    /// <summary>Marks the current network in the list, in words rather than by colour.</summary>
    public string Marker => IsCurrent ? "Şu anki ağ" : string.Empty;

    public override string ToString() => IsCurrent ? $"{Display}, {Marker}" : Display;
}

/// <summary>One choice in the latency target picker.</summary>
public sealed record LatencyTargetOption(LatencyTargetKind Kind, string Display, string Description)
{
    public override string ToString() => Display;
}

/// <summary>A change that was not kept, with the reason and whether it was measured.</summary>
public sealed record LatencyRejectionEntry(string Change, string Reason, bool WasMeasured)
{
    /// <summary>"Ölçüldü" or "Denenmedi": the two are different facts and read as such.</summary>
    public string Kind => WasMeasured ? "Ölçüldü" : "Denenmedi";

    public override string ToString() => $"{Change}, {Kind}: {Reason}";
}

/// <summary>
/// One short result card on the main screen: a number, or an honest absence of one.
/// </summary>
/// <remarks>
/// <see cref="Measured"/> exists so a card can never print 0 for something nobody
/// measured. Zero milliseconds of jitter and "we did not measure jitter" look identical
/// once they are both formatted as a number, and only one of them is good news.
/// </remarks>
public sealed record LatencyCard(string Title, string Value, bool Measured, string Note = "")
{
    public static LatencyCard NotMeasured(string title, string note = "Ölçülmedi")
        => new(title, LatencyHeadline.NotMeasured, false, note);

    public override string ToString() => $"{Title}: {Value}";
}

/// <summary>One lane of the engine, and how far it got on this run.</summary>
public sealed record LatencyLaneEntry(string Title, string Detail, string State)
{
    public override string ToString() => $"{Title}, {State}: {Detail}";
}

/// <summary>One endpoint discovery found for the chosen application.</summary>
public sealed record LatencyEndpointEntry(string Key, string Display, string Why)
{
    public override string ToString() => Display;
}

/// <summary>Which trade-off the send-rate cap search should optimise for.</summary>
public sealed record TrafficGuardModeOption(TrafficGuardMode Mode, string Display, string Description)
{
    public override string ToString() => Display;
}

/// <summary>One entry in the log page's level filter.</summary>
/// <remarks>
/// <c>Minimum</c> is the lowest level the entry lets through, so "Uyarı ve üstü" keeps
/// warnings and errors. Debug as the minimum means everything, which is the default.
/// </remarks>
public sealed record LogLevelOption(string Label, LogLevel Minimum)
{
    public override string ToString() => Label;
}

public sealed record RecheckOption(int Seconds, string Display)
{
    public override string ToString() => Display;
}

public sealed record DnsOption(DnsMode Mode, string Display, string Description)
{
    public override string ToString() => Display;
}

/// <summary>Everything the main window binds to.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    /// <summary>How many lines the log page keeps. The file keeps everything.</summary>
    private const int LogCapacity = 500;

    private readonly IProtectionController _service;
    private readonly AutoStartManager _autoStart;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refreshTimer;

    /// <summary>
    /// How many queued lines the UI will hold before it starts dropping the oldest.
    /// </summary>
    /// <remarks>
    /// The queue was unbounded, so a burst the dispatcher could not keep up with grew
    /// without limit while the window was busy - and the log page only ever shows the last
    /// <see cref="LogCapacity"/> lines anyway, so everything past a few multiples of that
    /// was memory being held to be thrown away on arrival. The file has all of it.
    /// </remarks>
    private const int PendingLogCapacity = LogCapacity * 4;

    /// <summary>
    /// How many queued lines one dispatcher pass may hand to the UI.
    /// </summary>
    /// <remarks>
    /// A dispatcher operation that drains an unbounded queue is a dispatcher operation of
    /// unbounded length, which is the one thing a WPF UI thread must never contain: layout,
    /// input and rendering all wait behind it. A pass takes a budget and re-queues itself
    /// for the rest, so a flood costs many short operations rather than one long one.
    /// </remarks>
    private const int LogDrainBudget = 200;

    /// <summary>Lines waiting to be handed to the UI thread, oldest first.</summary>
    private readonly ConcurrentQueue<string> _pendingLogLines = new();

    /// <summary>Hosts the engine rewrote, waiting to be handed to the UI thread.</summary>
    private readonly ConcurrentQueue<string> _pendingHosts = new();

    /// <summary>
    /// How many rewritten hostnames the queue will hold before it drops the oldest.
    /// </summary>
    /// <remarks>
    /// The page shows the hundred most recent, so anything past a few multiples of that
    /// is memory held to be thrown away on arrival - the same bound the log lines have
    /// had, applied to the one queue that is fed straight from the packet path.
    /// </remarks>
    private const int PendingHostCapacity = 400;

    private int _logDrainQueued;
    private int _pendingLogCount;
    private long _droppedLogLines;
    private int _hostDrainQueued;
    private int _pendingHostCount;
    private bool _presentationActive = true;

    private string _statusHeadline = "Koruma kapalı";
    private string _statusDetail = "Başlatmak için düğmeye dokun.";
    private string _statusSeverity = "off";
    private bool _isRunning;
    private bool _isBusy;
    private ProtectionState _protectionState = ProtectionState.Stopped;
    private string _networkName = "-";
    private string _ispSummary = "-";
    private string _strategySummary = "Koruma açılınca seçilir";
    private string _probeSummary = "Henüz test edilmedi.";
    private string _tuningStatus = string.Empty;
    private string _engineCounters = "-";
    private string _dnsSummary = "-";
    private string _discordSummary = "Aranıyor…";
    private string _browserSummary = "Aranıyor…";
    private IspOption _selectedIsp;
    private StrategyOption _selectedStrategy;
    private DnsOption _selectedDns;
    private ScopeOption _selectedScope;
    private RecheckOption _selectedRecheck;
    private string _newDomain = string.Empty;
    private DomainEntry? _selectedDomain;
    private bool _isHotspotBusy;
    private string _hotspotStatusLine = "Henüz çalıştırılmadı.";
    private bool _lowLatencyMode;
    private bool _isLatencyBusy;
    private string _latencyStatusLine = "Kapalı.";
    private string _latencyHeadline = "Kapalı";
    private DpiBypass.Core.Network.Latency.LatencyHeadline _pingCard =
        DpiBypass.Core.Network.Latency.LatencyHeadline.From(
            LatencyStatusView.From(modeEnabled: false, new LatencyOptimizationResult
            {
                Status = LatencyOptimizationStatus.Disabled,
                StatusLine = "Kapalı.",
            }),
            DateTimeOffset.UtcNow);
    private string _latencyStatusSeverity = "off";
    private string _latencyTargetSummary = "Genel internet referansı — oyun sunucusu değildir";
    private string _latencyPathSummary = string.Empty;
    private string _latencyGuardSummary = "Gönderme sınırı kapalı.";
    private LatencyTargetOption _selectedLatencyTarget;
    private string _latencyCustomTarget = string.Empty;
    private string? _selectedLatencyProcess;
    private string _latencyTargetError = string.Empty;
    private string _latencyStageTitle = "Kapalı";
    private string _latencyStageInstruction = string.Empty;
    private string _latencyStageRate = string.Empty;
    private string _latencyStageRemaining = string.Empty;
    private string _latencyStageData = string.Empty;
    private bool _isDeepTestRunning;
    private bool _latencyStageCanCancel = true;
    private LatencyEndpointEntry? _selectedLatencyEndpoint;
    private TrafficGuardModeOption _selectedGuardMode;
    private string _latencyResultSummary = string.Empty;
    private string _latencyDataUsedSummary = string.Empty;
    private string _latencySuggestion = string.Empty;
    private string _latencyPrimaryAction = "Bağlantımı analiz et";
    private string _latencyMeasuredAt = string.Empty;
    private bool _isLatencyTargetValid = true;
    private HotspotStatusView _hotspotView = HotspotStatusView.Empty;
    private string _domainStatus = string.Empty;
    private string _domainStatusSeverity = string.Empty;
    private string _domainFilter = string.Empty;
    private VodafoneNetworkEntry? _selectedVodafoneNetwork;
    private string _vodafoneStatusLine = "Kapalı.";
    private string _vodafoneRewriteLine = "TTL düzeltmesi kapalı.";
    private string _vodafoneRewriteSeverity = "off";
    private string _hotspotStatusSeverity = "off";
    private string _hotspotSuggestion = string.Empty;
    private string _hotspotCheckedAt = string.Empty;
    private string _hotspotReport = string.Empty;
    private bool _isTuning;
    private bool _suppressPersist;

    public MainViewModel(IProtectionController service, Dispatcher dispatcher, bool integrationEnabled = true)
    {
        _service = service;
        _dispatcher = dispatcher;
        _autoStart = new AutoStartManager(log: AppLog.InfoSink);

        // Created before the first RefreshDomains so its raise finds the view in
        // place. The view reads Domains and never owns it.
        FilteredDomains = CollectionViewSource.GetDefaultView(Domains);
        FilteredDomains.Filter = FilterDomain;

        IspOptions = [new IspOption(null, "Otomatik algıla (önerilen)")];
        foreach (var profile in IspCatalog.All)
        {
            IspOptions.Add(new IspOption(profile.Id, profile.DisplayName));
        }

        StrategyOptions =
        [
            new StrategyOption(null, "Otomatik seç (önerilen)", "Ağa göre en hızlı çalışan yöntem ölçülerek seçilir."),
        ];
        foreach (var strategy in StrategyLibrary.All)
        {
            StrategyOptions.Add(new StrategyOption(strategy.Id, strategy.Name, strategy.Description));
        }

        DnsOptions =
        [
            new DnsOption(
                DnsMode.EncryptedLoopback,
                "Şifreli DNS (DoH) · önerilen",
                "Site adları şifreli sorulur; operatörün hangi siteyi sorduğunu göremez ve cevabı değiştiremez. Cloudflare kullanılır, Google ve Quad9 yedektir."),
            new DnsOption(
                DnsMode.PublicResolvers,
                "Genel çözümleyiciler (şifresiz)",
                "Cloudflare, Google ve Quad9 doğrudan kullanılır ama sorular şifrelenmez. Şifreli DNS bu bilgisayarda çalışmıyorsa bunu seç."),
            new DnsOption(
                DnsMode.SystemDefault,
                "Sistem ayarına dokunma",
                "DNS ayarların değiştirilmez. Operatörün site adreslerini değiştiriyorsa siteler yine açılmayabilir."),
        ];

        ScopeOptions =
        [
            new ScopeOption(
                ProtectionScope.DiscordOnly,
                "Yalnızca Discord",
                "Yalnızca Discord uygulaması ve Discord sitesi korunur. Başka hiçbir şeye dokunulmaz."),
            new ScopeOption(
                ProtectionScope.BlockedSites,
                "Discord ve engelli siteler",
                "Discord ve Türkiye'de engellendiği bilinen diğer siteler, hangi programla açarsan aç çalışır. "
                    + "Yeni engelli siteler kendiliğinden bulunup listeye eklenir.",
                IsRecommended: true),
            new ScopeOption(
                ProtectionScope.DiscordAndBrowsers,
                "Engelli siteler ve tarayıcıdaki her site",
                "Listede olmayan bir site açılmıyorsa bunu dene. Tarayıcıda açılan bütün siteler korunur."),
            new ScopeOption(
                ProtectionScope.Everything,
                "Tüm sistem",
                "Bilgisayardaki bütün programların web bağlantıları korunur."),
        ];

        RecheckOptions =
        [
            new RecheckOption(0, "Kapalı"),
            new RecheckOption(900, "15 dakikada bir"),
            new RecheckOption(1800, "30 dakikada bir"),
            new RecheckOption(3600, "Saatte bir"),
            new RecheckOption(21600, "6 saatte bir"),
        ];

        // FirstOrDefault throughout: a settings file carrying a value this build no
        // longer offers must fall back to a default, not take the window down with it.
        _selectedIsp = IspOptions.FirstOrDefault(o => o.Id == _service.Settings.ManualIspProfileId) ?? IspOptions[0];
        _selectedStrategy = StrategyOptions.FirstOrDefault(o => o.Id == _service.Settings.ManualStrategyId) ?? StrategyOptions[0];
        _selectedDns = DnsOptions.FirstOrDefault(o => o.Mode == _service.Settings.DnsMode) ?? DnsOptions[0];
        _selectedScope = ScopeOptions.FirstOrDefault(o => o.Scope == _service.Settings.Scope) ?? ScopeOptions[1];
        _selectedRecheck = RecheckOptions.FirstOrDefault(o => o.Seconds == _service.Settings.RecheckIntervalSeconds)
            ?? RecheckOptions[2];
        GuardModeOptions =
        [
            new TrafficGuardModeOption(
                TrafficGuardMode.Balanced,
                "Dengeli",
                "Pingi düşürürken gönderme hızının olabildiğince çoğunu korur."),
            new TrafficGuardModeOption(
                TrafficGuardMode.LowestLatency,
                "En düşük gecikme",
                "Daha yavaş aktarımı kabul eder; ölçülen hız kaybı sonuç ekranında gösterilir."),
        ];

        LatencyTargetOptions =
        [
            new LatencyTargetOption(
                LatencyTargetKind.Reference,
                "Genel internet referansı",
                "1.1.1.1 · 8.8.8.8 · 9.9.9.9. Genel bağlantı sağlığını gösterir; oyun sunucun değildir."),
            new LatencyTargetOption(
                LatencyTargetKind.Application,
                "Çalışan oyun / uygulama",
                "Seçilen programın açık TCP bağlantısındaki gerçek uzak uç ölçülür. "
                    + "Yalnız UDP kullanan oyunlarda Windows uzak adresi bildirmez."),
            new LatencyTargetOption(
                LatencyTargetKind.Custom,
                "Özel sunucu (host / IP / port)",
                "Örnek: mc.sunucu.com:25565 · tcp://1.2.3.4:443 · udp://1.2.3.4:7777 (rota referansı)"),
        ];

        _lowLatencyMode = _service.Settings.LowLatencyMode;
        _latencyStatusLine = _service.LatencyResult.StatusLine;

        var latency = _service.Settings.Latency;
        _selectedLatencyTarget = LatencyTargetOptions.FirstOrDefault(option => option.Kind == latency.TargetKind)
            ?? LatencyTargetOptions[0];
        _latencyCustomTarget = new LatencyTargetSpec
        {
            Kind = LatencyTargetKind.Custom,
            Host = latency.TargetHost,
            Port = latency.TargetPort,
            Protocol = latency.TargetProtocol,
        }.ToInput();
        _selectedLatencyProcess = latency.TargetProcess;
        _selectedGuardMode = GuardModeOptions.FirstOrDefault(option => option.Mode == latency.GuardMode)
            ?? GuardModeOptions[0];

        // Gated on the service rather than only on this command: protection also starts
        // and stops from the launch path, the tray menu and the control channel, and a
        // button that offers to start something already starting does nothing when it is
        // pressed.
        InitialiseConnection();
        ToggleCommand = new AsyncRelayCommand(ToggleAsync, () => !_connectionSnapshot.IsWorking);
        RetryCommand = new AsyncRelayCommand(RetryAsync, () => _isRunning && !IsTuning && !_connectionSnapshot.IsWorking);
        TestCommand = new AsyncRelayCommand(TestAsync);
        RetuneCommand = new AsyncRelayCommand(RetuneAsync, () => _isRunning && !IsTuning);
        RetuneWithSpeedCommand = new AsyncRelayCommand(
            () => RetuneAsync(measureThroughput: true, CancellationToken.None),
            () => _isRunning && !IsTuning);
        TestAllCommand = new AsyncRelayCommand(TestAllAsync);
        // Every command that measures is gated on the target being valid as well as on the
        // card being free. Without the first half, a user who typed a bad address saw the
        // error, pressed the button anyway and got a measurement of the previous target
        // filed under the new one's name.
        LatencyTestCommand = new AsyncRelayCommand(TestLatencyAsync, CanRunLatency);
        LatencyDeepTestCommand = new AsyncRelayCommand(RunLatencyDeepTestAsync, CanRunLatency);
        LatencyRetestCommand = new AsyncRelayCommand(RetestLatencyAsync, CanRunLatency);
        LatencyRestoreCommand = new AsyncRelayCommand(RestoreLatencyAsync, () => !_isLatencyBusy);
        LatencyClearProfilesCommand = new AsyncRelayCommand(ClearLatencyProfilesAsync);
        RefreshLatencyProcessesCommand = new AsyncRelayCommand(RefreshLatencyProcessesAsync);
        LatencyPrimaryCommand = new AsyncRelayCommand(RunLatencyPrimaryActionAsync, CanRunLatency);

        // Cancellation is no longer tied to the deep test: turning the mode on runs a
        // paired benchmark that takes minutes, and a quick test pings for several
        // seconds. Both are stoppable now, so the button follows the service.
        LatencyCancelCommand = new RelayCommand(
            CancelLatencyRun,
            () => _service.CanCancelLatencyRun);
        OpenLogFolderCommand = new RelayCommand(OpenLogFolder);
        AddDomainCommand = new AsyncRelayCommand(AddDomainAsync, () => !string.IsNullOrWhiteSpace(_newDomain));
        RemoveDomainCommand = new AsyncRelayCommand(RemoveSelectedDomainAsync, () => _selectedDomain is not null);
        HotspotDiagnoseCommand = new AsyncRelayCommand(RunHotspotDiagnosticsAsync, () => !_isHotspotBusy);
        HotspotCleanupCommand = new AsyncRelayCommand(CleanUpLegacyHotspotAsync);
        RememberVodafoneNetworkCommand = new AsyncRelayCommand(
            RememberCurrentVodafoneNetworkAsync,
            () => _hotspotView.CanRememberThisNetwork);
        ForgetVodafoneNetworkCommand = new RelayCommand(
            ForgetSelectedVodafoneNetwork,
            () => _selectedVodafoneNetwork is not null);
        ClearDomainFilterCommand = new RelayCommand(() => DomainFilter = string.Empty, () => HasFilter);
        RetrySaveCommand = new AsyncRelayCommand(RetrySettingsSaveAsync, () => SettingsSaveFailed);
        SaveDiagnosticReportCommand = new AsyncRelayCommand(SaveDiagnosticReportAsync);
        CopyLogCommand = new RelayCommand(CopyLogToClipboard);
        ClearLogCommand = new RelayCommand(ClearLogView);

        InitialiseAppearance();
        InitialiseWelcome();
        InitialiseUpdates();
        InitialiseSpeed(integrationEnabled);

        _service.SaveStatusChanged += OnSaveStatusChanged;
        _service.Changed += OnServiceChanged;
        _service.LatencyStageChanged += OnLatencyStageChanged;
        _service.HostRewritten += OnHostRewritten;
        _service.TuningProgress += OnTuningProgress;
        _service.DomainLearned += OnDomainLearned;
        AppLog.Written += OnLogWritten;

        RefreshDomains();
        RefreshVodafoneNetworks();
        RefreshHotspotStatus();
        ApplyLatencyStatus(_service.LatencyStatus);
        ApplyLunarAdBlockState(_service.DescribeLunarAdBlock());

        foreach (var entry in AppLog.Snapshot())
        {
            AppendLogLine(entry.ToString());
        }

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = VisibleRefreshInterval };
        _refreshTimer.Tick += (_, _) => RefreshPresentation();
        _refreshTimer.Start();

        // So the first frame shows the real answer rather than the field initialiser's.
        RefreshVerification();

        // Both are discarded on purpose - nothing waits for them - so both have to be
        // answerable for themselves. A fault here used to disappear with the task and
        // leave the two summaries reading "Aranıyor…" for the life of the process.
        _ = LoadInstalledAppsAsync();
        if (integrationEnabled) _ = LoadAutoStartStateAsync();
    }

    public ObservableCollection<IspOption> IspOptions { get; }

    public ObservableCollection<StrategyOption> StrategyOptions { get; }

    public ObservableCollection<DnsOption> DnsOptions { get; }

    public ObservableCollection<ScopeOption> ScopeOptions { get; }

    public ObservableCollection<RecheckOption> RecheckOptions { get; }

    /// <summary>Every line the page is holding, before the level filter and the search.</summary>
    public ObservableCollection<string> LogLines { get; } = [];

    private readonly ObservableCollection<string> _visibleLogLines = [];

    /// <summary>What the log list actually shows: the lines that pass the filter.</summary>
    public ObservableCollection<string> VisibleLogLines => _visibleLogLines;

    /// <summary>The levels the log page can be narrowed to.</summary>
    public ObservableCollection<LogLevelOption> LogLevelOptions { get; } =
    [
        new("Hepsi", LogLevel.Debug),
        new("Bilgi ve üstü", LogLevel.Info),
        new("Uyarı ve üstü", LogLevel.Warning),
        new("Yalnızca hatalar", LogLevel.Error),
    ];

    private LogLevelOption _selectedLogLevel = new("Hepsi", LogLevel.Debug);

    public LogLevelOption SelectedLogLevel
    {
        get => _selectedLogLevel;
        set
        {
            if (value is null || !Set(ref _selectedLogLevel, value))
            {
                return;
            }

            RefreshLogFilter(rebuild: true);
        }
    }

    private string _logSearch = string.Empty;

    /// <summary>Free text the log list is narrowed by, matched case-insensitively.</summary>
    public string LogSearch
    {
        get => _logSearch;
        set
        {
            if (!Set(ref _logSearch, value ?? string.Empty))
            {
                return;
            }

            RefreshLogFilter(rebuild: true);
        }
    }

    /// <summary>
    /// What the page says under its title: how much is shown, and what is not.
    /// </summary>
    /// <remarks>
    /// The dropped count is the honest half. Under a flood the UI queue drops its oldest
    /// lines rather than growing without limit, and a page that quietly showed fewer lines
    /// than were logged would be misleading in exactly the situation somebody is reading it.
    /// </remarks>
    public string LogSummary
    {
        get
        {
            var shown = _visibleLogLines.Count == LogLines.Count
                ? $"{LogLines.Count} satır"
                : $"{_visibleLogLines.Count} / {LogLines.Count} satır";

            var dropped = Interlocked.Read(ref _droppedLogLines);
            var missed = dropped == 0
                ? string.Empty
                : $" · yoğunluk nedeniyle {dropped:N0} satır ekrana alınamadı (dosyada var)";

            return $"{shown}{missed}. Görünümü temizlemek dosyadaki kayıtları silmez.";
        }
    }

    public ObservableCollection<string> ProtectedHosts { get; } = [];

    /// <summary>The full protected domain list: shipped, discovered and hand-added.</summary>
    public ObservableCollection<DomainEntry> Domains { get; } = [];

    public ObservableCollection<VodafoneNetworkEntry> VodafoneNetworks { get; } = [];

    /// <summary>On or off, from anywhere but the ring.</summary>
    public AsyncRelayCommand ToggleCommand { get; }

    /// <summary>"It still does not open": another method, watched from the main screen.</summary>
    public AsyncRelayCommand RetryCommand { get; }

    public AsyncRelayCommand TestCommand { get; }

    public AsyncRelayCommand RetuneCommand { get; }

    /// <summary>
    /// A sweep that also measures what each candidate does to the link's speed.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="RetuneCommand"/> and never the default, because it spends
    /// the user's data. The button beside it says how much, before it is pressed.
    /// </remarks>
    public AsyncRelayCommand RetuneWithSpeedCommand { get; }

    /// <summary>Whether every automatic sweep should measure speed too.</summary>
    public bool MeasureThroughputDuringTuning
    {
        get => _service.Settings.MeasureThroughputDuringTuning;
        set
        {
            if (_service.Settings.MeasureThroughputDuringTuning == value)
            {
                return;
            }

            _service.Settings.MeasureThroughputDuringTuning = value;
            _service.SaveSettings();
            Raise();
        }
    }

    /// <summary>What a speed-measuring sweep costs, in the units a data plan is sold in.</summary>
    public string ThroughputCostSummary
        => $"En fazla {_service.ThroughputCostBytes / 1024d / 1024d:F0} MB veri kullanır; yavaş hatta daha az.";

    public AsyncRelayCommand TestAllCommand { get; }

    public AsyncRelayCommand LatencyTestCommand { get; }

    public AsyncRelayCommand LatencyDeepTestCommand { get; }

    public AsyncRelayCommand LatencyRetestCommand { get; }

    public AsyncRelayCommand LatencyRestoreCommand { get; }

    public AsyncRelayCommand LatencyClearProfilesCommand { get; }

    /// <summary>Stops a running deep test. The run puts everything back on its way out.</summary>
    public RelayCommand LatencyCancelCommand { get; }

    /// <summary>
    /// The one button on the card. What it does follows the result.
    /// </summary>
    /// <remarks>
    /// The card used to offer five equally weighted buttons - quick test, deep test,
    /// force re-measure, clear saved results, restore everything - with nothing to say
    /// which one a person in front of an unmeasured connection should press. The engine
    /// already knows what the sensible next step is, so it names it.
    /// </remarks>
    public AsyncRelayCommand LatencyPrimaryCommand { get; }

    public AsyncRelayCommand RefreshLatencyProcessesCommand { get; }

    public ObservableCollection<LatencyTargetOption> LatencyTargetOptions { get; }

    public ObservableCollection<TrafficGuardModeOption> GuardModeOptions { get; }

    /// <summary>Endpoints discovery found for the chosen application, best first.</summary>
    public ObservableCollection<LatencyEndpointEntry> LatencyEndpoints { get; } = [];

    /// <summary>Programs with a live remote connection, refreshed on demand.</summary>
    public ObservableCollection<string> LatencyProcesses { get; } = [];

    public ObservableCollection<string> LatencyAppliedChanges { get; } = [];

    public ObservableCollection<LatencyRejectionEntry> LatencyRejectedChanges { get; } = [];

    /// <summary>The four short result cards the main screen shows.</summary>
    public ObservableCollection<LatencyCard> LatencyCards { get; } = [];

    /// <summary>What the run tried and what it did not, one row each.</summary>
    public ObservableCollection<LatencyLaneEntry> LatencyLanes { get; } = [];

    /// <summary>The Vodafone card's summary checks.</summary>
    public ObservableCollection<HotspotCheckCard> HotspotCards { get; } = [];

    /// <summary>Addresses, MTU, adapter and VPN, for the details section.</summary>
    public ObservableCollection<HotspotCheckCard> HotspotDetails { get; } = [];

    public RelayCommand OpenLogFolderCommand { get; }

    public AsyncRelayCommand AddDomainCommand { get; }

    public AsyncRelayCommand RemoveDomainCommand { get; }

    public AsyncRelayCommand HotspotDiagnoseCommand { get; }

    public AsyncRelayCommand HotspotCleanupCommand { get; }

    public RelayCommand ForgetVodafoneNetworkCommand { get; }

    /// <summary>Adds the network we are on now to the remembered list, in place.</summary>
    public AsyncRelayCommand RememberVodafoneNetworkCommand { get; }

    public RelayCommand ClearDomainFilterCommand { get; }

    /// <summary>Re-attempts a settings write the app already told the user about.</summary>
    public AsyncRelayCommand RetrySaveCommand { get; }

    /// <summary>Writes a masked diagnostics archive the user can attach to a message.</summary>
    public AsyncRelayCommand SaveDiagnosticReportCommand { get; }

    public RelayCommand CopyLogCommand { get; }

    public RelayCommand ClearLogCommand { get; }

    public string ProductTitle => AppPaths.ProductName;

    public string AuthorLine => $"Geliştirici: {AppPaths.Author}";

    public string VersionLine
    {
        get
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version;
            return version is null ? "Sürüm -" : $"Sürüm {version.ToString(version.Revision > 0 ? 4 : 3)}";
        }
    }

    public string StatusHeadline { get => _statusHeadline; private set => Set(ref _statusHeadline, value); }

    public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }

    /// <summary>"ok", "warn" or "off" - drives the colour of the status indicator.</summary>
    public string StatusSeverity { get => _statusSeverity; private set => Set(ref _statusSeverity, value); }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (Set(ref _isRunning, value))
            {
                Raise(nameof(ToggleCaption));
                Raise(nameof(CanTurnOff));
                Raise(nameof(ShowsScope));
                TestCommand.RaiseCanExecuteChanged();
                RaiseRetuneCommandStates();
                TestAllCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                ToggleCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// What the service is doing, so the primary button can say so.
    /// </summary>
    /// <remarks>
    /// The button used to read only "is it running", which is two states short. A start
    /// takes seconds - the driver, the resolvers, the adapters - and during all of it the
    /// button offered to start protection that was already starting. Pressing it did
    /// nothing, because the service refuses a second start, so the one control on every
    /// page looked broken exactly while the app was working hardest.
    /// </remarks>
    public ProtectionState ProtectionState
    {
        get => _protectionState;
        private set
        {
            if (Set(ref _protectionState, value))
            {
                Raise(nameof(ToggleCaption));
                Raise(nameof(IsTransitioning));
                ToggleCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Whether protection is on its way in or out, and cannot be told otherwise.</summary>
    public bool IsTransitioning => _protectionState is ProtectionState.Starting or ProtectionState.Stopping;

    /// <summary>A strategy sweep is measuring on the network; the retune action is out.</summary>
    public bool IsTuning
    {
        get => _isTuning;
        private set
        {
            if (Set(ref _isTuning, value))
            {
                RaiseRetuneCommandStates();
            }
        }
    }

    private void RaiseRetuneCommandStates()
    {
        RetuneCommand.RaiseCanExecuteChanged();
        RetuneWithSpeedCommand.RaiseCanExecuteChanged();
        RetryCommand.RaiseCanExecuteChanged();
    }

    public string ToggleCaption => _protectionState switch
    {
        ProtectionState.Starting => "Açılıyor…",
        ProtectionState.Stopping => "Kapatılıyor…",
        _ => _isRunning ? "Korumayı kapat" : "Korumayı aç",
    };

    public string NetworkName { get => _networkName; private set => Set(ref _networkName, value); }

    public string IspSummary { get => _ispSummary; private set => Set(ref _ispSummary, value); }

    public string StrategySummary { get => _strategySummary; private set => Set(ref _strategySummary, value); }

    public string ProbeSummary { get => _probeSummary; private set => Set(ref _probeSummary, value); }

    public string TuningStatus { get => _tuningStatus; private set => Set(ref _tuningStatus, value); }

    public string EngineCounters { get => _engineCounters; private set => Set(ref _engineCounters, value); }

    public string DnsSummary { get => _dnsSummary; private set => Set(ref _dnsSummary, value); }

    public string DiscordSummary { get => _discordSummary; private set => Set(ref _discordSummary, value); }

    public string BrowserSummary { get => _browserSummary; private set => Set(ref _browserSummary, value); }

    public ScopeOption SelectedScope
    {
        get => _selectedScope;
        set
        {
            if (value is not null && Set(ref _selectedScope, value) && !_suppressPersist)
            {
                _service.ApplyScope(value.Scope);
            }
        }
    }

    public IspOption SelectedIsp
    {
        get => _selectedIsp;
        set
        {
            if (value is not null && Set(ref _selectedIsp, value) && !_suppressPersist)
            {
                _service.ApplyManualIsp(value.Id);
                if (_isRunning)
                {
                    _ = RetuneAsync();
                }
            }
        }
    }

    public StrategyOption SelectedStrategy
    {
        get => _selectedStrategy;
        set
        {
            if (value is null || !Set(ref _selectedStrategy, value))
            {
                return;
            }

            Raise(nameof(SelectedStrategyDescription));
            if (!_suppressPersist)
            {
                _service.ApplyManualStrategy(value.Id);

                if (_isRunning)
                {
                    _ = value.Id is null ? RetuneAsync() : TestAsync();
                }
            }
        }
    }

    public string SelectedStrategyDescription => _selectedStrategy.Description;

    public DnsOption SelectedDns
    {
        get => _selectedDns;
        set
        {
            if (value is null || !Set(ref _selectedDns, value))
            {
                return;
            }

            Raise(nameof(SelectedDnsDescription));
            if (!_suppressPersist)
            {
                _service.Settings.DnsMode = value.Mode;
                _service.SaveSettings();

                // The resolver and the loopback listener are wired up during start, so
                // a mode change only takes effect after a restart of the service. One that
                // is still starting has already read the old mode.
                if (_isRunning || _service.State == ProtectionState.Starting)
                {
                    _ = RestartAsync();
                }
            }
        }
    }

    public string SelectedDnsDescription => _selectedDns.Description;

    public bool BlockQuic
    {
        get => _service.Settings.BlockQuicHandshakes;
        set
        {
            if (_service.Settings.BlockQuicHandshakes == value)
            {
                return;
            }

            _service.ApplyQuicSetting(value);
            Raise();
        }
    }

    // --- Lunar Client reklam engeli -------------------------------------------

    private readonly StandingLine _lunarAdBlockAnswer = new();

    private bool _lunarAdBlockBusy;

    private string _lunarAdBlockLine = string.Empty;

    private string _lunarAdBlockSeverity = "off";

    /// <summary>
    /// Refuse the hosts the Lunar Client launcher's advertisement slot is filled from.
    /// </summary>
    /// <remarks>
    /// Setting this hands the work to the service and returns, because the hosts file
    /// half of it is disk and the flush that makes it immediate is a PowerShell process:
    /// a few hundred milliseconds is not long, and it is far too long to hold the
    /// dispatcher for. The line under the switch carries the outcome, which is why it
    /// says "engelleniyor…" while the work is in flight rather than going straight to
    /// the answer - the switch itself has already moved, and only the line can be honest
    /// about a hosts write that has not landed yet.
    /// </remarks>
    public bool BlockLunarAds
    {
        get => _service.Settings.BlockLunarAds;
        set
        {
            if (_lunarAdBlockBusy || _service.Settings.BlockLunarAds == value)
            {
                return;
            }

            _ = ApplyLunarAdBlockAsync(value);
        }
    }

    /// <summary>What the block is doing, in one line.</summary>
    public string LunarAdBlockLine
    {
        get => _lunarAdBlockLine;
        private set => Set(ref _lunarAdBlockLine, value);
    }

    /// <summary>Colour for <see cref="LunarAdBlockLine"/>.</summary>
    public string LunarAdBlockSeverity
    {
        get => _lunarAdBlockSeverity;
        private set => Set(ref _lunarAdBlockSeverity, value);
    }

    private async Task ApplyLunarAdBlockAsync(bool enabled)
    {
        _lunarAdBlockBusy = true;
        _lunarAdBlockAnswer.Forget();
        LunarAdBlockLine = enabled ? "Reklam sunucuları engelleniyor…" : "Engel kaldırılıyor…";
        LunarAdBlockSeverity = "off";

        try
        {
            ApplyLunarAdBlockState(await _service.ApplyLunarAdBlockAsync(enabled).ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            AppLog.Error("Lunar Client reklam engeli uygulanamadı", ex);
            LunarAdBlockLine = _lunarAdBlockAnswer.Answer($"Reklam engeli uygulanamadı: {UserMessages.For(ex)}", string.Empty);
            LunarAdBlockSeverity = "warn";
        }
        finally
        {
            _lunarAdBlockBusy = false;
            Raise(nameof(BlockLunarAds));
        }
    }

    /// <summary>
    /// Turns the service's two-layer answer into one sentence and one colour.
    /// </summary>
    /// <remarks>
    /// The two layers are worth telling apart rather than averaging into "on": the hosts
    /// file works with nothing running but only matches the names in it exactly, while
    /// the resolver also covers everything under them and needs protection to be running.
    /// A user whose launcher still shows an advertisement needs to know which of those is
    /// missing, not that the switch is in the on position.
    /// </remarks>
    private void ApplyLunarAdBlockState(LunarAdBlockState state)
    {
        if (!state.Enabled)
        {
            // The switch already says it is off - unless it is off because turning it on
            // did not work, which is still being said.
            LunarAdBlockLine = _lunarAdBlockAnswer.Engine(string.Empty);
            LunarAdBlockSeverity = LunarAdBlockLine.Length > 0 ? "warn" : "off";
            return;
        }

        _lunarAdBlockAnswer.Forget();

        var counted = state.BlockedAnswers > 0
            ? $" Bu oturumda {state.BlockedAnswers} istek yerel olarak reddedildi."
            : string.Empty;

        (LunarAdBlockLine, LunarAdBlockSeverity) = (state.ResolverActive, state.HostsFileActive) switch
        {
            (true, true) => (
                "Açık. Reklam sunucuları hem hosts dosyasında hem yerel çözümleyicide reddediliyor."
                    + counted,
                "ok"),
            (false, true) => (
                "Açık. Hosts dosyası katmanı çalışıyor; alt alan adlarını da kapsayan çözümleyici "
                    + "katmanı koruma başlayınca devreye girer.",
                "attention"),
            (true, false) => (
                $"Açık. Çözümleyici katmanı çalışıyor, hosts katmanı uygulanamadı. {state.Detail}".TrimEnd()
                    + counted,
                "attention"),
            _ => (
                $"Açık ama henüz uygulanmadı. {state.Detail}".TrimEnd(),
                "warn"),
        };
    }

    public bool AutoTuneOnNetworkChange
    {
        get => _service.Settings.AutoTuneOnNetworkChange;
        set
        {
            if (_service.Settings.AutoTuneOnNetworkChange == value)
            {
                return;
            }

            _service.Settings.AutoTuneOnNetworkChange = value;
            _service.SaveSettings();
            Raise();
        }
    }

    public bool StartWithWindows
    {
        get => _service.Settings.StartWithWindows;
        set
        {
            if (_service.Settings.StartWithWindows == value)
            {
                return;
            }

            _service.Settings.StartWithWindows = value;
            _service.SaveSettings();
            Raise();
            _ = RegisterAutoStartAsync(value);
        }
    }

    public bool StartMinimised
    {
        get => _service.Settings.StartMinimised;
        set
        {
            if (_service.Settings.StartMinimised == value)
            {
                return;
            }

            _service.Settings.StartMinimised = value;
            _service.SaveSettings();
            Raise();

            // Nothing to register again: a launch by Windows reads this setting itself.
        }
    }

    private string _autoStartProblem = string.Empty;

    /// <summary>Why the app will not start with Windows although it was asked to. Usually empty.</summary>
    public string AutoStartProblem
    {
        get => _autoStartProblem;
        private set => Set(ref _autoStartProblem, value);
    }

    /// <summary>One at a time, in the order they were asked for: the last one is what stands.</summary>
    private Task _autoStartWork = Task.CompletedTask;

    private Task RegisterAutoStartAsync(bool enabled)
    {
        var minimised = _service.Settings.StartMinimised;
        var previous = _autoStartWork;
        return _autoStartWork = RunAsync();

        async Task RunAsync()
        {
            try
            {
                await previous.ConfigureAwait(true);
                var done = await Task.Run(async () =>
                {
                    if (enabled) return await _autoStart.EnableAsync(minimised).ConfigureAwait(false);
                    await _autoStart.DisableAsync().ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(true);
                AutoStartProblem = done ? string.Empty : "Windows açılışına eklenemedi. Yeniden dene.";
            }
            catch (Exception ex)
            {
                AppLog.Error("Otomatik başlatma değiştirilemedi", ex);
                AutoStartProblem = $"Windows açılışı ayarlanamadı: {UserMessages.For(ex)}";
            }
        }
    }

    public bool MinimiseToTrayOnClose
    {
        get => _service.Settings.MinimiseToTrayOnClose;
        set
        {
            if (_service.Settings.MinimiseToTrayOnClose == value)
            {
                return;
            }

            _service.Settings.MinimiseToTrayOnClose = value;
            _service.SaveSettings();
            Raise();
        }
    }

    public bool LowLatencyMode
    {
        get => _lowLatencyMode;
        set
        {
            if (!Set(ref _lowLatencyMode, value))
            {
                return;
            }

            _ = ApplyLowLatencyModeAsync(value);
        }
    }

    public bool IsLatencyBusy
    {
        get => _isLatencyBusy;
        private set
        {
            if (Set(ref _isLatencyBusy, value))
            {
                RaiseLatencyCommandStates();
                Raise(nameof(IsLatencyProgressVisible));
                Raise(nameof(LatencyProgressTitle));
                Raise(nameof(CanSelectValorantRttRegion));
                TrackLatencyElapsed(value);
            }
        }
    }

    public string LatencyStatusLine
    {
        get => _latencyStatusLine;
        private set => Set(ref _latencyStatusLine, value);
    }

    /// <summary>
    /// The one line that says what the mode is doing.
    /// </summary>
    /// <remarks>
    /// Never "off" while the switch is on. A run that found nothing locally fixable is a
    /// mode that is on and watching, and saying otherwise would misdescribe the user's
    /// own settings back to them.
    /// </remarks>
    public string LatencyHeadline
    {
        get => _latencyHeadline;
        private set => Set(ref _latencyHeadline, value);
    }

    /// <summary>
    /// The whole ping card: status word, before, after, gain, and the two lines under them.
    /// </summary>
    /// <remarks>
    /// Composed in the core rather than here, so the rules about what may be shown as a
    /// gain are testable without a window and cannot be worked around by a binding. See
    /// <see cref="DpiBypass.Core.Network.Latency.LatencyHeadline"/>.
    /// </remarks>
    public DpiBypass.Core.Network.Latency.LatencyHeadline PingCard
    {
        get => _pingCard;
        private set => Set(ref _pingCard, value);
    }

    /// <summary>"off", "ok", "warn" or "info" - colour only; the wording carries meaning.</summary>
    public string LatencyStatusSeverity
    {
        get => _latencyStatusSeverity;
        private set => Set(ref _latencyStatusSeverity, value);
    }

    public string LatencyTargetSummary
    {
        get => _latencyTargetSummary;
        private set => Set(ref _latencyTargetSummary, value);
    }




    /// <summary>Where the measurements say the delay is, in the user's own words.</summary>
    public string LatencyPathSummary
    {
        get => _latencyPathSummary;
        private set => Set(ref _latencyPathSummary, value);
    }

    public string LatencyGuardSummary
    {
        get => _latencyGuardSummary;
        private set => Set(ref _latencyGuardSummary, value);
    }

    public string LatencyTargetError
    {
        get => _latencyTargetError;
        private set => Set(ref _latencyTargetError, value);
    }

    /// <summary>
    /// The stage the deep test is in right now, by name.
    /// </summary>
    /// <remarks>
    /// The card used to show one fixed sentence about starting an upload, while the run
    /// went on to need the upload stopped, a policy applied and a fresh upload started.
    /// Nobody could complete it without reading the source. These five properties are the
    /// run telling the user what it is actually waiting for.
    /// </remarks>
    public string LatencyStageTitle
    {
        get => _latencyStageTitle;
        private set => Set(ref _latencyStageTitle, value);
    }

    public string LatencyStageInstruction
    {
        get => _latencyStageInstruction;
        private set => Set(ref _latencyStageInstruction, value);
    }

    /// <summary>The rate the adapter counters show, and how close it is to capacity.</summary>
    public string LatencyStageRate
    {
        get => _latencyStageRate;
        private set => Set(ref _latencyStageRate, value);
    }

    public string LatencyStageRemaining
    {
        get => _latencyStageRemaining;
        private set => Set(ref _latencyStageRemaining, value);
    }

    public string LatencyStageData
    {
        get => _latencyStageData;
        private set => Set(ref _latencyStageData, value);
    }

    public bool IsDeepTestRunning
    {
        get => _isDeepTestRunning;
        private set
        {
            if (Set(ref _isDeepTestRunning, value))
            {
                LatencyCancelCommand.RaiseCanExecuteChanged();
                Raise(nameof(IsLatencyProgressVisible));
            }
        }
    }

    /// <summary>
    /// Whether the progress area is shown at all.
    /// </summary>
    /// <remarks>
    /// Any running measurement gets one, not only the deep test. A user who turned the
    /// mode on and waited three minutes for a paired benchmark previously had a bare
    /// indeterminate bar and a stop button that did nothing.
    /// </remarks>
    public bool IsLatencyProgressVisible => _isLatencyBusy;

    /// <summary>The stage line, or a plain sentence for the runs that have no stages.</summary>
    public string LatencyProgressTitle => _isDeepTestRunning
        ? _latencyStageTitle
        : _isLatencyBusy ? "Bağlantı ölçülüyor" : string.Empty;

    /// <summary>
    /// The six steps of the measurement flow, with where each one has got to.
    /// </summary>
    /// <remarks>
    /// The card could say what state a run was in but not where in the process that state
    /// sat, which makes a slow measurement indistinguishable from a stuck one. Each row is
    /// derived from the result rather than announced by the run, so it can only ever claim
    /// evidence that is really there.
    /// </remarks>
    public ObservableCollection<LatencyFlowStep> LatencyFlow { get; } = [];

    private DateTimeOffset? _latencyRunStartedAt;

    private string _latencyElapsed = string.Empty;

    /// <summary>
    /// How long the run has been going, in place of a progress percentage.
    /// </summary>
    /// <remarks>
    /// A run has no predictable total - the number of candidates depends on the adapter,
    /// and each cycle's length on how noisy the link is - so a percentage or a countdown
    /// would be a made-up number. Elapsed time is measured, and it is what tells somebody
    /// whether to keep waiting.
    /// </remarks>
    public string LatencyElapsed
    {
        get => _latencyElapsed;
        private set => Set(ref _latencyElapsed, value);
    }

    /// <summary>Rebuilds the step list, leaving it alone when nothing visible changed.</summary>
    private void RefreshLatencyFlow(LatencyStatusView status) => LatencyFlow.Become(LatencyFlowSteps.From(status));

    /// <summary>Starts or stops the elapsed clock as a run begins and ends.</summary>
    private void TrackLatencyElapsed(bool busy)
    {
        if (busy)
        {
            _latencyRunStartedAt ??= DateTimeOffset.UtcNow;
            UpdateLatencyElapsed();
            return;
        }

        _latencyRunStartedAt = null;
        LatencyElapsed = string.Empty;
    }

    private void UpdateLatencyElapsed()
    {
        if (_latencyRunStartedAt is not { } started)
        {
            LatencyElapsed = string.Empty;
            return;
        }

        var elapsed = DateTimeOffset.UtcNow - started;
        LatencyElapsed = elapsed < TimeSpan.FromMinutes(1)
            ? $"Geçen süre: {elapsed.TotalSeconds:F0} sn"
            : $"Geçen süre: {(int)elapsed.TotalMinutes} dk {elapsed.Seconds:D2} sn";
    }

    /// <summary>Everything the finished run measured, as the result panel prints it.</summary>
    public string LatencyResultSummary
    {
        get => _latencyResultSummary;
        private set => Set(ref _latencyResultSummary, value);
    }

    /// <summary>How much of the user's own data the run watched go past.</summary>
    public string LatencyDataUsedSummary
    {
        get => _latencyDataUsedSummary;
        private set => Set(ref _latencyDataUsedSummary, value);
    }

    /// <summary>The endpoint to measure, when discovery found more than one.</summary>
    public LatencyEndpointEntry? SelectedLatencyEndpoint
    {
        get => _selectedLatencyEndpoint;
        set
        {
            // Null is the list being replaced, never the user: there is no empty row to pick.
            if (value is null || !Set(ref _selectedLatencyEndpoint, value))
            {
                return;
            }

            _service.SetLatencyPreferences(_service.Settings.Latency with { PinnedEndpoint = value.Key });
        }
    }

    public TrafficGuardModeOption SelectedGuardMode
    {
        get => _selectedGuardMode;
        set
        {
            if (value is null || !Set(ref _selectedGuardMode, value))
            {
                return;
            }

            _service.SetLatencyPreferences(_service.Settings.Latency with { GuardMode = value.Mode });
        }
    }

    /// <summary>
    /// Whether a measurement may restart the adapter to make a setting take effect.
    /// </summary>
    /// <remarks>
    /// Off by default and worth the explanation next to it: most NDIS advanced keywords
    /// only take effect once the miniport restarts, and that drops every connection on it
    /// for a few seconds. Without this the run reports such candidates as needing a
    /// restart rather than measuring a value the driver is not using.
    /// </remarks>
    public bool AllowAdapterRestart
    {
        get => _service.Settings.Latency.AllowAdapterRestart;
        set
        {
            if (_service.Settings.Latency.AllowAdapterRestart == value)
            {
                return;
            }

            _service.SetLatencyPreferences(_service.Settings.Latency with { AllowAdapterRestart = value });
            Raise();
        }
    }

    /// <summary>Downlink capacity in Mbit/s, when the user knows it.</summary>
    public string ManualDownlinkMbps
    {
        get => _service.Settings.Latency.ManualDownlinkMbps?.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture)
            ?? string.Empty;
        set
        {
            if (LinkSpeedInput.TryRead(value, out var parsed))
            {
                _service.SetLatencyPreferences(_service.Settings.Latency with { ManualDownlinkMbps = parsed });
            }

            Raise();
        }
    }

    public LatencyTargetOption SelectedLatencyTarget
    {
        get => _selectedLatencyTarget;
        set
        {
            if (value is null || !Set(ref _selectedLatencyTarget, value))
            {
                return;
            }

            Raise(nameof(IsCustomLatencyTarget));
            Raise(nameof(IsApplicationLatencyTarget));
            Raise(nameof(IsValorantLatencyTarget));
            Raise(nameof(CanSelectValorantRttRegion));

            if (value.Kind == LatencyTargetKind.Application)
            {
                _ = RefreshLatencyProcessesAsync();
            }

            PersistLatencyPreferences();
        }
    }

    /// <summary>Whether discovery offered more than one endpoint to choose between.</summary>
    public bool HasLatencyEndpointChoice => LatencyEndpoints.Count > 1;

    /// <summary>Whether the host/port box applies to the current choice.</summary>
    public bool IsCustomLatencyTarget => _selectedLatencyTarget.Kind == LatencyTargetKind.Custom;

    public bool IsApplicationLatencyTarget => _selectedLatencyTarget.Kind == LatencyTargetKind.Application;

    public bool IsValorantLatencyTarget => IsApplicationLatencyTarget
        && (_selectedLatencyProcess?.Contains("VALORANT", StringComparison.OrdinalIgnoreCase) ?? false);

    public bool CanSelectValorantRttRegion => IsValorantLatencyTarget && !IsLatencyBusy;

    public string ValorantRttRegionSummary => _service.Settings.Latency.ValorantRttRegion is { IsValid: true } region
        ? $"Network RTT alanı: {region}"
        : "Önce VALORANT'ta Network RTT (Text Only) seçeneğini aç ve görüntü modunu Pencereli Tam Ekran yap.";

    public string LatencyCustomTarget
    {
        get => _latencyCustomTarget;
        set
        {
            if (Set(ref _latencyCustomTarget, value))
            {
                PersistLatencyPreferences();
            }
        }
    }

    public string? SelectedLatencyProcess
    {
        get => _selectedLatencyProcess;
        set
        {
            if (value is not null && Set(ref _selectedLatencyProcess, value))
            {
                Raise(nameof(IsValorantLatencyTarget));
                Raise(nameof(CanSelectValorantRttRegion));
                PersistLatencyPreferences();
            }
        }
    }

    public void SetValorantCaptureRegion(ScreenCaptureRegion region)
    {
        _service.SetValorantCaptureRegion(region);
        Raise(nameof(ValorantRttRegionSummary));
    }

    /// <summary>
    /// Whether the loaded-latency lane may create a send-rate limit.
    /// </summary>
    /// <remarks>
    /// Off unless the user turns it on, because it creates a Windows QoS policy. One that
    /// appeared without being asked for is exactly what a user should never find.
    /// </remarks>
    public bool TrafficGuardEnabled
    {
        get => _service.Settings.Latency.TrafficGuardEnabled;
        set
        {
            if (_service.Settings.Latency.TrafficGuardEnabled == value)
            {
                return;
            }

            _service.SetLatencyPreferences(_service.Settings.Latency with { TrafficGuardEnabled = value });
            Raise();
        }
    }

    /// <summary>The one executable whose bulk sending may be paced. Never guessed.</summary>
    public string TrafficGuardApplication
    {
        get => _service.Settings.Latency.TrafficGuardApplication ?? string.Empty;
        set
        {
            var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_service.Settings.Latency.TrafficGuardApplication, trimmed, StringComparison.Ordinal))
            {
                return;
            }

            _service.SetLatencyPreferences(_service.Settings.Latency with { TrafficGuardApplication = trimmed });
            Raise();
        }
    }

    /// <summary>Uplink capacity in Mbit/s, when the user knows it better than a measurement.</summary>
    public string ManualUplinkMbps
    {
        get => _service.Settings.Latency.ManualUplinkMbps?.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture)
            ?? string.Empty;
        set
        {
            if (LinkSpeedInput.TryRead(value, out var parsed))
            {
                _service.SetLatencyPreferences(_service.Settings.Latency with { ManualUplinkMbps = parsed });
            }

            Raise();
        }
    }

    /// <summary>
    /// Writes the target choice through to the service, rejecting anything unparseable.
    /// </summary>
    /// <remarks>
    /// A malformed host is reported next to the box rather than silently falling back to
    /// the reference target, which would leave the user measuring something they did not
    /// ask for and being told nothing about it.
    /// </remarks>
    private void PersistLatencyPreferences()
    {
        var preferences = _service.Settings.Latency with
        {
            TargetKind = _selectedLatencyTarget.Kind,
            TargetProcess = _selectedLatencyProcess,
        };

        LatencyTargetError = string.Empty;

        if (_selectedLatencyTarget.Kind == LatencyTargetKind.Custom)
        {
            if (string.IsNullOrWhiteSpace(_latencyCustomTarget))
            {
                InvalidTarget("Ölçülecek bir ana bilgisayar veya IP gir.");
                return;
            }

            if (!LatencyTargetSpec.TryParse(_latencyCustomTarget, out var spec, out var error))
            {
                InvalidTarget(error ?? "Hedef ayrıştırılamadı.");
                return;
            }

            preferences = preferences with
            {
                TargetHost = spec.Host,
                TargetPort = spec.Port,
                TargetProtocol = spec.Protocol,
            };
        }

        if (_selectedLatencyTarget.Kind == LatencyTargetKind.Application
            && string.IsNullOrWhiteSpace(_selectedLatencyProcess))
        {
            InvalidTarget("Ölçülecek çalışan bir uygulama seç.");
            return;
        }

        IsLatencyTargetValid = true;
        _service.SetLatencyPreferences(preferences);
        LatencyTargetSummary = preferences.ToSpec().Describe();
    }

    /// <summary>
    /// Records that what is on screen is not measurable, and stops the buttons.
    /// </summary>
    /// <remarks>
    /// The service keeps its previous target, which is right - nothing should be silently
    /// pointed somewhere the user did not choose - but the commands must not run against
    /// it while the screen shows something else. Writing the error and leaving the buttons
    /// live is how a measurement of the old target ended up under the new target's name.
    /// </remarks>
    private void InvalidTarget(string message)
    {
        LatencyTargetError = message;
        IsLatencyTargetValid = false;
    }

    /// <summary>Whether a measurement may start: nothing running, and a usable target.</summary>
    private bool CanRunLatency() => !_isLatencyBusy && _isLatencyTargetValid;

    /// <summary>
    /// Whether the target on screen can actually be measured.
    /// </summary>
    /// <remarks>
    /// Bound by the card so the error text and the disabled buttons cannot disagree, and
    /// checked by every measuring command's <c>CanExecute</c> - which also covers the
    /// keyboard, since a disabled command does not run on Enter either.
    /// </remarks>
    public bool IsLatencyTargetValid
    {
        get => _isLatencyTargetValid;
        private set
        {
            if (Set(ref _isLatencyTargetValid, value))
            {
                RaiseLatencyCommandStates();
            }
        }
    }

    private void RaiseLatencyCommandStates()
    {
        LatencyTestCommand.RaiseCanExecuteChanged();
        LatencyDeepTestCommand.RaiseCanExecuteChanged();
        LatencyRetestCommand.RaiseCanExecuteChanged();
        LatencyRestoreCommand.RaiseCanExecuteChanged();
        LatencyPrimaryCommand.RaiseCanExecuteChanged();
        LatencyCancelCommand.RaiseCanExecuteChanged();
    }

    /// <summary>One sentence saying what to do next, from the engine's own verdict.</summary>
    public string LatencySuggestion
    {
        get => _latencySuggestion;
        private set => Set(ref _latencySuggestion, value);
    }

    /// <summary>The label on the single primary button, which follows the result.</summary>
    public string LatencyPrimaryAction
    {
        get => _latencyPrimaryAction;
        private set => Set(ref _latencyPrimaryAction, value);
    }

    /// <summary>When the numbers on screen were measured.</summary>
    public string LatencyMeasuredAt
    {
        get => _latencyMeasuredAt;
        private set => Set(ref _latencyMeasuredAt, value);
    }

    /// <summary>
    /// Runs whatever the card is currently offering as the next step.
    /// </summary>
    /// <remarks>
    /// The two actions that are not measurements - allowing adapter restarts and
    /// restoring - are performed here too, so the button always does what its label says
    /// rather than sending the user hunting through the secondary area.
    /// </remarks>
    private async Task RunLatencyPrimaryActionAsync()
    {
        switch (_service.LatencyStatus.NextAction)
        {
            case LatencyNextAction.LoadTest:
                await RunLatencyDeepTestAsync().ConfigureAwait(true);
                return;

            case LatencyNextAction.Remeasure:
                await RetestLatencyAsync().ConfigureAwait(true);
                return;

            case LatencyNextAction.Restore:
            case LatencyNextAction.Recover:
                await RestoreLatencyAsync().ConfigureAwait(true);
                return;

            case LatencyNextAction.AllowRestart:
                // Consent, then immediately measure the candidates it unblocks - which is
                // the whole reason the user pressed it.
                AllowAdapterRestart = true;
                Raise(nameof(AllowAdapterRestart));
                await RetestLatencyAsync().ConfigureAwait(true);
                return;

            case LatencyNextAction.TryCandidates:
                await ApplyLowLatencyModeAsync(enabled: true).ConfigureAwait(true);
                return;

            default:
                await TestLatencyAsync().ConfigureAwait(true);
                return;
        }
    }

    /// <summary>The button label for one next action.</summary>
    private static string DescribeAction(LatencyNextAction action) => action switch
    {
        LatencyNextAction.LoadTest => "Yük altında test et",
        LatencyNextAction.Remeasure => "Yeniden ölç",
        LatencyNextAction.TryCandidates => "Uygun ayarları dene",
        LatencyNextAction.Restore => "Ayarları geri al",
        LatencyNextAction.Recover => "Kurtarmayı çalıştır",
        LatencyNextAction.AllowRestart => "İzin ver ve ölç",
        LatencyNextAction.ViewResult => "Yeniden ölç",
        _ => "Bağlantımı analiz et",
    };

    /// <summary>
    /// Fills the application picker from the live connection table.
    /// </summary>
    /// <remarks>
    /// Reading the process list and the TCP table takes long enough to be noticed, so the
    /// work happens off the UI thread and only the collection update comes back to it.
    /// </remarks>
    private async Task RefreshLatencyProcessesAsync()
    {
        try
        {
            var running = await _service.ListConnectedProcessesAsync().ConfigureAwait(true);

            // The chosen program is kept in the list whether or not it is running right now.
            var chosen = _selectedLatencyProcess;
            LatencyProcesses.Become(chosen is { Length: > 0 } && !running.Contains(chosen) ? [chosen, .. running] : running);
        }
        catch (Exception ex)
        {
            AppLog.Error("Çalışan uygulama listesi okunamadı", ex);
            LatencyTargetError = "Çalışan uygulamalar okunamadı.";
        }
    }

    /// <summary>
    /// Renders everything a finished run measured, in one block the user can read or copy.
    /// </summary>
    /// <remarks>
    /// Deliberately exhaustive and deliberately explicit about what each number is. The
    /// distinction that matters most is whether the figure is the application's own round
    /// trip or a route reference to the same address, because those are different claims
    /// and only one of them is a game's ping.
    /// </remarks>
    /// <summary>
    /// The four numbers the main screen shows, each either measured or plainly absent.
    /// </summary>
    /// <remarks>
    /// Before and after are only ever offered for the same condition against the same
    /// target: idle against idle, loaded against loaded. A card never prints a zero for
    /// something that was not measured, which is why loss is a nullable all the way down
    /// from the probe.
    /// </remarks>
    private void BuildLatencyCards(LatencyStatusView status)
    {
        var cards = new List<LatencyCard>(4);

        cards.Add(status.Idle is { } idle
            ? new LatencyCard(
                "Boştaki ping",
                $"{idle.MedianRttMs:F0} ms",
                true,
                IdleChange(status))
            : LatencyCard.NotMeasured("Boştaki ping", "Analiz çalıştır"));

        cards.Add(status.UploadLoaded is { } loaded
            ? new LatencyCard(
                "Yük altında ping",
                $"{loaded.MedianRttMs:F0} ms",
                true,
                LoadedChange(status))
            : LatencyCard.NotMeasured("Yük altında ping", "Yük altında test edilmedi"));

        cards.Add(status.Idle is { } jitter
            ? new LatencyCard("Ping dalgalanması", $"{jitter.JitterMs:F0} ms", true)
            : LatencyCard.NotMeasured("Ping dalgalanması", "Analiz çalıştır"));

        // Loss is null, not zero, whenever the instrument does not count packets - a
        // passive read of the TCP stack's own estimate, for one.
        cards.Add(status.Idle?.PacketLossPercent is { } loss
            ? new LatencyCard("Paket kaybı", $"%{loss:F1}", true)
            : LatencyCard.NotMeasured("Paket kaybı", "Bu ölçümde sayılmadı"));

        LatencyCards.Become(cards);
    }

    /// <summary>
    /// The idle before/after note, from two measurements of the same condition.
    /// </summary>
    /// <remarks>
    /// Both halves are real readings taken with the link idle against the same target.
    /// Reconstructing the "before" by adding the delta back onto the "after" would put a
    /// number on screen that was never measured.
    /// </remarks>
    private static string IdleChange(LatencyStatusView status)
        => status is { IdleBefore: { } before, IdleAfter: { } after }
            && !ReferenceEquals(before, after)
            ? $"Önce {before.MedianRttMs:F0} ms → sonra {after.MedianRttMs:F0} ms"
            : string.Empty;

    /// <summary>The loaded before/after note, only when a cap was measured both ways.</summary>
    private static string LoadedChange(LatencyStatusView status)
        => status is { UploadLoaded: { } before, UploadLoadedAfter: { } after }
            ? $"Sınır öncesi {before.MedianRttMs:F0} ms → sonrası {after.MedianRttMs:F0} ms"
            : string.Empty;

    private static string DescribeLane(LatencyLaneState state) => state switch
    {
        LatencyLaneState.Completed => "Yapıldı",
        LatencyLaneState.Available => "Denenmedi",
        LatencyLaneState.NotApplicable => "Uygun değil",
        LatencyLaneState.Blocked => "Engelli",
        _ => "Tamamlanmadı",
    };

    private void ApplyLatencyResultSummary(LatencyStatusView status)
    {
        var result = _service.LatencyResult;
        var lines = new List<string>
        {
            $"Hedef: {(string.IsNullOrWhiteSpace(status.Target) ? "—" : status.Target)} · {status.Protocol}",
            status.RouteReferenceOnly
                ? "Bu değer aynı adrese rota referansıdır; uygulamanın kendi gidiş-dönüş süresi değildir."
                : "Bu değer ölçülen protokolün gerçek gidiş-dönüş süresidir.",
        };

        if (status.Idle is { } idle)
        {
            lines.Add($"Boşta: {Numbers(idle)}");
            lines.Add($"Ölçüm çözünürlüğü: {idle.ClockResolutionMs:F2} ms · "
                + $"kayıp eşiği {idle.RemoteAttempts} denemede bir probe = %{idle.LossQuantumPercent:F1}");
        }

        lines.Add(status.UploadLoaded is { } upload
            ? $"Gönderim altında: {Numbers(upload)}"
            : "Gönderim altında: ölçülmedi.");

        lines.Add(status.DownloadLoaded is { } download
            ? $"İndirme altında: {Numbers(download)}"
            : "İndirme altında: ölçülmedi.");

        if (status.Path is { } path)
        {
            lines.Add($"Hat doluyken ping artışı — gönderirken: {Milliseconds(path.UploadQueueingMs)} · "
                + $"indirirken: {Milliseconds(path.DownloadQueueingMs)}");
        }

        if (result.Capacity.HasUplink || result.Capacity.HasDownlink)
        {
            lines.Add($"Ölçülen internet hızı: {result.Capacity.Describe()}");
        }

        if (status.TrafficGuard is { } guard && guard.Status != TrafficGuardStatus.Off)
        {
            lines.Add($"Gönderme sınırı: {guard.Summary}");

            if (guard.ThrottleBitsPerSecond is { } cap)
            {
                lines.Add($"Kullanılan sınır: {cap / 1_000_000d:F1} Mbit/s"
                    + (guard.RetainedThroughputShare is { } retained
                        ? $" · korunan hız %{retained * 100:F0}"
                        : string.Empty));
            }

            if (guard.UplinkBeforeKbps is { } before)
            {
                lines.Add($"Gönderim hızı: {before / 1000:F1} Mbit/s → "
                    + $"{(guard.UplinkAfterKbps is { } after ? $"{after / 1000:F1}" : "—")} Mbit/s");
            }

            foreach (var trial in guard.Trials)
            {
                lines.Add($"  denenen sınır · {trial}");
            }
        }

        if (status.Improvement is { } improvement)
        {
            lines.Add($"Doğrulanmış kazanç: ping {improvement.MedianMs:F1} ms · en yüksek pingler {improvement.P95Ms:F1} ms");
        }

        foreach (var verdict in result.Verdicts.Where(entry => entry.ConfidenceLowerMs is not null))
        {
            lines.Add($"  {verdict.Description}: güven aralığı "
                + $"[{verdict.ConfidenceLowerMs:F1}, {verdict.ConfidenceUpperMs:F1}] ms");
        }

        lines.Add(status.Applied.Count > 0
            ? $"Uygulanan: {string.Join(" · ", status.Applied)}"
            : "Uygulanan değişiklik yok.");

        if (status.Rejected.Count > 0)
        {
            lines.Add($"Geri alınan: {string.Join(" · ", status.Rejected.Select(entry => $"{entry.Change} ({entry.Reason})"))}");
        }

        if (status.Applied.Count == 0 && status.State is LatencyModeState.NoLocalGain or LatencyModeState.MonitoringOnly)
        {
            lines.Add("Kazanç bulunamadı: bu bir hata değildir. Ölçülen koşullarda yerel olarak "
                + "uygulanabilir, tekrarlanan bir iyileşme yoktu ve hiçbir ayar tutulmadı.");
        }

        foreach (var notice in status.Notices)
        {
            lines.Add($"Not: {notice}");
        }

        LatencyResultSummary = string.Join(Environment.NewLine, lines);
        LatencyDataUsedSummary = result.DataUsedBytes > 0
            ? $"Bu testte izlenen veri: {Bytes(result.DataUsedBytes)}"
            : "Bu testte veri sayacı okunmadı.";

        static string Numbers(LatencyMeasurement measurement) =>
            $"median {measurement.MedianRttMs:F1} ms · p95 {measurement.P95RttMs:F1} ms · "
            + (measurement.RemoteReplies >= 100 ? $"p99 {measurement.P99RttMs:F1} ms · " : "p99 için örnek yetersiz · ")
            + $"jitter {measurement.JitterMs:F1} ms · "
            + (measurement.PacketLossPercent is { } loss
                ? $"kayıp %{loss:F1} ({measurement.RemoteReplies}/{measurement.RemoteAttempts})"
                : $"kayıp ölçülmedi ({measurement.RemoteReplies} örnek)");

        static string Milliseconds(double? value) => value is { } number ? $"{number:F0} ms" : "ölçülmedi";

        static string Bytes(long value) => value switch
        {
            < 1024 * 1024 => $"{value / 1024d:F0} KB",
            < 1024L * 1024 * 1024 => $"{value / (1024d * 1024):F1} MB",
            _ => $"{value / (1024d * 1024 * 1024):F2} GB",
        };
    }

    private async Task ClearLatencyProfilesAsync()
    {
        try
        {
            AnswerLatency(await Task.Run(() => _service.ClearLatencyProfiles()).ConfigureAwait(true)
                ? "Kayıtlı gecikme sonuçları silindi; sonraki ölçüm baştan yapılacak."
                : "Silinecek kayıtlı gecikme sonucu yoktu.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException or UnauthorizedAccessException)
        {
            AnswerLatency($"Kayıtlı gecikme sonuçları silinemedi: {UserMessages.For(ex)}");
        }
    }

    private async Task RunLatencyDeepTestAsync()
    {
        BeginLatency("Yük altında test hazırlanıyor…");
        IsDeepTestRunning = true;
        LatencyHeadline = "Açık · yük altında derin test yapılıyor";

        try
        {
            var result = await _service.RunLoadedLatencyTestAsync().ConfigureAwait(true);
            ApplyLatencyStatus(_service.LatencyStatus);
            AnswerLatency(result.StatusLine);
        }
        catch (OperationCanceledException)
        {
            AnswerLatency("Derin test durduruldu; bu çalışmanın yaptığı değişiklikler geri alındı.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Yük altında gecikme ölçümü başarısız", ex);
            AnswerLatency($"Yük altında ölçüm yapılamadı: {UserMessages.For(ex)}");
        }
        finally
        {
            IsDeepTestRunning = false;
            EndLatency();
            ApplyLatencyStage(_service.LatencyStage);
        }
    }

    /// <summary>
    /// Stops whatever latency work is running, not only the deep test.
    /// </summary>
    /// <remarks>
    /// Every path restores what it changed on the way out, so this is safe from any of
    /// them; the button used to be inert during the ordinary optimization, which is the
    /// longest running of the three.
    /// </remarks>
    private void CancelLatencyRun() => _service.CancelLatencyRun();

    /// <summary>The service publishes stages off the UI thread; marshal before binding.</summary>
    private void OnLatencyStageChanged(LoadedLaneProgress progress)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyLatencyStage(progress);
            return;
        }

        _dispatcher.BeginInvoke(() => ApplyLatencyStage(progress));
    }

    private void ApplyLatencyStage(LoadedLaneProgress progress)
    {
        LatencyStageTitle = progress.Title;
        LatencyStageInstruction = progress.Instruction;
        LatencyStageRate = progress.DescribeRate();
        LatencyStageRemaining = progress.Remaining is { TotalSeconds: > 0 } remaining
            ? $"Kalan süre: {remaining.TotalSeconds:F0} sn"
            : string.Empty;
        LatencyStageData = progress.DataUsedBytes > 0
            ? $"Bu testte izlenen veri: {progress.DescribeData()}"
            : string.Empty;

        // A stage that has already committed or rolled back has nothing left to stop.
        _latencyStageCanCancel = progress.CanCancel;
        LatencyCancelCommand.RaiseCanExecuteChanged();
        Raise(nameof(IsLatencyProgressVisible));

        // Only while it runs: the last stage of an earlier test is still there afterwards,
        // and it must not be read as the answer to this one.
        if (_isDeepTestRunning && progress.Outcome is { Length: > 0 } outcome)
        {
            LatencyStatusLine = outcome;
        }
    }

    private async Task RetestLatencyAsync()
    {
        BeginLatency("Kayıtlı sonuç yok sayılarak baştan ölçülüyor…");

        try
        {
            await _service.RetestLatencyAsync().ConfigureAwait(true);
            ApplyLatencyStatus(_service.LatencyStatus);
        }
        catch (Exception ex)
        {
            AppLog.Error("Gecikme yeniden ölçülemedi", ex);
            AnswerLatency($"Yeniden ölçüm başarısız: {UserMessages.For(ex)}");
        }
        finally
        {
            EndLatency();
        }
    }

    /// <summary>Shows the smart queue at work without a line. Only the layout check uses it.</summary>
    internal void PreviewPing(LatencyStatusView status) => ApplyLatencyStatus(status);

    private readonly StandingLine _latencyLine = new();

    private static string EngineLine(LatencyStatusView status)
        => string.IsNullOrWhiteSpace(status.Detail) ? status.Headline : status.Detail;

    /// <summary>How the thing the user asked for ended. It stays long enough to be read.</summary>
    private void AnswerLatency(string message)
        => LatencyStatusLine = _latencyLine.Answer(message, EngineLine(_service.LatencyStatus));

    /// <summary>A run the user started, from the press of the button to its answer.</summary>
    private void BeginLatency(string message)
    {
        _latencyLine.Forget();
        _latencyRuns++;
        IsLatencyBusy = true;
        LatencyStatusLine = message;
    }

    private void EndLatency()
    {
        _latencyRuns--;
        IsLatencyBusy = _latencyRuns > 0 || _service.IsLatencyBusy;
    }

    private int _latencyRuns;

    /// <summary>Copies one structured status into the properties the card binds to.</summary>
    private void ApplyLatencyStatus(LatencyStatusView status)
    {
        LatencyStatusLine = _latencyLine.Engine(EngineLine(status));
        RefreshLatencyFlow(status);
        PingCard = DpiBypass.Core.Network.Latency.LatencyHeadline.From(status, DateTimeOffset.UtcNow);
        LatencyHeadline = status.Headline;
        LatencyStatusSeverity = status.Severity;
        LatencyTargetSummary = string.IsNullOrWhiteSpace(status.Target)
            ? _service.Settings.Latency.ToSpec().Describe()
            : $"{status.Target} ({status.Protocol})"
                + (status.RouteReferenceOnly ? " · rota referansı, uygulamanın kendi RTT'si değil" : string.Empty);

        LatencyPathSummary = status.Path?.Summary ?? string.Empty;
        LatencyGuardSummary = status.TrafficGuard?.Summary ?? "Gönderme sınırı kapalı.";

        // One sentence and one action, both from the engine's own structured verdict
        // rather than assembled here from words in a report.
        LatencySuggestion = status.Suggestion;
        LatencyPrimaryAction = DescribeAction(status.NextAction);
        LatencyMeasuredAt = status.Idle is { } measured
            ? $"Son ölçüm: {measured.MeasuredAt.ToLocalTime():HH:mm}"
            : string.Empty;

        BuildLatencyCards(status);

        LatencyLanes.Become([.. status.Lanes.Select(lane =>
            new LatencyLaneEntry(lane.Title, lane.Detail, DescribeLane(lane.State)))]);

        RaiseLatencyCommandStates();

        LatencyAppliedChanges.Become(status.Applied);

        // The cause is shown next to the reason so "measured and useless" and "never tried"
        // cannot read as the same outcome.
        LatencyRejectedChanges.Become([.. status.Rejected.Select(rejection => new LatencyRejectionEntry(
            rejection.Change,
            $"{rejection.CauseLabel} — {rejection.Reason}",
            rejection.WasMeasured))]);

        // Discovery can find several endpoints for one application, and which of them is
        // the session is not something this can decide for the user.
        var pinned = _service.Settings.Latency.PinnedEndpoint;
        LatencyEndpoints.Become([.. _service.LatencyResult.Candidates.Select(candidate => new LatencyEndpointEntry(
            LatencyTargetResolver.EndpointKey(candidate.Endpoint),
            candidate.Display,
            candidate.Why))]);

        _selectedLatencyEndpoint = LatencyEndpoints.FirstOrDefault(entry => entry.Key == pinned);
        Raise(nameof(SelectedLatencyEndpoint));
        Raise(nameof(HasLatencyEndpointChoice));

        ApplyLatencyResultSummary(status);
    }

    /// <summary>
    /// Shows the switch where the engine has it - except while the engine is still being
    /// told, when its answer is the old one and the switch would jump back under the pointer.
    /// </summary>
    private void ReflectLowLatencyMode()
    {
        if (_latencyRuns == 0)
        {
            _lowLatencyMode = _service.Settings.LowLatencyMode;
            Raise(nameof(LowLatencyMode));
        }
    }

    private async Task ApplyLowLatencyModeAsync(bool enabled)
    {
        BeginLatency(enabled
            ? "Bağlantın ölçülüyor; yalnızca pingi gerçekten düşüren ayarlar kalacak…"
            : "Özgün ağ kartı ayarları geri yükleniyor…");

        try
        {
            await _service.SetLowLatencyModeAsync(enabled).ConfigureAwait(true);
            ApplyLatencyStatus(_service.LatencyStatus);
        }
        catch (Exception ex)
        {
            AppLog.Error("Ping düşürme durumu değiştirilemedi", ex);
            AnswerLatency($"Ping düşürme değiştirilemedi: {UserMessages.For(ex)}");
        }
        finally
        {
            EndLatency();
            ReflectLowLatencyMode();
        }
    }

    private async Task TestLatencyAsync()
    {
        BeginLatency("ağ kartı ayarı değiştirilmeden modem ve internet gecikmesi ölçülüyor…");

        try
        {
            await _service.TestLatencyAsync().ConfigureAwait(true);
            ApplyLatencyStatus(_service.LatencyStatus);
        }
        catch (Exception ex)
        {
            AppLog.Error("Gecikme ölçümü başarısız", ex);
            AnswerLatency($"Gecikme ölçülemedi: {UserMessages.For(ex)}");
        }
        finally
        {
            EndLatency();
        }
    }

    /// <summary>
    /// Puts everything back: adapter properties from the snapshot, and every QoS policy
    /// this application owns.
    /// </summary>
    /// <remarks>
    /// The dedicated restore path is called explicitly rather than reached sideways by
    /// switching the mode off, because it is the one entry point that sweeps policies a
    /// crashed run may have left behind as well as the snapshot's adapter settings. The
    /// mode is then turned off so the card does not claim to be optimising a machine it
    /// has just put back.
    /// </remarks>
    private async Task RestoreLatencyAsync()
    {
        BeginLatency("Ağ kartı ayarların eski hâline getiriliyor, hız sınırı kaldırılıyor…");

        try
        {
            await _service.RestoreLatencyAsync().ConfigureAwait(true);

            if (_service.Settings.LowLatencyMode)
            {
                await _service.SetLowLatencyModeAsync(false).ConfigureAwait(true);
            }

            ApplyLatencyStatus(_service.LatencyStatus);
        }
        catch (Exception ex)
        {
            AppLog.Error("Gecikme ayarları geri yüklenemedi", ex);
            AnswerLatency($"Geri yükleme başarısız: {UserMessages.For(ex)}");
        }
        finally
        {
            EndLatency();
            ReflectLowLatencyMode();
        }
    }

    // --- Siteler -------------------------------------------------------------

    public string NewDomain
    {
        get => _newDomain;
        set
        {
            if (Set(ref _newDomain, value))
            {
                AddDomainCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public DomainEntry? SelectedDomain
    {
        get => _selectedDomain;
        set
        {
            if (Set(ref _selectedDomain, value))
            {
                RemoveDomainCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string DomainStatus { get => _domainStatus; private set => Set(ref _domainStatus, value); }

    /// <summary>"ok", "error" or "" - the colour of <see cref="DomainStatus"/>; the wording stays the source of truth.</summary>
    public string DomainStatusSeverity { get => _domainStatusSeverity; private set => Set(ref _domainStatusSeverity, value); }

    /// <summary>Text the domain list is narrowed by. Empty shows everything.</summary>
    public string DomainFilter
    {
        get => _domainFilter;
        set
        {
            if (!Set(ref _domainFilter, value))
            {
                return;
            }

            // The predicate reads the field, so one refresh re-runs it. The list
            // itself stays virtualised; only its rows change.
            FilteredDomains.Refresh();
            Raise(nameof(HasFilter));
            Raise(nameof(DomainsViewEmpty));
        }
    }

    public bool HasFilter => !string.IsNullOrWhiteSpace(_domainFilter);

    /// <summary>
    /// The domain list as the filter narrows it. The underlying collection stays
    /// complete, so the engine's learned-domain events need no extra bookkeeping.
    /// </summary>
    public ICollectionView FilteredDomains { get; }

    /// <summary>Nothing survives the current filter (or the list is empty) - drives the empty state.</summary>
    public bool DomainsViewEmpty => FilteredDomains.IsEmpty;

    private bool FilterDomain(object item)
    {
        return item is DomainEntry entry
            && (string.IsNullOrWhiteSpace(_domainFilter)
                || entry.Domain.Contains(_domainFilter.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public string DomainSummary =>
        $"{Domains.Count} alan adı korunuyor · {Domains.Count(d => d.Origin == DomainOrigin.Learned)} tanesi kendiliğinden bulundu";

    public bool AutoDiscover
    {
        get => _service.Settings.AutoDiscoverBlockedSites;
        set
        {
            if (_service.Settings.AutoDiscoverBlockedSites == value)
            {
                return;
            }

            _service.ApplyDiscoverySetting(value);
            Raise();
        }
    }

    public RecheckOption SelectedRecheck
    {
        get => _selectedRecheck;
        set
        {
            if (value is not null && Set(ref _selectedRecheck, value) && !_suppressPersist)
            {
                _service.ApplyRecheckInterval(value.Seconds);
            }
        }
    }

    private async Task AddDomainAsync()
    {
        if (DomainName.FromInput(_newDomain) is not { } domain)
        {
            DomainStatusSeverity = "error";
            DomainStatus = $"'{_newDomain.Trim()}' bir site adresine benzemiyor. Örnek: ornek.com";
            return;
        }

        bool added;

        // Off the UI thread: the list lives in the elevated helper, and a round trip that
        // waits behind a queued save is not something the window should stop drawing for.
        try
        {
            added = await Task.Run(() => _service.AddDomain(domain)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException or UnauthorizedAccessException)
        {
            DomainStatusSeverity = "error";
            DomainStatus = $"'{domain}' eklenemedi: {UserMessages.For(ex)}";
            return;
        }

        if (!added)
        {
            DomainStatusSeverity = "ok";
            DomainStatus = $"'{domain}' zaten korunuyor.";
            return;
        }

        DomainStatusSeverity = "ok";
        DomainStatus = $"'{domain}' eklendi. Alt alan adları da kapsanır.";
        NewDomain = string.Empty;
        RefreshDomains();
    }

    private async Task RemoveSelectedDomainAsync()
    {
        if (_selectedDomain is not { } entry)
        {
            return;
        }

        bool removed;
        try
        {
            removed = await Task.Run(() => _service.RemoveDomain(entry.Domain)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Alan adı çıkarılamadı", ex);
            removed = false;
        }

        DomainStatusSeverity = removed ? "ok" : "error";
        DomainStatus = removed
            ? $"'{entry.Domain}' artık korunmuyor."
            : $"'{entry.Domain}' çıkarılamadı.";

        RefreshDomains();
    }

    private void RefreshDomains()
    {
        var excluded = new HashSet<string>(_service.Settings.ExcludedDomains, StringComparer.OrdinalIgnoreCase);
        var manual = new HashSet<string>(_service.Settings.ExtraDomains, StringComparer.OrdinalIgnoreCase);
        var learned = new HashSet<string>(_service.LearnedDomains, StringComparer.OrdinalIgnoreCase);

        var entries = new List<DomainEntry>();

        foreach (var domain in BlockedSiteCatalog.All.Where(d => !excluded.Contains(d)))
        {
            entries.Add(new DomainEntry(domain, DomainOrigin.BuiltIn));
        }

        foreach (var domain in learned.Where(d => !excluded.Contains(d)))
        {
            entries.Add(new DomainEntry(domain, DomainOrigin.Learned));
        }

        foreach (var domain in manual.Where(d => !excluded.Contains(d) && !learned.Contains(d)))
        {
            entries.Add(new DomainEntry(domain, DomainOrigin.Manual));
        }

        Domains.Become([.. entries.DistinctBy(e => e.Domain, StringComparer.OrdinalIgnoreCase).OrderBy(e => e.Domain, StringComparer.Ordinal)]);

        if (_selectedDomain is { } selected && !Domains.Contains(selected))
        {
            SelectedDomain = null;
        }

        Raise(nameof(DomainSummary));
        Raise(nameof(DomainsViewEmpty));
    }

    private (IReadOnlyList<string> Learned, int Extra, int Excluded) _domainsShown = ([], -1, -1);

    /// <summary>
    /// The sites found on earlier days live in the engine, and arrive with its first answer
    /// rather than with the window; the command line can change the list as well.
    /// </summary>
    private void RefreshDomainsIfChanged()
    {
        var settings = _service.Settings;
        var now = (_service.LearnedDomains, settings.ExtraDomains.Count, settings.ExcludedDomains.Count);
        if (now.Item2 == _domainsShown.Extra && now.Item3 == _domainsShown.Excluded
            && now.Item1.SequenceEqual(_domainsShown.Learned))
        {
            return;
        }

        _domainsShown = now;
        RefreshDomains();
    }

    // --- Vodafone Sınırsız Modu / hotspot diagnostics ------------------------

    /// <summary>
    /// The mode's master switch: the TTL rewrite on registered networks, and the checks.
    /// </summary>
    /// <remarks>
    /// Switching it on here registers the network the machine is on and installs the
    /// rewrite for it. Whether the rule actually went up is a separate question the card
    /// answers in <see cref="VodafoneRewriteLine"/>, because on Windows it needs both
    /// administrator rights and the WinDivert driver.
    /// </remarks>
    public bool VodafoneModeEnabled
    {
        get => _service.Settings.VodafoneModeEnabled;
        set
        {
            if (_vodafoneBusy || _service.Settings.VodafoneModeEnabled == value)
            {
                return;
            }

            _ = ApplyVodafoneModeAsync(value);
        }
    }

    private readonly StandingLine _vodafoneAnswer = new();
    private readonly StandingLine _hotspotAnswer = new();
    private bool _vodafoneBusy;

    private void AnswerHotspot(string message)
        => HotspotSuggestion = _hotspotAnswer.Answer(message, _hotspotView.Suggestion ?? string.Empty);

    /// <summary>
    /// Off the UI thread: the first request starts the engine, and Windows may be asking for
    /// permission while it does. The window froze for as long as that took.
    /// </summary>
    private async Task ApplyVodafoneModeAsync(bool enabled)
    {
        if (_vodafoneBusy)
        {
            return;
        }

        _vodafoneBusy = true;
        _vodafoneAnswer.Forget();
        VodafoneStatusLine = enabled ? "Açılıyor…" : "Kapatılıyor…";

        try
        {
            await Task.Run(() =>
            {
                if (enabled) _service.EnableVodafoneModeHere();
                else _service.DisableVodafoneMode();
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Vodafone Sınırsız Modu değiştirilemedi", ex);
            _vodafoneAnswer.Answer(UserMessages.For(ex), _service.HotspotView.Headline);
        }
        finally
        {
            _vodafoneBusy = false;
            Raise(nameof(VodafoneModeEnabled));
            Raise(nameof(HotspotDiagnostics));
            RefreshVodafoneNetworks();
        }
    }

    /// <summary>
    /// Whether moving to a different network runs the checks by itself.
    /// </summary>
    /// <remarks>
    /// Anyone who had the retired TTL mode enabled gets this switched on by the config
    /// migration, so the upgrade leaves them with the replacement rather than a gap. The
    /// "Tanıla" button works whatever this is set to.
    /// </remarks>
    public bool HotspotDiagnostics
    {
        get => _service.Settings.HotspotDiagnostics;
        set
        {
            if (_service.Settings.HotspotDiagnostics == value)
            {
                return;
            }

            _service.SetHotspotDiagnostics(value);
            Raise();
        }
    }

    public bool IsHotspotBusy
    {
        get => _isHotspotBusy;
        private set
        {
            if (Set(ref _isHotspotBusy, value))
            {
                HotspotDiagnoseCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string HotspotStatusLine
    {
        get => _hotspotStatusLine;
        private set => Set(ref _hotspotStatusLine, value);
    }

    public string VodafoneStatusLine
    {
        get => _vodafoneStatusLine;
        private set => Set(ref _vodafoneStatusLine, value);
    }

    /// <summary>What the TTL rewrite is doing, in one line, with its packet counter.</summary>
    public string VodafoneRewriteLine
    {
        get => _vodafoneRewriteLine;
        private set => Set(ref _vodafoneRewriteLine, value);
    }

    /// <summary>Colour for <see cref="VodafoneRewriteLine"/>.</summary>
    public string VodafoneRewriteSeverity
    {
        get => _vodafoneRewriteSeverity;
        private set => Set(ref _vodafoneRewriteSeverity, value);
    }

    /// <summary>
    /// Drop outbound IPv6 on the shared adapter while the mode is active.
    /// </summary>
    /// <remarks>
    /// Reachable from the card because leaving it on is the right answer for the
    /// connection this feature is about and the wrong one for anybody who actually needs
    /// IPv6 on a tethered link. The Linux build exposes the same switch.
    /// </remarks>
    public bool VodafoneDropIPv6
    {
        get => _service.Settings.VodafoneDropIPv6;
        set
        {
            if (_service.Settings.VodafoneDropIPv6 == value)
            {
                return;
            }

            _service.SetVodafoneDropIPv6(value);
            Raise();
            RefreshHotspotStatus();
        }
    }

    public VodafoneNetworkEntry? SelectedVodafoneNetwork
    {
        get => _selectedVodafoneNetwork;
        set
        {
            if (Set(ref _selectedVodafoneNetwork, value))
            {
                ForgetVodafoneNetworkCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private async Task RunHotspotDiagnosticsAsync()
    {
        IsHotspotBusy = true;
        HotspotStatusLine = "Bağlantı kontrol ediliyor…";
        ApplyHotspotView();

        try
        {
            await _service.RunHotspotDiagnosticsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The user moved networks or switched the mode off; the service has already
            // dropped the result that would no longer describe where we are.
        }
        catch (Exception ex)
        {
            AppLog.Error("Hotspot tanılaması başarısız", ex);
        }
        finally
        {
            IsHotspotBusy = false;

            // The card is rebuilt from the service's own view, so the result shown is
            // always the one the service accepted for the network we are on now.
            ApplyHotspotView();
        }
    }

    /// <summary>Remembers the network we are on, without switching the mode off and on.</summary>
    private async Task RememberCurrentVodafoneNetworkAsync()
    {
        try
        {
            await Task.Run(() => _service.RememberCurrentVodafoneNetwork()).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException or UnauthorizedAccessException)
        {
            AnswerHotspot(UserMessages.For(ex));
            return;
        }

        RefreshVodafoneNetworks();
    }

    /// <summary>
    /// Copies the service's structured hotspot state onto the card.
    /// </summary>
    /// <remarks>
    /// Nothing here reads <c>ToReport()</c>. That text is written for a person to paste
    /// into a support thread; it lives under "Teknik ayrıntılar" and is never the source
    /// of what the interface believes.
    /// </remarks>
    private void ApplyHotspotView()
    {
        var view = _service.HotspotView;
        _hotspotView = view;

        HotspotCards.Become(view.Cards);
        HotspotDetails.Become(view.TechnicalDetails);

        VodafoneStatusLine = _vodafoneAnswer.Engine(view.Headline);
        VodafoneRewriteLine = view.RewriteLine;
        VodafoneRewriteSeverity = view.RewriteSeverity;
        HotspotStatusSeverity = view.Severity;
        HotspotSuggestion = _hotspotAnswer.Engine(view.Suggestion ?? string.Empty);
        HotspotReport = view.Report;
        HotspotCheckedAt = view.CheckedAt is { } checkedAt
            ? $"Son kontrol: {checkedAt.ToLocalTime():dd.MM.yyyy HH:mm}"
            : "Bu ağda henüz kontrol yapılmadı.";
        HotspotStatusLine = view.Run == HotspotRunState.Running
            ? "Bağlantı kontrol ediliyor…"
            : view.Headline;

        Raise(nameof(HasHotspotResult));
        Raise(nameof(HasVodafoneNetworks));
        Raise(nameof(IsLegacyCleanupAvailable));
        RememberVodafoneNetworkCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Whether there are numbers to show, as opposed to an empty state.</summary>
    public bool HasHotspotResult => _hotspotView.Run == HotspotRunState.Completed;

    /// <summary>Whether the remembered-network list has anything in it.</summary>
    public bool HasVodafoneNetworks => VodafoneNetworks.Count > 0;

    /// <summary>
    /// Whether an older build actually left something to clean up on this machine.
    /// </summary>
    /// <remarks>
    /// The button is hidden otherwise. A migration note about a retired sub-feature is
    /// not something to show somebody who installed the app last week.
    /// </remarks>
    public bool IsLegacyCleanupAvailable => _hotspotView.LegacyCleanupAvailable;

    public string HotspotStatusSeverity
    {
        get => _hotspotStatusSeverity;
        private set => Set(ref _hotspotStatusSeverity, value);
    }

    /// <summary>The single suggested next step for this network.</summary>
    public string HotspotSuggestion
    {
        get => _hotspotSuggestion;
        private set => Set(ref _hotspotSuggestion, value);
    }

    /// <summary>When the shown result was measured.</summary>
    public string HotspotCheckedAt
    {
        get => _hotspotCheckedAt;
        private set => Set(ref _hotspotCheckedAt, value);
    }

    /// <summary>The full report, for the details section only.</summary>
    public string HotspotReport
    {
        get => _hotspotReport;
        private set => Set(ref _hotspotReport, value);
    }

    private async Task CleanUpLegacyHotspotAsync()
    {
        HotspotMigrationResult migration;
        try
        {
            migration = await Task.Run(() => _service.CleanUpLegacyHotspotConfiguration()).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException or UnauthorizedAccessException)
        {
            AnswerHotspot($"Eski hotspot ayarları temizlenemedi: {UserMessages.For(ex)}");
            return;
        }

        Raise(nameof(HotspotDiagnostics));
        Raise(nameof(VodafoneModeEnabled));
        Raise(nameof(VodafoneDropIPv6));
        RefreshVodafoneNetworks();
        AnswerHotspot(migration.Summary);
    }

    private void ForgetSelectedVodafoneNetwork()
    {
        if (_selectedVodafoneNetwork is not { } network)
        {
            return;
        }

        _service.ForgetVodafoneNetwork(network.Key);
        RefreshVodafoneNetworks();
    }

    /// <summary>
    /// Rebuilds the saved-network list, and only when it has actually changed.
    /// </summary>
    /// <remarks>
    /// The rebuild is conditional because this runs on every service notification, and
    /// the service notifies often - counters, state transitions, a learned domain. An
    /// unconditional clear-and-refill emptied the selection several times a second, so
    /// "select a network and press forget" was a race the user could not reliably win:
    /// the row was deselected out from under the pointer and the button greyed itself
    /// out again. Comparing first means the list only moves when its contents differ.
    /// </remarks>
    private void RefreshVodafoneNetworks()
    {
        var current = _service.Network;
        var match = _service.Settings.MatchVodafoneNetwork(current);

        var entries = _service.Settings.VodafoneModeNetworks
            .Select(network =>
            {
                var name = string.IsNullOrWhiteSpace(network.DisplayName) ? network.Key : network.DisplayName;
                var adapter = string.IsNullOrWhiteSpace(network.AdapterName)
                    ? string.Empty
                    : $"  ({network.AdapterName})";

                // "Current" is the matcher's answer, not a key comparison: a phone
                // hotspot arrives under a new key every session, and the row the user
                // is sitting on has to be marked as such.
                return new VodafoneNetworkEntry(
                    network.Key,
                    name + adapter,
                    match is not null && ReferenceEquals(match, network));
            })
            .ToList();

        // By key: a renamed network is a new row, and still the one that was chosen.
        var selected = _selectedVodafoneNetwork?.Key;
        if (VodafoneNetworks.Become(entries))
        {
            SelectedVodafoneNetwork = VodafoneNetworks.FirstOrDefault(entry => entry.Key == selected);
        }

        Raise(nameof(HasVodafoneNetworks));
        RefreshHotspotStatus();
    }

    private void RefreshHotspotStatus()
    {
        // A run in progress owns the panel. Any unrelated service change - a counter, a
        // state transition - would otherwise replace "checking..." with the stale line.
        if (IsHotspotBusy || _vodafoneBusy)
        {
            return;
        }

        ApplyHotspotView();
    }

    public bool StartEngineOnLaunch
    {
        get => _service.Settings.StartEngineOnLaunch;
        set
        {
            if (_service.Settings.StartEngineOnLaunch == value)
            {
                return;
            }

            _service.Settings.StartEngineOnLaunch = value;
            _service.SaveSettings();
            Raise();
        }
    }

    private async Task RestartAsync()
    {
        IsBusy = true;
        try
        {
            await _service.StopAsync().ConfigureAwait(true);
            await _service.StartAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Yeniden başlatma başarısız", ex);
            _connection.Adopt(Core.Connection.ConnectionPhase.Failed, DescribeStartFailure(ex));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task TestAsync()
    {
        if (!_isRunning)
        {
            ProbeSummary = "Test için önce korumayı başlat. Bu düğme DPI motorunun gerçek sonucunu sınar.";
            return;
        }

        ProbeSummary = "discord.com test ediliyor…";
        try
        {
            var result = await _service.VerifyAsync().ConfigureAwait(true);
            ProbeSummary = FormatProbe("discord.com", result);
        }
        catch (Exception ex)
        {
            AppLog.Error("discord.com testi başarısız", ex);
            ProbeSummary = $"discord.com testi çalıştırılamadı: {UserMessages.For(ex)}";
        }
    }

    private async Task TestAllAsync()
    {
        if (!_isRunning)
        {
            ProbeSummary = "Test için önce korumayı başlat.";
            return;
        }

        ProbeSummary = "Tüm Discord adresleri test ediliyor…";
        try
        {
            var results = await _service.VerifyAllAsync().ConfigureAwait(true);
            ProbeSummary = results.Count == 0
                ? "Test sonucu alınamadı. Yeniden dene; sürerse Günlük sayfasına bak."
                : string.Join(Environment.NewLine, results.Select(r => FormatProbe(r.Host, r.Result)));
        }
        catch (Exception ex)
        {
            AppLog.Error("Discord adresleri testi başarısız", ex);
            ProbeSummary = $"Discord adresleri test edilemedi: {UserMessages.For(ex)}";
        }
    }

    private Task RetuneAsync() => RetuneAsync(measureThroughput: false, CancellationToken.None);

    /// <summary>
    /// Runs a sweep, optionally including the transfer that measures sustained speed.
    /// </summary>
    /// <param name="measureThroughput">
    /// Only ever true because the user pressed the button that says what it will cost.
    /// </param>
    private async Task RetuneAsync(bool measureThroughput, CancellationToken cancellationToken)
    {
        // Two buttons lead here and both are off while it runs, but a search can also be
        // overtaken by one: only the latest may say how it ended.
        var run = ++_tuningRun;
        IsTuning = true;
        _lastTuningStep = null;
        TuningStatus = measureThroughput
            ? "Yöntemler ölçülüyor · hız testi dahil…"
            : "Yöntemler ölçülüyor…";

        try
        {
            var result = await _service.RetuneAsync(measureThroughput, cancellationToken).ConfigureAwait(true);
            if (run != _tuningRun) return;
            TuningStatus = _service.Internet != InternetState.Online
                ? $"{InternetCheck.NoNetworkTitle}. {InternetCheck.Describe(_service.Internet)}"
                // Nothing at all came back: another request, or a new network, took over
                // before this one had an answer. That is not "nothing works here".
                : result is null ? "Arama yarıda kaldı. İstersen yeniden başlat."
                : result.Winner is null
                ? "Çalışan bir yöntem bulunamadı. Farklı bir DNS modu veya kapsam dene."
                : result.Rationale;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException { Message: "REQUEST_CANCELLED" })
        {
            // Not a failure, and the status line has to stop saying "measuring" either way.
            if (run == _tuningRun) TuningStatus = "Arama durduruldu.";
        }
        catch (Exception ex)
        {
            AppLog.Error("Yöntem araması başarısız", ex);
            if (run == _tuningRun) TuningStatus = $"Yöntem aranamadı: {UserMessages.For(ex)}";
        }
        finally
        {
            if (run == _tuningRun)
            {
                IsTuning = false;
                _lastTuningStep = null;
            }
        }
    }

    private int _tuningRun;

    /// <summary>When the last step of a search was shown, until its line is taken down.</summary>
    private DateTime? _lastTuningStep;

    private static string FormatProbe(string host, ProbeResult result) => result.Success
        ? $"{host}: erişilebilir · {result.Elapsed.TotalMilliseconds:F0} ms{(result.HttpStatus is null ? string.Empty : $" · HTTP {result.HttpStatus}")}"
        : $"{host}: {ProtectionService.DescribeOutcome(result.Outcome)}";

    /// <summary>1 while a refresh is queued on the dispatcher and has not started yet.</summary>
    private int _serviceRefreshQueued;

    /// <summary>
    /// Schedules one refresh of everything the service state feeds, however many times
    /// the service says it changed before the dispatcher gets to it.
    /// </summary>
    /// <remarks>
    /// The helper reports a change on every status poll, on every reply and for every
    /// change event it queued in between, and the refresh below rebuilds most of the
    /// window. One dispatcher operation per notification let a busy second - a sweep, a
    /// network change, a burst of learned domains - stack up dozens of identical full
    /// refreshes in front of input and rendering, which is a window that stutters or
    /// stops answering. Only the latest state matters, so a refresh that is already
    /// waiting absorbs the rest.
    /// </remarks>
    private void OnServiceChanged()
    {
        if (Interlocked.Exchange(ref _serviceRefreshQueued, 1) != 0)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            // Cleared before the refresh runs, so a change that lands while it is reading
            // the service queues the next one instead of being lost.
            Volatile.Write(ref _serviceRefreshQueued, 0);
            RefreshFromService();
        });
    }

    private void RefreshFromService()
    {
        IsRunning = _service.State is ProtectionState.Running or ProtectionState.Degraded;
        ProtectionState = _service.State;
        SyncConnectionWithService();

        // A released filter is reported as what it is. The watchdog is reopening it, and
        // saying "Koruma etkin" over traffic that is going out untouched would be the one
        // thing this window must never do.
        var filterDown = _service.IsFilterDown;

        StatusHeadline = filterDown
            ? "Koruma duraklatıldı, yeniden açılıyor"
            : _service.State switch
            {
                ProtectionState.Running => "Koruma açık",
                ProtectionState.Degraded when _service.Internet != InternetState.Online => InternetCheck.NoNetworkTitle,
                ProtectionState.Degraded => "Koruma açık, site hâlâ açılmıyor",
                ProtectionState.Starting => "Açılıyor…",
                ProtectionState.Stopping => "Kapatılıyor…",
                _ => "Koruma kapalı",
            };

        StatusSeverity = filterDown
            ? "warn"
            : _service.State switch
            {
                ProtectionState.Running => "ok",
                ProtectionState.Degraded => "warn",
                _ => "off",
            };

        StatusDetail = _service is { State: ProtectionState.Degraded, Internet: not InternetState.Online }
            ? InternetCheck.Describe(_service.Internet)
            : _service.StatusDetail ?? string.Empty;
        RefreshVerification();
        NetworkName = _service.Network.DisplayName;
        IspSummary = _service.Detection?.Summary ?? _service.Isp.DisplayName;
        StrategySummary = _service.State == ProtectionState.Stopped ? "Koruma açılınca seçilir" : _service.Strategy.Name;

        // Reflect what the service actually settled on without writing it back.
        _suppressPersist = true;
        try
        {
            var settings = _service.Settings;
            SelectedIsp = IspOptions.FirstOrDefault(o => o.Id == settings.ManualIspProfileId) ?? _selectedIsp;
            SelectedDns = DnsOptions.FirstOrDefault(o => o.Mode == settings.DnsMode) ?? _selectedDns;
            SelectedStrategy = StrategyOptions.FirstOrDefault(o => o.Id == settings.ManualStrategyId) ?? _selectedStrategy;
            SelectedScope = ScopeOptions.FirstOrDefault(o => o.Scope == settings.Scope) ?? _selectedScope;
            SelectedRecheck = RecheckOptions.FirstOrDefault(o => o.Seconds == settings.RecheckIntervalSeconds) ?? _selectedRecheck;
        }
        finally
        {
            _suppressPersist = false;
        }

        // A search the engine started by itself has nobody waiting for its last word, so
        // "14/14 · …" stayed on screen as though it were still going.
        if (!IsTuning && _lastTuningStep is { } step && DateTime.UtcNow - step > TimeSpan.FromSeconds(20))
        {
            _lastTuningStep = null;
            TuningStatus = string.Empty;
        }

        RefreshDomainsIfChanged();
        RefreshCounters();
        RefreshOverview();
        if (!_vodafoneBusy)
        {
            Raise(nameof(VodafoneModeEnabled));
        }

        Raise(nameof(VodafoneDropIPv6));
        Raise(nameof(HotspotDiagnostics));
        RefreshVodafoneNetworks();
        ReflectLowLatencyMode();
        ApplyLatencyStatus(_service.LatencyStatus);
        IsLatencyBusy = _latencyRuns > 0 || _service.IsLatencyBusy;
        Raise(nameof(TrafficGuardEnabled));
        Raise(nameof(TrafficGuardApplication));

        // Whether the resolver layer is up moves with the protection state, so the line
        // is rebuilt here rather than only when the switch is used.
        if (!_lunarAdBlockBusy)
        {
            Raise(nameof(BlockLunarAds));
            ApplyLunarAdBlockState(_service.DescribeLunarAdBlock());
        }

        StateChanged?.Invoke();
    }

    /// <summary>
    /// Surfaces a settings write that did not land, and clears the banner when one does.
    /// </summary>
    /// <remarks>
    /// The service only raises this when the answer changes, so a disk that stays full
    /// produces one banner rather than a new one on every timer tick.
    /// </remarks>
    private void OnSaveStatusChanged(ConfigSaveResult? failure)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => OnSaveStatusChanged(failure));
            return;
        }

        SettingsSaveWarning = failure?.Describe() ?? string.Empty;
        SettingsSaveFailed = failure is not null;
    }

    private string _settingsSaveWarning = string.Empty;

    /// <summary>Why the last settings write did not land, or empty when it did.</summary>
    public string SettingsSaveWarning
    {
        get => _settingsSaveWarning;
        private set => Set(ref _settingsSaveWarning, value);
    }

    private bool _settingsSaveFailed;

    /// <summary>Whether the "applied but not saved" banner and its retry button are shown.</summary>
    public bool SettingsSaveFailed
    {
        get => _settingsSaveFailed;
        private set
        {
            if (Set(ref _settingsSaveFailed, value))
            {
                RetrySaveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// Writes the settings again, on the user's request.
    /// </summary>
    /// <remarks>
    /// The point of the banner: "kaydedilemedi" with no way to act on it is a notification,
    /// not a recovery. Once the user has closed whatever held the file - or freed some
    /// space - one button puts their settings on disk without them having to set each one
    /// again.
    /// </remarks>
    private async Task RetrySettingsSaveAsync()
    {
        bool saved;
        try
        {
            saved = await Task.Run(() => _service.RetrySave()).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException or UnauthorizedAccessException)
        {
            SettingsSaveWarning = $"Ayarlar hâlâ kaydedilemiyor: {UserMessages.For(ex)}";
            return;
        }

        if (saved)
        {
            SettingsSaveWarning = string.Empty;
            SettingsSaveFailed = false;
            return;
        }

        SettingsSaveWarning = _service.LastSaveFailure?.Describe()
            ?? "Ayarlar hâlâ kaydedilemiyor.";
    }

    private string _diagnosticReportStatus = string.Empty;

    /// <summary>What the last "save a report" attempt did, or empty before the first one.</summary>
    public string DiagnosticReportStatus
    {
        get => _diagnosticReportStatus;
        private set => Set(ref _diagnosticReportStatus, value);
    }

    private string _diagnosticReportSeverity = string.Empty;

    /// <summary>"ok", "warn" or empty. Never the only thing carrying the meaning.</summary>
    public string DiagnosticReportSeverity
    {
        get => _diagnosticReportSeverity;
        private set => Set(ref _diagnosticReportSeverity, value);
    }

    /// <summary>
    /// Collects everything a support conversation needs into one archive.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The snapshot is taken the moment the button is pressed, before the file dialog
    /// opens, so the report describes the state the user was looking at when they decided
    /// to save it rather than whatever it had drifted to while they chose a folder.
    /// </para>
    /// <para>
    /// Nothing is measured. No probe, no load test, no connection change: this reads what
    /// is already known. And nothing is uploaded - the archive is written where the user
    /// put it and goes no further.
    /// </para>
    /// </remarks>
    private async Task SaveDiagnosticReportAsync()
    {
        DiagnosticReportSeverity = string.Empty;
        DiagnosticReportStatus = "Anlık durum toplanıyor…";

        DiagnosticSnapshot snapshot;
        try
        {
            snapshot = await Task.Run(() => _service.CaptureDiagnostics()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Tanı raporu hazırlanamadı", ex);
            DiagnosticReportSeverity = "error";
            DiagnosticReportStatus = $"Rapor hazırlanamadı: {UserMessages.For(ex)}";
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Tanı raporunu kaydet",
            FileName = $"dpibypass-tani-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            DefaultExt = ".zip",
            Filter = "Sıkıştırılmış arşiv (*.zip)|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog() != true)
        {
            // The user's own decision, not a failure.
            DiagnosticReportSeverity = string.Empty;
            DiagnosticReportStatus = "Kaydetme iptal edildi.";
            return;
        }

        DiagnosticReportStatus = "Rapor yazılıyor…";
        var result = await DiagnosticReportWriter
            .WriteAsync(dialog.FileName, snapshot)
            .ConfigureAwait(true);

        if (!result.Saved)
        {
            DiagnosticReportSeverity = "error";
            DiagnosticReportStatus = result.Failure ?? "Rapor kaydedilemedi.";
            AppLog.Warning($"Tanı raporu kaydedilemedi: {result.Failure}");
            return;
        }

        DiagnosticReportSeverity = "ok";
        DiagnosticReportStatus =
            $"Rapor kaydedildi: {System.IO.Path.GetFileName(result.Path)} · {snapshot.MaskedValues} tanımlayıcı değer maskelendi. "
            + "Dosya yalnızca bu bilgisayarda; hiçbir yere gönderilmedi.";
        AppLog.Info($"Tanı raporu kaydedildi ({snapshot.MaskedValues} değer maskelendi).");
    }

    private void OnDomainLearned(string domain)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => OnDomainLearned(domain));
            return;
        }

        RefreshDomains();
        DomainStatusSeverity = "ok";
        DomainStatus = $"Yeni engelli site bulundu ve eklendi: {domain}";
    }

    public event Action? StateChanged;

    private string _verificationSummary = "Koruma kapalıyken doğrulama yapılmaz.";

    /// <summary>
    /// Whether the target site is actually reachable, as its own fact.
    /// </summary>
    /// <remarks>
    /// "Koruma etkin" means a driver handle is open and a strategy is installed. It says
    /// nothing about whether discord.com answers, and showing the two as one green state
    /// is how somebody ends up staring at a reassuring window while nothing loads. This
    /// line is separate, and it carries the time of the last check that really got
    /// through - so "verified" can be read as "verified a moment ago" or "verified twenty
    /// minutes ago and not since".
    /// </remarks>
    public string VerificationSummary
    {
        get => _verificationSummary;
        private set => Set(ref _verificationSummary, value);
    }

    private string _verificationSeverity = string.Empty;

    /// <summary>"ok" / "warn" / "error" / "", alongside the wording rather than instead of it.</summary>
    public string VerificationSeverity
    {
        get => _verificationSeverity;
        private set => Set(ref _verificationSeverity, value);
    }

    private void RefreshVerification()
    {
        // On the way out as well: a green "discord.com açılıyor" under "Koruma kapatılıyor"
        // says the opposite of what is happening.
        if (_service.State is ProtectionState.Stopped or ProtectionState.Stopping)
        {
            VerificationSummary = string.Empty;
            VerificationSeverity = string.Empty;
            return;
        }

        if (_service.Internet != InternetState.Online)
        {
            VerificationSummary = "İnternet gelince siteler otomatik denetlenecek.";
            VerificationSeverity = "warn";
            return;
        }

        if (_service.LastProbe is not { } probe)
        {
            VerificationSummary = "discord.com deneniyor…";
            VerificationSeverity = "warn";
            return;
        }

        var verified = _service.LastVerifiedAt;

        if (probe.Success)
        {
            VerificationSummary =
                $"discord.com açılıyor · {probe.Elapsed.TotalMilliseconds:F0} ms · "
                + $"son başarılı kontrol {Ago(verified)}";
            VerificationSeverity = "ok";
            return;
        }

        // A failing check with an earlier success behind it is a different situation from
        // one that has never worked, and the difference is what tells somebody whether
        // this just broke or never started.
        VerificationSummary = verified is null
            ? $"discord.com açılmadı · {ProtectionService.DescribeOutcome(probe.Outcome)} · bu oturumda hiç erişilemedi"
            : $"discord.com şu anda açılmıyor · {ProtectionService.DescribeOutcome(probe.Outcome)} · "
                + $"son başarılı kontrol {Ago(verified)}";
        VerificationSeverity = "error";
    }

    /// <summary>How long ago something happened, in words rather than a bare timestamp.</summary>
    private static string Ago(DateTimeOffset? moment)
    {
        if (moment is not { } value)
        {
            return "yok";
        }

        var elapsed = DateTimeOffset.Now - value;
        return elapsed switch
        {
            { TotalSeconds: < 60 } => $"az önce ({value:HH:mm:ss})",
            { TotalMinutes: < 60 } => $"{(int)elapsed.TotalMinutes} dk önce ({value:HH:mm})",
            { TotalHours: < 24 } => $"{(int)elapsed.TotalHours} sa önce ({value:HH:mm})",
            _ => $"{value:dd.MM.yyyy HH:mm}",
        };
    }

    /// <summary>How often the counters are re-read while the window is on screen.</summary>
    private static readonly TimeSpan VisibleRefreshInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether anybody can currently see what this view model formats.
    /// </summary>
    /// <remarks>
    /// Written on the UI thread and read from the packet path, so it is read and written
    /// through <see cref="Volatile"/> rather than left to the JIT: a thread that missed
    /// the window coming back would go on queueing hostnames nobody drains.
    /// </remarks>
    public bool IsPresentationActive
    {
        get => Volatile.Read(ref _presentationActive);
        private set => Volatile.Write(ref _presentationActive, value);
    }

    /// <summary>
    /// Tells the view model whether anybody is looking at it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the presentation counters stop: formatting packet totals, a DNS summary and
    /// three relative timestamps for a window nobody can see is work whose entire output
    /// is discarded. Protection, the network watch, the DNS proxy and everything the user
    /// asked for run exactly as before - this timer draws nothing but text. Coming back
    /// re-reads immediately, so the window is current the moment it is on screen rather
    /// than one interval stale.
    /// </para>
    /// <para>
    /// It stops rather than slows down. A slower tick still wakes the dispatcher, still
    /// formats every counter and still raises the property changes that walk the binding
    /// graph of a window in the notification area; the output was discarded either way,
    /// so the only thing the interval bought was doing it less often. An app started
    /// straight into the tray never received the visibility change that used to slow it
    /// at all, so it formatted counters every two seconds for the whole session - which
    /// is precisely the state this exists to cover.
    /// </para>
    /// </remarks>
    public void SetPresentationActive(bool active)
    {
        IsPresentationActive = active;

        if (!active)
        {
            _refreshTimer.Stop();
            return;
        }

        _refreshTimer.Start();
        RefreshPresentation();
        RefreshFromService();
        OfferUpdate();
        LookForUpdateSoon();

        // Everything that was queued rather than posted while the window was away now
        // has somewhere to go.
        QueueLogDrain();
        RequeueHostDrain();
    }

    /// <summary>Re-reads everything on screen whose text goes stale on its own.</summary>
    private void RefreshPresentation()
    {
        RefreshCounters();
        RefreshTraffic();
        UpdateLatencyElapsed();

        // The wording is relative ("3 dk önce"), so it goes stale on its own even when
        // nothing has changed.
        RefreshVerification();
    }

    private void RefreshCounters()
    {
        var stats = _service.Stats;
        EngineCounters = stats is null
            ? "Motor çalışmıyor."
            : $"El sıkışma incelendi: {stats.Inspected:N0} · yeniden yazıldı: {stats.Rewritten:N0} · "
                + $"parça: {stats.SegmentsSent:N0} · sahte paket: {stats.DecoysSent:N0} · "
                + $"QUIC engellendi: {stats.QuicHandshakesBlocked:N0} · hata: {stats.Errors:N0}";

        DnsSummary = _service.ActiveDnsMode switch
        {
            DnsMode.EncryptedLoopback when _service.DnsProviderInUse == DohResolver.NetworkProvider =>
                "Şifreli DNS sunucularına ulaşılamıyor; internet kesilmesin diye ağın kendi DNS sunucusu kullanılıyor.",
            DnsMode.EncryptedLoopback =>
                $"Şifreli DNS etkin · sağlayıcı: {_service.DnsProviderInUse ?? "Cloudflare"} · "
                    + $"sorgu: {_service.DnsQueriesServed:N0} · önbellek: {_service.DnsCacheHits:N0}",
            DnsMode.PublicResolvers => "Genel çözümleyiciler kullanılıyor (1.1.1.1 · 8.8.8.8 · 9.9.9.9)",
            _ => "Sistem DNS ayarları değiştirilmedi.",
        };
    }

    /// <summary>
    /// Records a host the engine rewrote, batching the way the log lines do.
    /// </summary>
    /// <remarks>
    /// This is raised from the packet path, once per rewritten handshake, and it used to
    /// post its own dispatcher operation every time. Opening a busy page is hundreds of
    /// handshakes in a second or two, which is hundreds of operations queued ahead of
    /// layout - the same starvation the log lines were already batched to avoid.
    /// </remarks>
    private void OnHostRewritten(string host, string strategyId)
    {
        _pendingHosts.Enqueue($"{DateTime.Now:HH:mm:ss}  {host}");

        // Bounded, like the log queue and for the same reason - only more so, because
        // this one is fed once per rewritten handshake from the packet path. The page
        // shows the hundred most recent hostnames, so a queue holding several times that
        // is already more than can ever be displayed; without the bound, an app left in
        // the notification area during a long session grew a list of hostnames whose only
        // future was being trimmed off the end of the display.
        if (Interlocked.Increment(ref _pendingHostCount) > PendingHostCapacity
            && _pendingHosts.TryDequeue(out _))
        {
            // Oldest first: the list is newest at the top, so what falls off the back of
            // the queue is what would have fallen off the bottom of the page. Counted
            // rather than measured, because this runs once per rewritten handshake and
            // asking a concurrent queue its length is not the free answer it looks like.
            Interlocked.Decrement(ref _pendingHostCount);
        }

        RequeueHostDrain();
    }

    private void DrainHosts()
    {
        Interlocked.Exchange(ref _hostDrainQueued, 0);

        var added = 0;
        while (added < LogDrainBudget && _pendingHosts.TryDequeue(out var line))
        {
            Interlocked.Decrement(ref _pendingHostCount);
            added++;
            if (ProtectedHosts.Contains(line))
            {
                continue;
            }

            ProtectedHosts.Insert(0, line);
        }

        while (ProtectedHosts.Count > 100)
        {
            ProtectedHosts.RemoveAt(ProtectedHosts.Count - 1);
        }

        // Anything past the budget is picked up by the next pass rather than by this one.
        if (!_pendingHosts.IsEmpty)
        {
            RequeueHostDrain();
        }
    }

    private void RequeueHostDrain()
    {
        if (!IsPresentationActive)
        {
            return;
        }

        if (Interlocked.Exchange(ref _hostDrainQueued, 1) == 1)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainHosts));
        }
        catch (Exception)
        {
            // Shutting down; the remaining hostnames are a display backlog.
            Interlocked.Exchange(ref _hostDrainQueued, 0);
        }
    }

    private void OnTuningProgress(string name, int index, int total)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => OnTuningProgress(name, index, total));
            return;
        }

        TuningStatus = $"{index}/{total} · {name}";
        _lastTuningStep = DateTime.UtcNow;
        ReportProfileTrial(name, index, total);
    }

    /// <summary>
    /// Queues a log line for the UI, batching whatever arrives before the dispatcher
    /// next comes up for air.
    /// </summary>
    /// <remarks>
    /// This is called from every thread in the app - the packet workers, the tuner,
    /// the DNS proxy, the IPC loop - and the engine logs in bursts. Posting one
    /// dispatcher operation per line meant a start-up sweep could queue hundreds of
    /// them ahead of layout and rendering, and a dispatcher with a backlog it never
    /// clears is a window that never paints: the blank rectangle that reads as a
    /// crashed application. One operation per burst puts the lines on screen just as
    /// promptly and leaves the UI thread free between them.
    /// </remarks>
    private void OnLogWritten(LogEntry entry)
    {
        _pendingLogLines.Enqueue(entry.ToString());

        // Bounded: the page shows the last few hundred lines, so holding thousands of
        // older ones to drop them on arrival is memory spent to no effect. The file keeps
        // everything, and the count of what the UI missed is shown with the log.
        if (Interlocked.Increment(ref _pendingLogCount) > PendingLogCapacity
            && _pendingLogLines.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pendingLogCount);
            Interlocked.Increment(ref _droppedLogLines);
        }

        QueueLogDrain();
    }

    /// <summary>
    /// Asks the UI thread to take what is queued, unless nobody is looking at it.
    /// </summary>
    /// <remarks>
    /// While the window is away, every line used to buy a dispatcher operation, a
    /// collection change and - once the log page has been visited - a WPF container pass
    /// over a list with no pixels. The lines stay in their bounded queue instead and
    /// arrive together when the window comes back. Nothing is lost that would have been
    /// kept: the queue holds several times what the page displays, the page only ever
    /// shows the last few hundred lines, and the file on disk has all of it either way.
    /// </remarks>
    private void QueueLogDrain()
    {
        if (!IsPresentationActive)
        {
            return;
        }

        // Already queued: the pending drain will pick this line up as well.
        if (Interlocked.Exchange(ref _logDrainQueued, 1) == 1)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainLogLines));
        }
        catch (Exception)
        {
            // The dispatcher is shutting down. The lines are already in the log file,
            // and throwing here would take down whichever engine thread logged.
            Interlocked.Exchange(ref _logDrainQueued, 0);
        }
    }

    private void DrainLogLines()
    {
        // Cleared first, so a line written while this is running queues its own drain
        // rather than being left in the queue with nobody coming back for it.
        Interlocked.Exchange(ref _logDrainQueued, 0);

        var added = 0;
        while (added < LogDrainBudget && _pendingLogLines.TryDequeue(out var line))
        {
            Interlocked.Decrement(ref _pendingLogCount);
            added++;
            AppendLogLine(line);
        }

        while (LogLines.Count > LogCapacity)
        {
            // The oldest line is only on screen if it got through the filter. Taking the
            // first visible one off regardless ate through a filtered view, line by line.
            var oldest = LogLines[0];
            LogLines.RemoveAt(0);
            if (_visibleLogLines.Count > 0 && ReferenceEquals(_visibleLogLines[0], oldest))
            {
                _visibleLogLines.RemoveAt(0);
            }
        }

        RefreshLogFilter(rebuild: false);

        // Whatever did not fit in this pass gets its own, so the dispatcher gets a turn
        // at input and rendering in between.
        if (!_pendingLogLines.IsEmpty)
        {
            QueueLogDrain();
        }
    }

    /// <summary>
    /// Fills in what is installed on this machine. Each half stands on its own so a
    /// folder Windows refuses to enumerate costs one line rather than both.
    /// </summary>
    private async Task LoadInstalledAppsAsync()
    {
        try
        {
            var discord = await Task.Run(DiscordDetector.FindDiscord).ConfigureAwait(true);

            DiscordSummary = discord.Count == 0
                ? "Discord bulunamadı. Koruma yine de Discord alan adları için çalışır."
                : string.Join(" · ", discord.Select(d => d.Version is null ? d.Name : $"{d.Name} {d.Version}"));
        }
        catch (Exception ex)
        {
            AppLog.Error("Discord aranamadı", ex);
            DiscordSummary = "Discord aranamadı. Koruma yine de Discord alan adları için çalışır.";
        }

        try
        {
            var browsers = await Task.Run(DiscordDetector.FindBrowsers).ConfigureAwait(true);

            BrowserSummary = browsers.Count == 0
                ? "Kurulu tarayıcı bulunamadı."
                : string.Join(" · ", browsers.Select(b => b.Name));
        }
        catch (Exception ex)
        {
            AppLog.Error("Tarayıcılar aranamadı", ex);
            BrowserSummary = "Tarayıcılar aranamadı.";
        }
    }

    /// <summary>
    /// Reads the Windows startup registration, off the UI thread from the first line.
    /// </summary>
    /// <remarks>
    /// Started from the constructor, which runs before the window has drawn anything,
    /// so the part of it that executes synchronously matters. Every step here shells out
    /// to <c>schtasks.exe</c>, and launching a process is synchronous work up to the
    /// first await - on a machine still busy with the installer that started this one,
    /// that is real time spent in front of the first frame for a checkbox nobody is
    /// looking at yet. Handed to the thread pool so none of it is.
    /// </remarks>
    private async Task LoadAutoStartStateAsync()
    {
        try
        {
            // A registration the user has asked for is repaired rather than merely
            // reported. Between two runs a task can be deleted, a Run value cleaned
            // away, or a task written by an older build found to have no trigger of its
            // own - and the old behaviour was to read that as "the user turned it off"
            // and untick the checkbox, which is how autostart went missing and stayed
            // missing. A switch genuinely turned off in Windows is still respected:
            // EnsureRegisteredAsync leaves that case alone.
            var wanted = _service.Settings.StartWithWindows;
            var status = await Task.Run(() => wanted
                ? _autoStart.EnsureRegisteredAsync(_service.Settings.StartMinimised)
                : _autoStart.InspectAsync()).ConfigureAwait(true);

            // Off here and a task still registered is not somebody having turned it back on:
            // the app may not be allowed to delete what Setup registered. Only the entry
            // Windows lists under Startup Apps speaks for the user.
            var enabled = wanted ? status.IsEnabled : status.RunEntryStartsSomething;

            // Windows Settings owns its Startup Apps switch too. If the user changes
            // it there, that decision must flow back into our checkbox instead of the
            // app immediately registering itself again and undoing their choice.
            if (_service.Settings.StartWithWindows != enabled)
            {
                _service.Settings.StartWithWindows = enabled;
                _service.SaveSettings();
                Raise(nameof(StartWithWindows));
            }
        }
        catch (Exception ex)
        {
            // Autostart is a convenience. Losing it must not cost the window the rest
            // of its start-up, which is what an unobserved fault here used to do.
            AppLog.Error("Otomatik başlatma durumu okunamadı", ex);
        }
    }

    private static void OpenLogFolder()
    {
        try
        {
            AppPaths.EnsureCreated();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppPaths.LogDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("Günlük klasörü açılamadı", ex);
        }
    }

    /// <summary>
    /// Copies the on-screen log view to the clipboard. The clipboard can be briefly
    /// owned by another process, so a refusal is logged rather than thrown - the log
    /// file is untouched either way.
    /// </summary>
    /// <summary>
    /// Copies exactly what the list is showing, and says so.
    /// </summary>
    /// <remarks>
    /// With a level filter and a search box in front of the list, "copy" has two possible
    /// meanings and only one of them is what the user is looking at. It copies the visible
    /// rows, and the log line it writes afterwards names the filter that was applied, so
    /// nobody pastes a filtered extract into a bug report believing it is the whole log.
    /// </remarks>
    private void CopyLogToClipboard()
    {
        try
        {
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, VisibleLogLines));
            AppLog.Info(
                $"Günlük görünümündeki {VisibleLogLines.Count} satır panoya kopyalandı "
                + $"(süzgeç: {SelectedLogLevel.Label}"
                + (string.IsNullOrWhiteSpace(_logSearch) ? string.Empty : $", arama: '{_logSearch.Trim()}'")
                + ").");
        }
        catch (Exception ex)
        {
            AppLog.Error("Günlük panoya kopyalanamadı", ex);
        }
    }

    /// <summary>
    /// Clears the on-screen view only. The file on disk keeps every line, which is
    /// what the page caption says; pending lines queued for display are dropped with
    /// the view so "temizle" does what it says.
    /// </summary>
    private void ClearLogView()
    {
        _pendingLogLines.Clear();
        Interlocked.Exchange(ref _pendingLogCount, 0);
        Interlocked.Exchange(ref _droppedLogLines, 0);
        LogLines.Clear();
        _visibleLogLines.Clear();
        Raise(nameof(LogSummary));
    }

    /// <summary>Adds one line to the backing list, and to the view when it passes the filter.</summary>
    private void AppendLogLine(string line)
    {
        LogLines.Add(line);

        if (Matches(line))
        {
            _visibleLogLines.Add(line);
        }
    }

    /// <summary>
    /// Whether a line survives the level filter and the search box.
    /// </summary>
    /// <remarks>
    /// The level is read from the single letter the formatter puts in brackets, which is
    /// the only structure a rendered line has. A line that does not carry one - a wrapped
    /// stack trace, for instance - always passes the level filter, because hiding the
    /// second half of an exception while showing its first line is worse than showing both.
    /// </remarks>
    private bool Matches(string line)
    {
        if (SelectedLogLevel.Minimum > LogLevel.Debug && LevelOf(line) is { } level && level < SelectedLogLevel.Minimum)
        {
            return false;
        }

        var search = _logSearch;
        return string.IsNullOrWhiteSpace(search)
            || line.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static LogLevel? LevelOf(string line)
    {
        var open = line.IndexOf('[');
        if (open < 0 || open + 2 >= line.Length || line[open + 2] != ']')
        {
            return null;
        }

        return line[open + 1] switch
        {
            'D' => LogLevel.Debug,
            'I' => LogLevel.Info,
            'W' => LogLevel.Warning,
            'E' => LogLevel.Error,
            _ => null,
        };
    }

    /// <summary>
    /// Brings the visible list back in step with the filter.
    /// </summary>
    /// <param name="rebuild">
    /// True when the filter itself changed, which is the only case that needs the whole
    /// list walked. A drain passes false: it has already appended the lines that matched,
    /// and only the summary line needs refreshing.
    /// </param>
    private void RefreshLogFilter(bool rebuild)
    {
        if (rebuild)
        {
            _visibleLogLines.Clear();
            foreach (var line in LogLines)
            {
                if (Matches(line))
                {
                    _visibleLogLines.Add(line);
                }
            }
        }

        Raise(nameof(LogSummary));
    }

    public void Detach()
    {
        _refreshTimer.Stop();
        _service.SaveStatusChanged -= OnSaveStatusChanged;
        _service.Changed -= OnServiceChanged;
        _service.HostRewritten -= OnHostRewritten;
        _service.TuningProgress -= OnTuningProgress;
        _service.DomainLearned -= OnDomainLearned;
        AppLog.Written -= OnLogWritten;
        DisposeConnection();
        StopUpdates();
    }
}

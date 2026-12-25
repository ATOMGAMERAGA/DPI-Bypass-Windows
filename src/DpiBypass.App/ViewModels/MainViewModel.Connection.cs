using System.Windows;
using DpiBypass.App.Infrastructure;
using DpiBypass.Core;
using DpiBypass.Core.Connection;
using DpiBypass.Core.Logging;
using DpiBypass.Core.Network;

namespace DpiBypass.App.ViewModels;

/// <summary>
/// The main screen's connection control: one state machine, and the properties the ring
/// and its label bind to.
/// </summary>
/// <remarks>
/// Every stage on screen corresponds to something the engine actually did. Nothing here
/// waits for an animation, nothing here invents a percentage, and nothing here is on a
/// timer: when the connection is quick the screen goes quickly, and a stage that this
/// network happens to skip is simply never shown.
/// </remarks>
public sealed partial class MainViewModel
{
    private readonly ConnectionFlow _connection = new();
    private CancellationTokenSource? _connectionCancellation;
    private ConnectionSnapshot _connectionSnapshot;

    /// <summary>Which stage the connection control is drawing.</summary>
    public ConnectionPhase ConnectionPhase => _connectionSnapshot.Phase;

    /// <summary>The headline under the ring: "Koruma kapalı", "Koruma açık", and so on.</summary>
    public string ConnectionTitle => _connectionSnapshot.Title;

    /// <summary>One line under the headline. Empty when there is nothing true to say.</summary>
    /// <remarks>
    /// Somebody looking at this for the first time has one question - what do I do now -
    /// so the two stages the app rests in answer it.
    /// </remarks>
    public string ConnectionDetail => _connectionSnapshot switch
    {
        { Phase: Core.Connection.ConnectionPhase.Ready, Detail: "" } => "Açmak için soldaki düğmeye bas.",
        { Phase: Core.Connection.ConnectionPhase.CheckingNetwork, Detail: "" } => "Windows izin isterse “Evet”e bas. Bu yalnızca bir kez sorulur.",
        var current => current.Detail,
    };

    /// <summary>True while the ring should be turning.</summary>
    public bool IsConnectionWorking => _connectionSnapshot.IsWorking;

    /// <summary>True when the attempt can still be called off.</summary>
    public bool CanCancelConnection => _connectionSnapshot.CanCancel;

    public bool IsConnected => _connectionSnapshot.IsConnected;

    public bool ConnectionFailed => _connectionSnapshot.IsFailed;

    /// <summary>
    /// Protection is on and the sites still do not open. The ring offers another try then,
    /// so switching it off needs a button of its own.
    /// </summary>
    public bool CanTurnOff => _connectionSnapshot.IsFailed && _isRunning;

    /// <summary>What is protected: shown whenever nothing more pressing needs the space.</summary>
    public bool ShowsScope => !CanCancelConnection && !CanTurnOff;

    /// <summary>The glyph in the middle of the ring, which changes with the stage.</summary>
    public string ConnectionSymbol => _connectionSnapshot.Phase switch
    {
        Core.Connection.ConnectionPhase.Connected => "Checkmark",
        Core.Connection.ConnectionPhase.Failed => "Warning",
        Core.Connection.ConnectionPhase.WaitingForInternet => "WifiOff",
        Core.Connection.ConnectionPhase.Cancelling => "Dismiss",
        Core.Connection.ConnectionPhase.Disconnecting => "Power",
        _ => "Power",
    };

    /// <summary>
    /// The button's own label. Says what pressing it does, not what state the app is in.
    /// </summary>
    public string ConnectionAction => _connectionSnapshot.Phase switch
    {
        Core.Connection.ConnectionPhase.Connected => "Korumayı kapat",
        Core.Connection.ConnectionPhase.Failed => "Yeniden dene",
        Core.Connection.ConnectionPhase.WaitingForInternet => "Korumayı kapat",
        Core.Connection.ConnectionPhase.Cancelling => "İptal ediliyor…",
        Core.Connection.ConnectionPhase.Disconnecting => "Kapatılıyor…",
        _ when _connectionSnapshot.IsWorking => "Açılıyor…",
        _ => "Korumayı aç",
    };

    /// <summary>
    /// Whether the app plays its own animations.
    /// </summary>
    /// <remarks>
    /// Windows' "show animations" preference wins outright; the app's own switch can only
    /// turn motion further down, never back on over the top of it. Bound rather than baked
    /// into a style so turning it off stops the ring immediately, on a window that is
    /// already open.
    /// </remarks>
    public bool MotionEnabled
    {
        get
        {
            try
            {
                return SystemParameters.ClientAreaAnimation && !_service.Settings.ReduceMotion;
            }
            catch (Exception)
            {
                return !_service.Settings.ReduceMotion;
            }
        }
    }

    /// <summary>The ring: what it does is what <see cref="ConnectionAction"/> says.</summary>
    public AsyncRelayCommand ConnectCommand { get; private set; } = null!;

    public RelayCommand CancelConnectionCommand { get; private set; } = null!;

    private void InitialiseConnection()
    {
        _connectionSnapshot = _connection.Current;
        _connection.Changed += OnConnectionChanged;

        ConnectCommand = new AsyncRelayCommand(
            PressAsync,
            () => !_connectionSnapshot.IsWorking);

        CancelConnectionCommand = new RelayCommand(
            CancelConnection,
            () => _connectionSnapshot.CanCancel);
    }

    private void OnConnectionChanged(ConnectionSnapshot snapshot)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => OnConnectionChanged(snapshot));
            return;
        }

        _connectionSnapshot = snapshot;

        Raise(nameof(ConnectionPhase));
        Raise(nameof(ConnectionTitle));
        Raise(nameof(ConnectionDetail));
        Raise(nameof(IsConnectionWorking));
        Raise(nameof(CanCancelConnection));
        Raise(nameof(IsConnected));
        Raise(nameof(ConnectionFailed));
        Raise(nameof(CanTurnOff));
        Raise(nameof(ShowsScope));
        Raise(nameof(ConnectionSymbol));
        Raise(nameof(ConnectionAction));

        ConnectCommand.RaiseCanExecuteChanged();
        ToggleCommand.RaiseCanExecuteChanged();
        RetryCommand.RaiseCanExecuteChanged();
        CancelConnectionCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Shows a stage without anything having happened. Only the layout check uses it.</summary>
    internal void PreviewConnection(ConnectionPhase phase)
        => _connection.Adopt(phase, phase == ConnectionPhase.Connected ? ProtectedDetail : string.Empty);

    /// <summary>Stops the attempt on screen. The work behind it unwinds at its own pace.</summary>
    private void CancelConnection()
    {
        if (!_connection.TryCancel(out _))
        {
            return;
        }

        try
        {
            _connectionCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished; the screen has moved on either way.
        }
    }

    /// <summary>What "on" means, in the words of the person who switched it on.</summary>
    private const string ProtectedDetail = "Discord ve engelli siteler açılabilir. Bu pencereyi kapatsan da çalışmaya devam eder.";

    private string StartingDetail => _service.StatusDetail ?? string.Empty;

    /// <summary>The engine repeats the title when it stops cleanly; only a problem is worth a line.</summary>
    private string StoppedDetail => _service.StatusDetail is { } detail && detail != "Koruma kapalı" ? detail : string.Empty;

    /// <summary>
    /// Maps what the engine says into the stage the screen is showing.
    /// </summary>
    /// <remarks>
    /// Called from the service's own change notification, so it covers the connection
    /// coming up or dropping without anybody pressing anything - protection started at
    /// launch, the filter released and reopened, a network change re-tuning underneath.
    /// Those adopt rather than report: there is no attempt of ours for them to belong to,
    /// and the screen has to follow the engine rather than argue with it.
    /// </remarks>
    private void SyncConnectionWithService()
    {
        // The engine stays up, and says so every second, while another method is being
        // looked for. The search has the screen until it is over.
        if (_retrying && (_service.State is ProtectionState.Running or ProtectionState.Degraded))
        {
            return;
        }

        // Cancelled, and not yet back to how it was.
        if (_opening && _connectionSnapshot.Phase is Core.Connection.ConnectionPhase.Cancelling
            && _service.State is not ProtectionState.Stopped)
        {
            return;
        }

        var generation = _connectionSnapshot.Generation;

        switch (_service.State)
        {
            case ProtectionState.Running when _service.IsFilterDown:
                _connection.Report(
                    generation,
                    Core.Connection.ConnectionPhase.Verifying,
                    "Paket süzgeci yeniden açılıyor",
                    _service.StatusDetail ?? string.Empty);
                break;

            case ProtectionState.Running:
                _connection.Adopt(Core.Connection.ConnectionPhase.Connected, ProtectedDetail);
                break;

            case ProtectionState.Degraded when _service.Internet != InternetState.Online:
                _connection.Adopt(
                    Core.Connection.ConnectionPhase.WaitingForInternet,
                    InternetCheck.Describe(_service.Internet));
                break;

            case ProtectionState.Degraded:
                // Protection is running; the site still does not answer. Saying "connected"
                // over that would be the one thing this screen must never do, and saying
                // nothing leaves the user looking at a spinner that has stopped.
                _connection.Adopt(
                    Core.Connection.ConnectionPhase.Failed,
                    "Siteler hâlâ açılmıyor",
                    "Bu ağda işe yarayan bir yöntem henüz bulunamadı. Soldaki düğmeye basınca hepsi yeniden denenir.");
                break;

            case ProtectionState.Starting:
                if (!_connection.Report(
                        generation,
                        Core.Connection.ConnectionPhase.CheckingNetwork,
                        StartingDetail))
                {
                    if (!_connectionSnapshot.IsWorking)
                    {
                        _connection.Adopt(Core.Connection.ConnectionPhase.CheckingNetwork, StartingDetail);
                    }
                }

                break;

            case ProtectionState.Stopping:
                if (!_connectionSnapshot.IsWorking)
                {
                    _connection.Adopt(Core.Connection.ConnectionPhase.Disconnecting, _service.StatusDetail ?? string.Empty);
                }

                break;

            case ProtectionState.Stopped:
                if (_connectionSnapshot.Phase is not (Core.Connection.ConnectionPhase.Ready or Core.Connection.ConnectionPhase.Failed))
                {
                    _connection.Adopt(Core.Connection.ConnectionPhase.Ready, StoppedDetail);
                }

                break;
        }
    }

    /// <summary>The candidate sweep's own progress, which is the one stage with a counter.</summary>
    private void ReportProfileTrial(string name, int index, int total)
        => _connection.Report(
            _connectionSnapshot.Generation,
            Core.Connection.ConnectionPhase.TryingProfiles,
            $"{index}/{total} · {name}");

    private bool _retrying;
    private bool _opening;

    /// <summary>
    /// The ring. After a failure it says "Yeniden dene", and what there is to try again
    /// depends on what failed: finding a way through, or putting the name servers back.
    /// </summary>
    private Task PressAsync()
        => !_connectionSnapshot.IsFailed ? ToggleAsync()
            : _isRunning ? RetryAsync()
            : _service.DnsRestorePending is not null ? TurnOffAsync()
            : ToggleAsync();

    /// <summary>Looks for another method, with protection left on, on the main screen.</summary>
    private async Task RetryAsync()
    {
        if (!_connection.TryBeginRetry(out _))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref _connectionCancellation, cancellation)?.Dispose();

        _retrying = true;
        try
        {
            await RetuneAsync(measureThroughput: false, cancellation.Token).ConfigureAwait(true);
        }
        finally
        {
            _retrying = false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _connectionCancellation, null, cancellation), cancellation))
            {
                cancellation.Dispose();
            }

            SyncConnectionWithService();
        }
    }

    /// <summary>
    /// Connects or disconnects, driving the flow.
    /// </summary>
    /// <remarks>
    /// The flow is entered before any work starts, so the screen reacts to the press
    /// rather than to the first thing the engine reports - and the guard inside it, not a
    /// flag here, is what makes a second press do nothing.
    /// </remarks>
    public async Task ToggleAsync()
    {
        if (_connectionSnapshot.IsConnected || _isRunning)
        {
            await TurnOffAsync().ConfigureAwait(true);
            return;
        }

        if (!_connection.TryBeginConnect(out var generation))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _connectionCancellation, cancellation);
        previous?.Dispose();

        _opening = true;
        IsBusy = true;
        try
        {
            await _service.StartAsync(cancellation.Token).ConfigureAwait(true);

            // It may just have managed to open before it heard.
            cancellation.Token.ThrowIfCancellationRequested();

            // What the engine settled on decides the ending, not the fact that StartAsync
            // returned: it returns just as happily on a network where nothing got through.
            SyncConnectionWithService();
        }
        catch (OperationCanceledException)
        {
            // The call ends the moment it is cancelled; the engine is still putting things
            // back, and says "opening" while it does. The screen waits for it.
            var cancelling = _connection.Current.Generation;
            try
            {
                await _service.StopAsync().ConfigureAwait(true);
                _connection.Settle(cancelling, "İptal edildi.");
            }
            catch (Exception ex)
            {
                AppLog.Error("İptal edilen açılış geri alınamadı", ex);
                _connection.Report(cancelling, Core.Connection.ConnectionPhase.Failed, "Tam olarak durdurulamadı", UserMessages.For(ex));
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Koruma başlatılamadı", ex);
            StatusHeadline = "Başlatılamadı";
            StatusDetail = DescribeStartFailure(ex);
            _connection.Report(generation, Core.Connection.ConnectionPhase.Failed, "Başlatılamadı", StatusDetail);
        }
        finally
        {
            _opening = false;
            IsBusy = false;

            if (ReferenceEquals(Volatile.Read(ref _connectionCancellation), cancellation))
            {
                Interlocked.Exchange(ref _connectionCancellation, null)?.Dispose();
            }
        }
    }

    private async Task TurnOffAsync()
    {
        if (!_connection.TryBeginDisconnect(out var stopping))
        {
            _connection.Adopt(Core.Connection.ConnectionPhase.Disconnecting);
            stopping = _connection.Current.Generation;
        }

        IsBusy = true;
        try
        {
            await _service.StopAsync().ConfigureAwait(true);
            _connection.Settle(stopping);
        }
        catch (Exception ex)
        {
            AppLog.Error("Koruma durdurulamadı", ex);
            StatusHeadline = "Tam olarak durdurulamadı";
            StatusDetail = UserMessages.For(ex);
            _connection.Report(stopping, Core.Connection.ConnectionPhase.Failed, "Tam olarak durdurulamadı", StatusDetail);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Why protection did not start, preferring the engine's own account of it.
    /// </summary>
    /// <remarks>
    /// The engine runs in another process and answers a failed call with a bare code; the
    /// sentence about what actually happened travels separately, as its status line.
    /// </remarks>
    internal string DescribeStartFailure(Exception exception)
    {
        const string prefix = "Başlatılamadı: ";
        return exception is InvalidOperationException { Message: "OPERATION_FAILED" }
            && _service.StatusDetail is { } detail && detail.StartsWith(prefix, StringComparison.Ordinal)
                ? detail[prefix.Length..]
                : UserMessages.For(exception);
    }

    private void DisposeConnection()
    {
        _connection.Changed -= OnConnectionChanged;

        try
        {
            Interlocked.Exchange(ref _connectionCancellation, null)?.Dispose();
        }
        catch (Exception)
        {
            // Shutdown.
        }
    }
}

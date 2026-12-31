using System.Diagnostics;
using System.IO;
using DpiBypass.App.Infrastructure;
using DpiBypass.Core.Logging;
using DpiBypass.Core.Startup;
using DpiBypass.Core.Updates;

namespace DpiBypass.App.ViewModels;

public enum UpdateStage
{
    None,
    Available,
    Downloading,

    /// <summary>Downloaded and checked; waits for the user.</summary>
    Ready,

    /// <summary>Windows is asking for permission, and after a yes this app closes.</summary>
    Installing,
    Failed,
}

/// <summary>Finds a new version, says what is in it, and installs it only when asked to.</summary>
public sealed partial class MainViewModel
{
    private const string SetupNotStarted = "Kurulum başlatılamadı. Yeniden dene.";

    private readonly CancellationTokenSource _updatesClosed = new();

    /// <summary>Ends the wait for the next look early; see <see cref="LookForUpdateSoon"/>.</summary>
    private readonly SemaphoreSlim _updateWake = new(0);
    private readonly Lazy<UpdateClient> _updates = new(() => new UpdateClient());
    private Version? _runningVersion = typeof(MainViewModel).Assembly.GetName().Version;
    private AppUpdate? _update;

    /// <summary>When the release page last answered. This clock runs on while the computer sleeps.</summary>
    private long? _updateAnsweredAt;
    private UpdateStage _updateStage;
    private CancellationTokenSource? _updateDownload;
    private string? _updateSetup;
    private string _updateProblem = string.Empty;
    private double _updateProgress;
    private bool _isUpdatePromptOpen;
    private string _updateCheckLine = string.Empty;

    /// <summary>Something to say while the window is away: what, and what to do about it.</summary>
    public event Action<string, string>? UpdateNotice;

    /// <summary>Starts Setup. Null in a copy that Setup did not install.</summary>
    public Func<string, AppUpdate, Task<UpdateStart>>? InstallUpdate { get; set; }

    /// <summary>For what looks different at every stage.</summary>
    public UpdateStage CurrentUpdateStage => _updateStage;

    /// <summary>The message is about something that went wrong.</summary>
    public bool HasUpdateProblem => _updateStage is UpdateStage.Ready or UpdateStage.Failed && _updateProblem.Length > 0;

    public bool HasUpdate => _updateStage != UpdateStage.None;

    public bool IsUpdatePromptVisible => _isUpdatePromptOpen && HasUpdate && !IsWelcomeVisible;

    public bool IsUpdateDownloading => _updateStage == UpdateStage.Downloading;

    public bool IsUpdateInstalling => _updateStage == UpdateStage.Installing;

    /// <summary>There is a question to answer, rather than work to wait for.</summary>
    public bool IsUpdateAsking => _updateStage is UpdateStage.Available or UpdateStage.Ready or UpdateStage.Failed;

    /// <summary>Not next to a problem, which is then the thing to read.</summary>
    public bool ShowsUpdateNotes => IsUpdateAsking && _updateProblem.Length == 0 && UpdateNotes.Count > 0;

    public IReadOnlyList<string> UpdateNotes => _update?.Notes ?? [];

    public string UpdateHeading => _updateStage switch
    {
        UpdateStage.Downloading => "Güncelleme indiriliyor",
        UpdateStage.Ready => "Güncelleme hazır",
        UpdateStage.Installing => "Windows izin istiyor",
        UpdateStage.Failed => "Güncelleme tamamlanamadı",
        _ => "Yeni güncelleme geldi",
    };

    public string UpdateNewVersion => _update is null ? string.Empty : $"Sürüm {_update.Version}";

    public string UpdateOldVersion => _update is null
        ? string.Empty
        : $"Sende {_runningVersion} var · {Megabytes(_update.Size)} MB";

    public string UpdateMessage => _updateStage switch
    {
        UpdateStage.Downloading => "İndirme sürerken uygulamayı kullanabilirsin.",
        UpdateStage.Installing => "Çıkan pencerede “Evet”e bas. Uygulama kapanacak, güncellenecek ve kendiliğinden yeniden açılacak.",
        UpdateStage.Failed => _updateProblem,
        UpdateStage.Ready when _updateProblem.Length > 0 => _updateProblem,
        UpdateStage.Ready => "“Kur”a bastığında uygulama kapanır, güncellenir ve kendiliğinden yeniden açılır.",
        _ when InstallUpdate is null => "Bu kopya kurulum yapılmadan çalışıyor, bu yüzden kendini güncelleyemez. Yenisini indirme sayfasından alabilirsin.",
        _ => "Güncellemek istersen “İndir ve kur”a bas. Windows bir kez izin ister; gerisini uygulama kendisi yapar.",
    };

    public string UpdateAction => _updateStage switch
    {
        UpdateStage.Ready => "Kur",
        UpdateStage.Failed => "Yeniden dene",
        _ when InstallUpdate is null => "İndirme sayfasını aç",
        _ => "İndir ve kur",
    };

    /// <summary>The button in the corner of the window, for as long as there is an update.</summary>
    public string UpdateButtonCaption => _updateStage switch
    {
        UpdateStage.Downloading => $"İndiriliyor · %{UpdatePercent}",
        UpdateStage.Ready => "Güncellemeyi kur",
        UpdateStage.Installing => "Kuruluyor…",
        _ => "Güncellemeyi indir",
    };

    /// <summary>From nought to one.</summary>
    public double UpdateProgress => _updateProgress;

    public string UpdateProgressText => _update is null
        ? string.Empty
        : $"{Megabytes((long)(_update.Size * _updateProgress))} MB / {Megabytes(_update.Size)} MB";

    public string UpdatePercentText => $"%{UpdatePercent}";

    public string InstalledVersionText => $"Yüklü sürüm: {_runningVersion}";

    /// <summary>What the last check found, for the settings page.</summary>
    public string UpdateCheckLine { get => _updateCheckLine; private set => Set(ref _updateCheckLine, value); }

    public bool CheckForUpdates
    {
        get => _service.Settings.CheckForUpdates;
        set
        {
            if (_service.Settings.CheckForUpdates == value) return;
            _service.Settings.CheckForUpdates = value;
            _service.SaveSettings();
            Raise();
            if (value) LookForUpdateSoon();
        }
    }

    public RelayCommand ShowUpdateCommand { get; private set; } = null!;

    public RelayCommand PostponeUpdateCommand { get; private set; } = null!;

    public RelayCommand HideUpdateCommand { get; private set; } = null!;

    public RelayCommand CancelUpdateCommand { get; private set; } = null!;

    public AsyncRelayCommand AcceptUpdateCommand { get; private set; } = null!;

    public AsyncRelayCommand CheckForUpdatesCommand { get; private set; } = null!;

    private int UpdatePercent => (int)(_updateProgress * 100);

    private bool IsUpdateBusy => _updateStage is UpdateStage.Downloading or UpdateStage.Installing;

    private void InitialiseUpdates()
    {
        ShowUpdateCommand = new RelayCommand(() => OpenUpdatePrompt(true));
        HideUpdateCommand = new RelayCommand(() => OpenUpdatePrompt(false));
        PostponeUpdateCommand = new RelayCommand(PostponeUpdate);
        CancelUpdateCommand = new RelayCommand(() => _updateDownload?.Cancel());
        AcceptUpdateCommand = new AsyncRelayCommand(AcceptUpdateAsync);
        CheckForUpdatesCommand = new AsyncRelayCommand(async () =>
        {
            if (await CheckForUpdateAsync().ConfigureAwait(true) && HasUpdate) OpenUpdatePrompt(true);
        });

        // Something that arrived behind the greeting is shown after it.
        WelcomeFinished += OfferUpdate;
    }

    /// <summary>Looks for a new version now and then, for as long as the app runs.</summary>
    public async Task WatchForUpdatesAsync()
    {
        if (StoreEdition.IsCurrent) return;
        try
        {
            await Task.Delay(UpdateSchedule.First, _updatesClosed.Token).ConfigureAwait(true);
            if (!IsUpdateBusy && _updateSetup is null) await Task.Run(UpdateClient.RemoveLeftovers).ConfigureAwait(true);

            var failures = 0;
            while (true)
            {
                if (CheckForUpdates && !IsReadingUpdateProblem)
                {
                    var known = _update?.Version;
                    if (await CheckForUpdateAsync().ConfigureAwait(true))
                    {
                        failures = 0;
                        if (HasUpdate && _update!.Version != known && !IsDismissed)
                        {
                            OfferUpdate();
                            if (!IsPresentationActive)
                            {
                                UpdateNotice?.Invoke("Yeni güncelleme geldi", "Neler eklendiğini görmek için buraya tıkla.");
                            }
                        }
                    }
                    else
                    {
                        failures++;
                    }
                }

                await WaitForNextLookAsync(UpdateSchedule.After(failures)).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Asks for a look now rather than at the next turn, unless there was an answer just now.
    /// For the moments somebody is back: the window opens, the computer wakes. Any thread.
    /// </summary>
    public void LookForUpdateSoon()
    {
        if (_updateWake.CurrentCount == 0) _updateWake.Release();
    }

    private async Task WaitForNextLookAsync(TimeSpan pause)
    {
        var until = Environment.TickCount64 + (long)pause.TotalMilliseconds;
        while (until - Environment.TickCount64 is > 0 and var left)
        {
            var woken = await _updateWake.WaitAsync(TimeSpan.FromMilliseconds(left), _updatesClosed.Token).ConfigureAwait(true);
            if (woken && UpdateSchedule.IsDue(SinceUpdateAnswer)) return;
        }
    }

    private TimeSpan? SinceUpdateAnswer
        => _updateAnsweredAt is { } at ? TimeSpan.FromMilliseconds(Environment.TickCount64 - at) : null;

    /// <summary>A look clears the last problem away, which must not happen under somebody reading it.</summary>
    private bool IsReadingUpdateProblem => _updateStage == UpdateStage.Failed && IsUpdatePromptVisible;

    private bool IsDismissed => _update is not null && _service.Settings.DismissedUpdate == _update.Version.ToString();

    /// <summary>Asks once, when there is somebody to ask.</summary>
    private void OfferUpdate()
    {
        if (_updateStage == UpdateStage.Available && !IsDismissed && IsPresentationActive && !IsWelcomeVisible) OpenUpdatePrompt(true);
    }

    /// <returns>False when the answer could not be had.</returns>
    private async Task<bool> CheckForUpdateAsync()
    {
        if (IsUpdateBusy || _updateStage == UpdateStage.Ready) return true;
        if (_runningVersion is not { Revision: > 0 })
        {
            UpdateCheckLine = "Bu kopya elle derlenmiş, bu yüzden kendini güncellemez.";
            return true;
        }

        UpdateCheckLine = "Kontrol ediliyor…";
        try
        {
            var latest = await _updates.Value.LatestAsync(_updatesClosed.Token).ConfigureAwait(true);
            _updateAnsweredAt = Environment.TickCount64;
            if (IsUpdateBusy || _updateStage == UpdateStage.Ready) return true;

            // Whatever went wrong before went wrong with the last attempt. Left standing, it
            // took the place of what the new version brings.
            _updateProblem = string.Empty;
            if (latest.Version != _update?.Version) ForgetSetup();

            if (latest.IsNewerThan(_runningVersion))
            {
                _update = latest;
                SetUpdateStage(UpdateStage.Available);
                UpdateCheckLine = $"Yeni sürüm var: {latest.Version}";
                AppLog.Info($"Yeni sürüm bulundu: {latest.Version}.");
            }
            else
            {
                SetUpdateStage(UpdateStage.None);
                UpdateCheckLine = $"En güncel sürümü kullanıyorsun. Son kontrol: {DateTime.Now:HH:mm}";
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Info($"Güncelleme denetlenemedi: {ex.Message}");
            UpdateCheckLine = "Şu anda kontrol edilemedi. İnternet bağlantını kontrol edip yeniden dene.";
            return false;
        }
    }

    private async Task AcceptUpdateAsync()
    {
        if (_update is not { } update || IsUpdateBusy) return;

        if (InstallUpdate is not { } install)
        {
            Process.Start(new ProcessStartInfo(AppUpdate.DownloadPage.AbsoluteUri) { UseShellExecute = true });
            OpenUpdatePrompt(false);
            return;
        }

        _updateProblem = string.Empty;
        try
        {
            if (_updateSetup is null || !File.Exists(_updateSetup))
            {
                if (!await DownloadUpdateAsync(update).ConfigureAwait(true)) return;

                // Nobody is looking any more: closing the app under them now would be a
                // surprise, however much they asked for it ten minutes ago.
                if (!IsUpdatePromptVisible || !IsPresentationActive)
                {
                    SetUpdateStage(UpdateStage.Ready);
                    OpenUpdatePrompt(true);
                    if (!IsPresentationActive) UpdateNotice?.Invoke("Güncelleme hazır", "Kurmak için buraya tıkla.");
                    return;
                }
            }

            SetUpdateStage(UpdateStage.Installing);
            switch (await install(_updateSetup!, update).ConfigureAwait(true))
            {
                case UpdateStart.Started:
                    return;

                case UpdateStart.Refused:
                    _updateProblem = "Windows izni verilmediği için kurulmadı. “Kur”a basıp çıkan pencerede “Evet”i seç.";
                    SetUpdateStage(UpdateStage.Ready);
                    return;

                case UpdateStart.Damaged:
                    throw new InvalidDataException("UPDATE_DAMAGED");

                default:
                    _updateProblem = SetupNotStarted;
                    SetUpdateStage(UpdateStage.Failed);
                    return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Güncelleme tamamlanamadı", ex);
            _updateProblem = _updateSetup is null || ex is InvalidDataException ? UpdateClient.Describe(ex) : SetupNotStarted;
            ForgetSetup();
            SetUpdateStage(UpdateStage.Failed);
        }
    }

    /// <returns>False when the user stopped it.</returns>
    private async Task<bool> DownloadUpdateAsync(AppUpdate update)
    {
        using var download = CancellationTokenSource.CreateLinkedTokenSource(_updatesClosed.Token);
        _updateDownload = download;
        ReportUpdateProgress(0);
        SetUpdateStage(UpdateStage.Downloading);
        try
        {
            // A report that was already on its way when the user stopped has nothing to say.
            var progress = new Progress<double>(value =>
            {
                if (IsUpdateDownloading) ReportUpdateProgress(value);
            });
            _updateSetup = await _updates.Value.DownloadAsync(update, progress, download.Token).ConfigureAwait(true);
            return true;
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            SetUpdateStage(UpdateStage.Available);
            return false;
        }
        finally
        {
            _updateDownload = null;
        }
    }

    private void ForgetSetup()
    {
        if (_updateSetup is { } setup) UpdateClient.Remove(Path.GetDirectoryName(setup)!);
        _updateSetup = null;
    }

    private void PostponeUpdate()
    {
        OpenUpdatePrompt(false);
        if (_update is null || IsDismissed) return;
        _service.Settings.DismissedUpdate = _update.Version.ToString();
        _service.SaveSettings();
    }

    private void OpenUpdatePrompt(bool open)
    {
        _isUpdatePromptOpen = open;
        Raise(nameof(IsUpdatePromptVisible));
    }

    private void ReportUpdateProgress(double value)
    {
        _updateProgress = value;
        Raise(nameof(UpdateProgress));
        Raise(nameof(UpdateProgressText));
        Raise(nameof(UpdatePercentText));
        Raise(nameof(UpdateButtonCaption));
    }

    private void SetUpdateStage(UpdateStage stage)
    {
        _updateStage = stage;
        Raise(nameof(CurrentUpdateStage));
        Raise(nameof(HasUpdateProblem));
        Raise(nameof(HasUpdate));
        Raise(nameof(IsUpdatePromptVisible));
        Raise(nameof(IsUpdateDownloading));
        Raise(nameof(IsUpdateInstalling));
        Raise(nameof(IsUpdateAsking));
        Raise(nameof(ShowsUpdateNotes));
        Raise(nameof(UpdateNotes));
        Raise(nameof(UpdateHeading));
        Raise(nameof(UpdateNewVersion));
        Raise(nameof(UpdateOldVersion));
        Raise(nameof(UpdateMessage));
        Raise(nameof(UpdateAction));
        Raise(nameof(UpdateButtonCaption));
        Raise(nameof(UpdateProgressText));
    }

    /// <summary>Puts a stage on screen for the layout self-test. Nothing is fetched.</summary>
    internal void PreviewUpdate(UpdateStage stage, AppUpdate? update = null, double progress = 0)
    {
        _runningVersion = new Version(1, 1, 0, 178);
        _update = update;
        _updateProblem = stage == UpdateStage.Failed ? UpdateClient.Describe(new IOException()) : string.Empty;
        InstallUpdate = (_, _) => Task.FromResult(UpdateStart.Refused);
        ReportUpdateProgress(progress);
        SetUpdateStage(stage);
        OpenUpdatePrompt(stage != UpdateStage.None);
    }

    private void StopUpdates()
    {
        _updatesClosed.Cancel();
        if (_updates.IsValueCreated) _updates.Value.Dispose();
    }

    private static string Megabytes(long bytes)
        => Math.Max(bytes / (1024d * 1024d), 0).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
}

using DpiBypass.App.Infrastructure;
using DpiBypass.Core;
using DpiBypass.Core.Logging;
using DpiBypass.Core.Network;

namespace DpiBypass.App.ViewModels;

/// <summary>The one Windows setting that keeps downloads slow, and the button that fixes it.</summary>
public sealed partial class MainViewModel
{
    private ReceiveWindowState _receiveWindow;
    private bool _speedNoticeVisible;
    private string _speedNotice = string.Empty;

    public AsyncRelayCommand RepairSpeedCommand { get; private set; } = null!;

    public RelayCommand KeepSpeedCommand { get; private set; } = null!;

    /// <summary>On the first page, until it is fixed or the user says to leave it.</summary>
    public bool IsSpeedNoticeVisible
    {
        get => _speedNoticeVisible;
        private set => Set(ref _speedNoticeVisible, value);
    }

    public string SpeedNotice
    {
        get => _speedNotice;
        private set => Set(ref _speedNotice, value);
    }

    /// <summary>True while there is something to fix, and false once it is only a confirmation.</summary>
    public bool CanRepairSpeed => _receiveWindow == ReceiveWindowState.Limited;

    /// <summary>What to call the button that closes the notice without changing anything.</summary>
    public string KeepSpeedLabel => CanRepairSpeed ? "Böyle kalsın" : "Tamam";

    private void InitialiseSpeed(bool integrationEnabled)
    {
        RepairSpeedCommand = new AsyncRelayCommand(RepairSpeedAsync, () => CanRepairSpeed);
        KeepSpeedCommand = new RelayCommand(() =>
        {
            IsSpeedNoticeVisible = false;
            if (CanRepairSpeed && !_service.Settings.KeepReceiveWindowLimit)
            {
                _service.Settings.KeepReceiveWindowLimit = true;
                _service.SaveSettings();
            }
        });

        if (integrationEnabled && !_service.Settings.KeepReceiveWindowLimit)
        {
            _ = CheckSpeedAsync();
        }
    }

    private async Task CheckSpeedAsync()
    {
        try
        {
            // Well after the window is up: nobody waits for this answer.
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(true);
            ShowReceiveWindow(await Task.Run(() => WindowsReceiveWindow.Read(AppLog.InfoSink)).ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            AppLog.Error("Windows hız ayarı okunamadı", ex);
        }
    }

    internal void ShowReceiveWindow(ReceiveWindowState state)
    {
        _receiveWindow = state;
        if (state == ReceiveWindowState.Limited)
        {
            SpeedNotice = "Windows'un bir ayarı indirmelerini yavaşlatıyor. Bunu genelde \"internet hızlandırma\" "
                + "programları değiştirir. Windows'un kendi ayarına döndürmek ister misin?";
            IsSpeedNoticeVisible = true;
        }

        Raise(nameof(CanRepairSpeed));
        Raise(nameof(KeepSpeedLabel));
        RepairSpeedCommand.RaiseCanExecuteChanged();
    }

    private async Task RepairSpeedAsync()
    {
        try
        {
            var state = await _service.RepairReceiveWindowAsync().ConfigureAwait(true);
            ShowReceiveWindow(state);
            SpeedNotice = state == ReceiveWindowState.Normal
                ? "Düzeltildi. Yeni başlayan indirmeler artık hattının tamamını kullanabilir."
                : "Ayar değiştirilemedi. Başka bir program ya da bilgisayarı yöneten kurum engelliyor olabilir.";
        }
        catch (Exception ex)
        {
            AppLog.Error("Windows hız ayarı düzeltilemedi", ex);
            SpeedNotice = $"Ayar değiştirilemedi: {UserMessages.For(ex)}";
        }
    }
}

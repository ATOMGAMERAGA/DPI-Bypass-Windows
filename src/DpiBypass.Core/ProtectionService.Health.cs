using DpiBypass.Core.Apps;
using DpiBypass.Core.Config;
using DpiBypass.Core.Diagnostics;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Logging;
using DpiBypass.Core.MobileHotspot;
using DpiBypass.Core.Network;
using DpiBypass.Core.Startup;
using DpiBypass.Core.Vodafone;

namespace DpiBypass.Core;

/// <content>What keeps protection up: the periodic re-check and the watchdog.</content>
public sealed partial class ProtectionService
{
    /// <summary>How often the recheck setting is looked at. Not how often the site is.</summary>
    private static readonly TimeSpan RecheckPoll = TimeSpan.FromMinutes(1);

    /// <summary>Whether the periodic check is due, by the setting as it is now.</summary>
    internal static bool RecheckIsDue(int intervalSeconds, TimeSpan sinceLast)
        => intervalSeconds > 0 && sinceLast >= TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 60, 21600));

    /// <summary>
    /// Re-verifies the chosen recipe on a timer, so an operator changing its rules
    /// while the machine sits idle is noticed rather than waited out.
    /// </summary>
    private async Task RecheckLoopAsync(CancellationToken cancellationToken)
    {
        var last = Environment.TickCount64;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Poll the setting on a fixed cadence so a change takes effect without
                // a restart, rather than sleeping for the old interval first.
                await Task.Delay(RecheckPoll, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // The delay may wake a few milliseconds early; that must not cost a whole poll.
            var waited = TimeSpan.FromMilliseconds(Environment.TickCount64 - last + 500);
            if (!RecheckIsDue(Settings.RecheckIntervalSeconds, waited)
                || State is not (ProtectionState.Running or ProtectionState.Degraded))
            {
                continue;
            }

            last = Environment.TickCount64;
            await RecheckAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Looks whether the site still opens, and for another method when it does not. Never throws.</summary>
    private async Task RecheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            var probe = await VerifyAsync(cancellationToken).ConfigureAwait(false);

            // Offline is not this network's filter: there is no network. The health loop is
            // already waiting for one.
            if (probe.Success || Internet != InternetState.Online)
            {
                return;
            }

            AppLog.Warning($"Düzenli denetim başarısız ({DescribeOutcome(probe.Outcome)}); yöntem yeniden aranıyor.");
            await TuneAsync(StrategyWorkKind.Automatic, "düzenli denetim başarısız", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (OperationCanceledException)
        {
            // Superseded, not shut down: the user pressed re-tune, or the machine moved
            // networks, while this pass was waiting its turn.
            AppLog.Info("Düzenli denetim, daha yeni bir ayarlama işi tarafından devralındı.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Düzenli denetim hatası", ex);
        }
    }

    private bool _encryptedDnsWasUnreachable;

    /// <summary>
    /// Says so when the encrypted name servers stop or start answering, and looks again
    /// whether sites open: the names now come from somewhere else.
    /// </summary>
    private void NoteEncryptedDns(CancellationToken cancellationToken)
    {
        if (_resolver is not { } resolver || resolver.IsUnreachable == _encryptedDnsWasUnreachable)
        {
            return;
        }

        _encryptedDnsWasUnreachable = resolver.IsUnreachable;
        if (_encryptedDnsWasUnreachable)
        {
            AppLog.Warning("Şifreli DNS sunucularının hiçbirine ulaşılamıyor; internet kesilmesin diye ağın kendi DNS sunucusu kullanılıyor.");
        }
        else
        {
            AppLog.Info("Şifreli DNS sunucularına yeniden ulaşılıyor.");
        }

        _ = _background.Track(Task.Run(() => RecheckAsync(cancellationToken), CancellationToken.None));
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
        NoteEncryptedDns(cancellationToken);
        await RestartDnsProxyIfNeededAsync(now, cancellationToken).ConfigureAwait(false);
        await RetryDnsRestoreIfNeededAsync(now, cancellationToken).ConfigureAwait(false);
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

        if (StoreEdition.IsCurrent)
        {
            await RestartDnsDivertIfNeededAsync(now, cancellationToken).ConfigureAwait(false);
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
    /// The same for a Store copy. A filter that ended has let the questions through to the
    /// network's own server, so nothing is broken meanwhile; they are only not encrypted.
    /// </summary>
    private async Task RestartDnsDivertIfNeededAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_dnsDivert is { IsRunning: true })
        {
            _dnsProxyRecovery.NoteHealthy(now);
            return;
        }

        if (!_dnsProxyRecovery.ShouldAttempt(now))
        {
            return;
        }

        AppLog.Warning("Şifreli DNS süzgeci kapandı; yeniden açılıyor.");
        try
        {
            await ConfigureStoreDnsAsync(Settings.DnsMode, cancellationToken).ConfigureAwait(false);
            _dnsProxyRecovery.RecordAttempt(now, true);
        }
        catch (WinDivertException exception)
        {
            _dnsProxyRecovery.RecordAttempt(now, false);
            AppLog.Error("Şifreli DNS süzgeci açılamadı", exception);
        }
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
            SetState(State, "Şifreli DNS kapandı · adlar ağın kendi sunucularında aranıyor");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A stop is under way, and putting DNS back is part of it.
        }
        catch (Exception ex)
        {
            DnsRestorePending = ex.Message;
            AppLog.Error("DNS ayarları geri yüklenemedi", ex);
        }
    }

    /// <summary>
    /// Tries the hand-back again when it failed the first time.
    /// </summary>
    /// <remarks>
    /// With the listener gone and the adapters still pointing at it, nothing on the
    /// machine resolves a name. Trying once and leaving it there meant no internet until
    /// the user thought of switching the protection off.
    /// </remarks>
    internal async Task RetryDnsRestoreIfNeededAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (DnsRestorePending is null || _dnsProxy is not null || !_dnsProxyRecovery.ShouldAttempt(now))
        {
            return;
        }

        await FallBackToSystemDnsAsync(cancellationToken).ConfigureAwait(false);
        _dnsProxyRecovery.RecordAttempt(now, DnsRestorePending is null);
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
}

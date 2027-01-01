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

/// <content>Phone hotspots: the diagnostics, the Vodafone mode and network changes.</content>
public sealed partial class ProtectionService
{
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
                LastHotspotFailure = UserMessages.For(ex);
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
                LastVodafoneFailure = UserMessages.For(ex);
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
        if (StoreEdition.IsCurrent)
        {
            // No name server was written, so only the remembered answers can be wrong now.
            _dnsProxy?.ClearCache();
            _ = Task.Run(async () =>
            {
                try { await DnsConfigurator.FlushCacheAsync().ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Error("Vodafone DNS önbelleği yenilenemedi", ex); }
            });
            return;
        }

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
}

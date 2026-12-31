using System.Diagnostics;
using DpiBypass.Core;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Ipc;
using DpiBypass.Core.Logging;
using DpiBypass.Core.Startup;

namespace DpiBypass.App;

/// <summary>The elevated path has no window/tray/browser and owns the existing service.</summary>
internal static class EngineHelper
{
    public const string Switch = "--engine-helper";
    public static async Task<int> RunMaintenanceAsync(string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var child = await Task.Run(() => Process.Start(info)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("MAINTENANCE_START_FAILED");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        return child.ExitCode;
    }
    public static async Task<ProtectionRpcClient> LaunchAsync(CancellationToken token)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("APP_PATH_UNAVAILABLE");
        using var owner = Process.GetCurrentProcess();
        var start = owner.StartTime.ToUniversalTime().Ticks;
        return await TryLaunchWithoutPromptAsync(executable, start, token).ConfigureAwait(false)
            ?? await LaunchWithPromptAsync(executable, start, token).ConfigureAwait(false);
    }

    private static string NewPipeName() => "DpiBypass.Engine." + Guid.NewGuid().ToString("N");

    private static string HelperArguments(string pipeName, long start)
        => $"{Switch} {pipeName} {Environment.ProcessId} {start}";

    /// <summary>
    /// Starts the engine on the permission the user gave earlier. Null means there is no
    /// such permission, or it no longer works, and the user has to be asked.
    /// </summary>
    private static async Task<ProtectionRpcClient?> TryLaunchWithoutPromptAsync(string executable, long start, CancellationToken token)
    {
        // A Store copy registers no task, so there is nothing to start it with.
        if (StoreEdition.IsCurrent) return null;

        var pipeName = NewPipeName();
        var task = new EngineTask(executable, AppLog.InfoSink);
        // COM and the scheduler service: never on the thread that draws the window.
        if (!await Task.Run(() => task.TryRun(HelperArguments(pipeName, start)), token).ConfigureAwait(false)) return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(SilentStartBudget);
        try
        {
            while (true)
            {
                if (await ProtectionRpcClient.TryDiscoverAsync(pipeName, executable, deadline.Token).ConfigureAwait(false) is { } client)
                {
                    AppLog.Info("Koruma motoru kayıtlı izinle başlatıldı; onay istenmedi.");
                    return client;
                }

                await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (UnauthorizedAccessException) { }

        // A late engine started by the task still belongs to this window, holds the engine
        // lock, and leaves with it; the one started with a prompt would only wait for it.
        // It is given long enough above that reaching this line means it is not coming.
        AppLog.Error("Motor kayıtlı izinle yanıt vermedi; izin yeniden istenecek.");
        return null;
    }

    /// <summary>
    /// How long a start through the task may take before the user is asked instead.
    /// </summary>
    /// <remarks>
    /// Generous because it is spent on a machine that is still logging on. It covers the
    /// thirty seconds a previous engine may take to let go of its lock.
    /// </remarks>
    private static readonly TimeSpan SilentStartBudget = TimeSpan.FromSeconds(45);

    private static async Task<ProtectionRpcClient> LaunchWithPromptAsync(string executable, long start, CancellationToken token)
    {
        var pipeName = NewPipeName();
        // UAC belongs to the driver adapter, after the GUI can draw. It never elevates the GUI.
        Process helper;
        try
        {
            helper = await Task.Run(() => Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
                Arguments = HelperArguments(pipeName, start),
            }), token).ConfigureAwait(false) ?? throw new InvalidOperationException("HELPER_START_FAILED");
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("PERMISSION_DECLINED", exception);
        }

        var client = new ProtectionRpcClient(pipeName, new(helper.Id, executable));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                if (helper.HasExited) throw new InvalidOperationException("HELPER_START_FAILED");
                try
                {
                    var response = await client.SendAsync(new() { Id = Guid.NewGuid().ToString("N"), Method = "__snapshot" }, deadline.Token).ConfigureAwait(false);
                    if (response.Ok) return client;
                }
                catch (TimeoutException) { }
                catch (System.IO.IOException) { }
                await Task.Delay(200, deadline.Token).ConfigureAwait(false);
            }
            throw new TimeoutException("HELPER_START_TIMEOUT");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("HELPER_START_TIMEOUT"); }
        finally { helper.Dispose(); }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (!Elevation.IsElevated || args.Length != 4 || args[0] != Switch || !ProtectionProtocol.ValidPipeName(args[1])
            || !int.TryParse(args[2], out var pid) || !long.TryParse(args[3], out var started)) return 2;
        var executable = Environment.ProcessPath!;
        var peer = new ProtectionPeer(pid, executable);
        using var owner = Process.GetProcessById(pid);
        if (owner.StartTime.ToUniversalTime().Ticks != started || !ProtectionPipeServer.ValidateOwner(peer)) return 2;
        // The former GUI held a machine-wide instance lock. Its privileged owner
        // needs its own OS-held lock so takeover cannot overlap a dying engine.
        using var engineOwner = await AcquireOwnerAsync(owner).ConfigureAwait(false);
        // The user has just said yes, or said so before; either way this is the one moment
        // with the rights to write that down, so the next logon does not have to ask.
        if (!StoreEdition.IsCurrent) _ = Task.Run(() =>
        {
            new EngineTask(executable, AppLog.InfoSink).TryRegister();
            DnsRecoveryTask.TryRegister(executable, AppLog.InfoSink);
            AutoStartManager.LetOwnerManage(AppLog.InfoSink);
        });
        // Declared first, so it runs once the service has let go of every handle.
        await using var driver = new DriverUnload();
        await using var service = new ProtectionService();
        if (!service.Settings.StartEngineOnLaunch)
        {
            var recovery = new DnsConfigurator(AppPaths.StateDirectory, AppLog.InfoSink);
            // Turning protection on tries again and says so if it cannot; without the
            // engine there would be nobody left to try.
            try { if (recovery.HasPendingRestore) await recovery.RestoreAsync().ConfigureAwait(false); }
            catch (Exception exception) { AppLog.Warning($"Önceki oturumdan kalan DNS ayarı geri alınamadı: {exception.Message}"); }
        }
        using var dispatcher = new ProtectionBrokerDispatcher(service);
        var watchdogStarted = false;
        await using var pipe = new ProtectionPipeServer(args[1], peer, async (request, token) =>
        {
            if (request.Method == nameof(IProtectionController.StartAsync)
                && service.Settings.DnsMode != DnsMode.SystemDefault && !watchdogStarted && !StoreEdition.IsCurrent)
            {
                if (!CommandLineTasks.TryStartDnsWatchdog()) return new ProtectionResponse { Error = "DNS_RECOVERY_UNAVAILABLE" };
                watchdogStarted = true;
            }
            return await dispatcher.HandleAsync(request, token).ConfigureAwait(false);
        });
        pipe.Start();
        // No reconnect can inherit a dead GUI's lease. On death, stop calls are
        // cancelled, then disposing this sole owner closes driver/DNS/NIC resources.
        await owner.WaitForExitAsync().ConfigureAwait(false);
        return 0;
    }

    private sealed class DriverUnload : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await StoreDriver.StopAsync(AppLog.InfoSink).ConfigureAwait(false);
    }

    private static async Task<System.IO.FileStream> AcquireOwnerAsync(Process owner)
    {
        var limit = Stopwatch.StartNew();
        while (limit.Elapsed < TimeSpan.FromSeconds(30) && !owner.HasExited)
        {
            try
            {
                return new System.IO.FileStream(DnsRecoveryTask.EngineLock,
                    System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None);
            }
            catch (System.IO.IOException) { await Task.Delay(100).ConfigureAwait(false); }
        }
        throw new InvalidOperationException("ENGINE_ALREADY_OWNED");
    }
}

using DpiBypass.Core.Interop;
using Microsoft.Win32;

namespace DpiBypass.Core.Startup;

/// <summary>Unloads the driver when a Store copy closes.</summary>
/// <remarks>
/// WinDivert stays loaded until Windows restarts, and Setup's uninstaller is what stops it.
/// A Store copy has no uninstaller, so it stops the driver itself each time it closes.
/// </remarks>
public static class StoreDriver
{
    private const string Service = "WinDivert";
    private const string EventSource = $@"SYSTEM\CurrentControlSet\Services\EventLog\System\{Service}";

    public static async Task StopAsync(Action<string>? log = null)
    {
        if (!StoreEdition.IsCurrent) return;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Service}");
            if (!IsOurs(key?.GetValue("ImagePath") as string, AppContext.BaseDirectory)) return;
            var stopped = await ProcessRunner.RunAsync("sc.exe", ["stop", Service], TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await ProcessRunner.RunAsync("sc.exe", ["delete", Service], TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            // The library also names itself to the event log, and that would outlive the folder.
            Registry.LocalMachine.DeleteSubKeyTree(EventSource, throwOnMissingSubKey: false);
            log?.Invoke($"Sürücü durduruldu ({stopped.ExitCode}).");
        }
        catch (Exception exception)
        {
            log?.Invoke($"Sürücü durdurulamadı: {exception.Message}");
        }
    }

    /// <summary>Another program may have loaded its own copy; that one is not ours to stop.</summary>
    internal static bool IsOurs(string? imagePath, string folder)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return false;
        var path = imagePath.Trim().Trim('"');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
        return path.StartsWith(folder.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
    }
}

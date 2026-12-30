using System.Runtime.InteropServices;
using DpiBypass.Core.Interop;

namespace DpiBypass.Core.Network;

/// <summary>Whether Windows lets a download use the whole line.</summary>
public enum ReceiveWindowState
{
    /// <summary>It could not be read. Nothing is claimed and nothing is offered.</summary>
    Unknown = 0,

    Normal = 1,

    /// <summary>Held small, which caps every single download however fast the line is.</summary>
    Limited = 2,

    /// <summary>Held small by the organisation this computer belongs to. Theirs to change.</summary>
    Managed = 3,
}

/// <summary>
/// Finds and undoes the Windows settings that slow downloads down on a fast line.
/// </summary>
/// <remarks>
/// A sender may only have as much on its way as the receiver said it has room for. Windows
/// grows that room with the speed and distance of each connection, and "optimiser" scripts
/// like to turn the growing off, as advice from the Windows Vista days had it. What is left
/// is 64 KB: over the 50 ms to a distant server that is 10 Mbit/s for a download, on any
/// line. The same scripts switch off how receiving is spread over the processor. Putting
/// back what Windows ships with is the whole repair.
/// </remarks>
public static class WindowsReceiveWindow
{
    /// <summary>
    /// Reads the setting. Needs no rights, and no PowerShell either: starting one costs more
    /// than everything else the app does while it opens.
    /// </summary>
    public static ReceiveWindowState Read(Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()
            || Type.GetTypeFromProgID("WbemScripting.SWbemLocator") is not { } type)
        {
            return ReceiveWindowState.Unknown;
        }

        object? locator = null;
        try
        {
            locator = Activator.CreateInstance(type);
            dynamic services = ((dynamic)locator!).ConnectServer(".", @"root\StandardCimv2");
            var offload = ReadOffload(services);
            foreach (var setting in services.ExecQuery(
                "SELECT AutoTuningLevelLocal, AutoTuningLevelEffective FROM MSFT_NetTCPSetting WHERE SettingName = 'Internet'"))
            {
                // By name and not as setting.AutoTuningLevelLocal: that works once per
                // process. The runtime remembers the number a property had on the first
                // object, and every one of these objects hands out its own.
                return Judge(
                    Convert.ToInt32((object?)setting.Properties_.Item("AutoTuningLevelLocal").Value ?? -1),
                    Convert.ToInt32((object?)setting.Properties_.Item("AutoTuningLevelEffective").Value ?? 0),
                    offload);
            }
        }
        catch (Exception ex)
        {
            // Management instrumentation is switched off or broken on this machine.
            log?.Invoke($"Windows'un indirme penceresi ayarı okunamadı: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            if (locator is not null)
            {
                Marshal.FinalReleaseComObject(locator);
            }
        }

        return ReceiveWindowState.Unknown;
    }

    /// <summary>
    /// False when receiving was cut back for every card: without the first of these one
    /// processor core takes in the whole line, without the second it does so packet by packet.
    /// </summary>
    private static bool ReadOffload(dynamic services)
    {
        foreach (var setting in services.ExecQuery("SELECT ReceiveSideScaling, ReceiveSegmentCoalescing FROM MSFT_NetOffloadGlobalSetting"))
        {
            return Convert.ToInt32((object?)setting.Properties_.Item("ReceiveSideScaling").Value ?? 1) != 0
                && Convert.ToInt32((object?)setting.Properties_.Item("ReceiveSegmentCoalescing").Value ?? 1) != 0;
        }

        return true;
    }

    /// <summary>Puts the setting back to the one Windows ships with. Needs administrator rights.</summary>
    public static async Task<ReceiveWindowState> RepairAsync(Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var before = await Task.Run(() => Read(log), cancellationToken).ConfigureAwait(false);
        if (before != ReceiveWindowState.Limited)
        {
            return before;
        }

        var results = new List<int>();
        foreach (var setting in new[] { "autotuninglevel=normal", "rss=enabled", "rsc=enabled" })
        {
            // One at a time: a refused one must not keep the others from being put back.
            var result = await ProcessRunner.RunAsync(
                "netsh.exe",
                ["interface", "tcp", "set", "global", setting],
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            results.Add(result.ExitCode);
        }

        // What netsh prints is translated and what it returns is not reliable, so the
        // setting itself is the answer.
        var after = await Task.Run(() => Read(log), cancellationToken).ConfigureAwait(false);
        log?.Invoke(after == ReceiveWindowState.Normal
            ? "Windows'un indirme penceresi sınırı kaldırıldı."
            : $"Windows'un indirme penceresi sınırı kaldırılamadı (netsh {string.Join('/', results)}).");
        return after;
    }

    /// <param name="level">Disabled, highly restricted, restricted, normal, experimental: 0 to 4.</param>
    /// <param name="source">1 when a group policy decides and the local setting is ignored.</param>
    /// <param name="offload">False when a global receive setting is switched off.</param>
    internal static ReceiveWindowState Judge(int level, int source, bool offload = true) => level switch
    {
        < 0 or > 4 => ReceiveWindowState.Unknown,
        >= 3 when !offload => ReceiveWindowState.Limited,
        >= 3 => ReceiveWindowState.Normal,
        _ => source == 1 ? ReceiveWindowState.Managed : ReceiveWindowState.Limited,
    };
}

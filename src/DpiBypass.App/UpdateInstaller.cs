using System.Diagnostics;
using System.IO;
using DpiBypass.Core.Updates;

namespace DpiBypass.App;

public enum UpdateStart
{
    /// <summary>Setup is running and waits for this app to close.</summary>
    Started,

    /// <summary>The user said no to Windows' question. Nothing has changed.</summary>
    Refused,

    /// <summary>The setup is not the file that was checked.</summary>
    Damaged,

    Failed,
}

/// <summary>Hands a checked setup to the small program that stays while this one is replaced.</summary>
internal static class UpdateInstaller
{
    private const string UpdaterName = "DpiBypass.Updater.exe";

    private static string Updater => Path.Combine(AppContext.BaseDirectory, UpdaterName);

    /// <summary>
    /// Whether this copy came from Setup. A portable one has nothing for Setup to update:
    /// it would end up as a second copy next to this one.
    /// </summary>
    public static bool IsAvailable
        => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")) && File.Exists(Updater);

    public static async Task<UpdateStart> StartAsync(string setup, AppUpdate update, bool resume, bool light, bool still)
    {
        // Out of the program folder, which Setup is about to replace.
        var folder = Path.GetDirectoryName(setup)!;
        var updater = Path.Combine(folder, UpdaterName);
        File.Copy(Updater, updater, overwrite: true);

        var start = new ProcessStartInfo(updater)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            WorkingDirectory = folder,
        };
        foreach (var argument in new[]
        {
            "--setup", setup, "--sha256", update.Sha256, "--app", Environment.ProcessPath!, "--version", update.Version.ToString(),
        })
        {
            start.ArgumentList.Add(argument);
        }

        if (resume) start.ArgumentList.Add("--resume");
        if (light) start.ArgumentList.Add("--light");
        if (still) start.ArgumentList.Add("--still");

        using var process = Process.Start(start) ?? throw new InvalidOperationException("UPDATER_START_FAILED");
        if (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) == "started") return UpdateStart.Started;

        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode switch
        {
            3 => UpdateStart.Refused,
            4 => UpdateStart.Damaged,
            _ => UpdateStart.Failed,
        };
    }
}

using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DpiBypass.Core;
using DpiBypass.Core.Logging;

namespace DpiBypass.App;

/// <summary>
/// Decides what this launch is before anything of the window is loaded.
/// </summary>
/// <remarks>
/// The same executable is the window, the elevated engine and the installer's
/// housekeeping. Only the first of those draws anything, and WPF is by far the largest
/// thing in it: an engine that never loads it is smaller by the whole of that and starts
/// sooner. So nothing in this class may mention a WPF type outside
/// <see cref="RunWindow"/>, which is why that method must not be inlined.
/// </remarks>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        PinWorkingDirectory();

        if (args.Length > 0 && args[0] == EngineHelper.Switch) return RunEngine(args);

        // The installer, the uninstaller and the command line share this executable.
        if (CommandLineTasks.IsHeadlessVerb(args)) return RunHeadless(args);

        return RunWindow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWindow()
    {
        var app = new App();
        app.InitializeComponent();
        try
        {
            return app.Run();
        }
        finally
        {
            // A launch that ends early - handed to another copy, or to the user's own
            // session - is the one whose reason matters, and the file writer batches.
            AppLog.Shutdown();
        }
    }

    private static int RunEngine(string[] args)
    {
        Begin(args);

        // At logoff Windows ends processes in descending order of this level, and without
        // a window nobody tells this one. Below the default, so the window gets to ask for
        // an orderly stop - DNS put back, driver closed - while there is still an engine.
        _ = SetProcessShutdownParameters(0x200, 0);

        try
        {
            // On the thread pool: nothing here pumps messages, and COM objects made on
            // this apartment would need somebody to.
            return Task.Run(() => EngineHelper.RunAsync(args)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppLog.Error("Ayrıcalıklı motor başlatılamadı veya kapatıldı.", ex);
            return 1;
        }
        finally
        {
            AppLog.Shutdown();
        }
    }

    private static int RunHeadless(string[] args)
    {
        Begin(args);

        // Before anything that could stop and wait. Setup starts its housekeeping
        // hidden and then waits for it to exit, so on that path this process may
        // never put up a dialog and may never run without a deadline.
        CommandLineTasks.BeginUnattended(args);
        try
        {
            Task.Run(() => CommandLineTasks.TryRunAsync(args)).GetAwaiter().GetResult();
            return Environment.ExitCode;
        }
        catch (Exception ex)
        {
            AppLog.Error("Komut çalıştırılamadı", ex);
            return 1;
        }
        finally
        {
            AppLog.Shutdown();
        }
    }

    private static void Begin(string[] args)
    {
        AppPaths.MigrateLegacyState();
        AppLog.Initialise();
        AppLog.Info($"{AppPaths.ProductName} {typeof(Program).Assembly.GetName().Version?.ToString(4) ?? "-"} · "
            + $"pencere açmadan çalışıyor · {args[0]}");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            AppLog.Error($"Beklenmeyen hata: {e.ExceptionObject}");
            AppLog.Shutdown();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("Gözlenmeyen görev hatası", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>
    /// Moves the process off whatever directory it was launched from, onto its own.
    /// </summary>
    /// <remarks>
    /// A process inherits the current directory of whoever started it, and the things
    /// that start this one are not careful with it: the installer runs the app from a
    /// temporary folder it deletes as it exits, and the one line installer runs it
    /// from a shell whose directory may not even exist by then. A current directory
    /// that has been deleted is not a harmless detail on Windows - every
    /// <c>CreateProcess</c> made from it fails with "the system cannot find the path
    /// specified", so registering the logon task and configuring DNS both report a
    /// path error that has nothing to do with either. It is also where the loader
    /// looks first for a DLL or an executable named without a path, which is a
    /// planting risk in a process running as administrator. The install folder cannot
    /// be deleted while the running executable is in it, so it is always a valid
    /// answer.
    /// </remarks>
    private static void PinWorkingDirectory()
    {
        try
        {
            var install = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(install) && Directory.Exists(install))
            {
                Directory.SetCurrentDirectory(install);
            }
        }
        catch (Exception)
        {
            // Nothing here is fatal; the helpers all resolve absolute paths anyway.
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessShutdownParameters(uint level, uint flags);
}

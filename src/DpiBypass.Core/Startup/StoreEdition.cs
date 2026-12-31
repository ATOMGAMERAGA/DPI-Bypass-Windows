namespace DpiBypass.Core.Startup;

/// <summary>Whether this copy came in the Microsoft Store's package rather than from Setup.</summary>
/// <remarks>
/// <para>
/// A package is removed by Windows, not by the app: every process is ended and the folder
/// goes, and nothing of ours runs to put anything back. So a Store copy leaves nothing that
/// would need putting back. It changes no name server, hosts file or network card, and
/// registers no scheduled task; all it does lives in the driver handles of its own process
/// and ends with them.
/// </para>
/// <para>
/// Told by the manifest beside the executable. Asking Windows for the package's name would
/// answer for the process, and the engine is started elevated, where that may be missing.
/// </para>
/// </remarks>
public static class StoreEdition
{
    private static readonly Lazy<bool> Found = new(() => File.Exists(Path.Combine(AppContext.BaseDirectory, "AppxManifest.xml")));

    /// <summary>For the tests, which run from an ordinary folder.</summary>
    internal static bool? Pretend { get; set; }

    public static bool IsCurrent => Pretend ?? Found.Value;

    /// <summary>Where Windows keeps the switch that starts a Store app at logon.</summary>
    public const string StartupSettings = "ms-settings:startupapps";
}

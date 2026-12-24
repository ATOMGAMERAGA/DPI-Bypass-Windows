using System.Xml.Linq;
using DpiBypass.Core.Interop;

namespace DpiBypass.Core.Startup;

/// <summary>
/// Puts the machine's name servers back after a power cut.
/// </summary>
/// <remarks>
/// <para>
/// While protection is on, Windows asks this program for every name. A process that waits
/// beside the engine puts that right when the engine dies, but nothing in the machine
/// survives the plug being pulled: Windows then comes up asking a program that is not
/// running, and there is no internet until somebody thinks of opening it. On a machine
/// where the app does not start with Windows that is not something anybody would guess.
/// </para>
/// <para>
/// So Windows itself runs the recovery once at startup and once at every logon. Nearly
/// always there is nothing to put back, and it ends after looking for one file. It keeps
/// its hands off while an engine is running.
/// </para>
/// </remarks>
public static class DnsRecoveryTask
{
    public const string TaskName = "DpiBypass-DnsRecovery";

    /// <summary>The one job the task may ask for.</summary>
    public const string Verb = "--restore-orphaned-dns";

    /// <summary>Held by the engine for as long as it runs.</summary>
    public static string EngineLock => Path.Combine(AppPaths.StateDirectory, "engine-owner.lock");

    private const string LocalSystem = "S-1-5-18";
    private const int CreateOrUpdate = 6;
    private const int ServiceAccount = 5;

    /// <summary>Only administrators may change what runs as the machine itself.</summary>
    private const string Security = "D:P(A;;FA;;;BA)(A;;FA;;;SY)";

    /// <summary>Registers the task when it is missing or belongs to another copy. Needs administrator rights.</summary>
    public static bool TryRegister(string application, Action<string>? log = null)
    {
        try
        {
            var recovery = Path.Combine(Path.GetDirectoryName(application) ?? string.Empty, "DpiBypass.Recovery.exe");

            // It runs with every right there is, so nobody else may be able to replace it.
            if (!Elevation.IsElevated || !File.Exists(recovery)
                || !EngineTask.IsProtectedLocation(recovery) || !EngineTask.IsProtectedLocation(application))
            {
                return false;
            }

            return EngineTask.WithRootFolder(folder =>
            {
                if (IsRegistered(folder, recovery))
                {
                    return true;
                }

                EngineTask.Release(folder.RegisterTask(
                    TaskName, BuildXml(recovery), CreateOrUpdate, null, null, ServiceAccount, Security));
                log?.Invoke("Ani kapanmadan sonra DNS ayarını geri alan görev kaydedildi.");
                return true;
            });
        }
        catch (Exception exception)
        {
            log?.Invoke($"Ani kapanma görevi kaydedilemedi: {exception.Message}");
            return false;
        }
    }

    private static bool IsRegistered(dynamic folder, string recovery)
    {
        try
        {
            var task = folder.GetTask(TaskName);
            try { return Describes((string)task.Xml, recovery); }
            finally { EngineTask.Release(task); }
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string BuildXml(string recovery)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        return new XDocument(new XElement(ns + "Task", new XAttribute("version", "1.4"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Author", AppPaths.Author),
                new XElement(ns + "Description",
                    $"{AppPaths.ProductName} - bilgisayar koruma açıkken aniden kapandıysa DNS ayarını eski hâline getirir.")),
            new XElement(ns + "Triggers",
                new XElement(ns + "BootTrigger", new XElement(ns + "Enabled", true)),
                new XElement(ns + "LogonTrigger", new XElement(ns + "Enabled", true))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", LocalSystem),
                    new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", false),
                new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "AllowStartOnDemand", true),
                new XElement(ns + "Enabled", true),
                new XElement(ns + "ExecutionTimeLimit", "PT5M"),
                new XElement(ns + "Priority", 4)),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", recovery),
                    new XElement(ns + "Arguments", Verb),
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(recovery) ?? string.Empty)))))
            .ToString(SaveOptions.DisableFormatting);
    }

    internal static bool Describes(string xml, string recovery)
    {
        try
        {
            if (XDocument.Parse(xml).Root is not { } root)
            {
                return false;
            }

            var ns = root.Name.Namespace;
            var actions = root.Element(ns + "Actions")?.Elements().ToArray() ?? [];
            var triggers = root.Element(ns + "Triggers");
            return actions.Length == 1
                && string.Equals(actions[0].Element(ns + "Command")?.Value.Trim('"'), recovery, StringComparison.OrdinalIgnoreCase)
                && actions[0].Element(ns + "Arguments")?.Value == Verb
                && triggers?.Element(ns + "BootTrigger") is not null
                && triggers.Element(ns + "LogonTrigger") is not null;
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }
}

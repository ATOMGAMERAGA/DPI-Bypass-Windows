using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml.Linq;
using DpiBypass.Core.Interop;

namespace DpiBypass.Core.Startup;

/// <summary>
/// The scheduled task that starts the privileged engine without a consent dialog.
/// </summary>
/// <remarks>
/// <para>
/// The window runs with ordinary rights and the engine needs administrator rights, so
/// every launch used to end in a UAC prompt - at every logon, on a machine where the
/// user had already said yes the day before. Windows has one supported way to remember
/// that answer: a task registered by an administrator, running with the highest rights
/// of the account it names, that this account may start whenever it likes. The consent
/// is given once, either to the installer or to the first engine start, and is recorded
/// as this task.
/// </para>
/// <para>
/// The task has no trigger. It never runs on its own; it is started by the window, which
/// passes the pipe name and its own identity as arguments, and the engine refuses to
/// serve anybody but that process.
/// </para>
/// <para>
/// What keeps this from being a hole: the task may only point at an executable that an
/// ordinary process cannot replace (<see cref="IsProtectedLocation"/>). A copy unpacked
/// into Downloads could be swapped by anything running as the user, and a promptless
/// start of a file anybody can overwrite is a promptless start of anything. Such a copy
/// is never registered and keeps asking.
/// </para>
/// </remarks>
public sealed class EngineTask
{
    public const string TaskPrefix = "DpiBypass-Engine";

    /// <summary>Replaced by Task Scheduler with whatever the caller passes to Run.</summary>
    private const string ArgumentsPlaceholder = "$(Arg0)";

    private const int CreateOrUpdate = 6;
    private const int InteractiveToken = 3;

    private readonly string _executable;
    private readonly string _sid;
    private readonly Action<string>? _log;

    public EngineTask(string executable, Action<string>? log = null, string? sid = null)
    {
        _executable = executable;
        _sid = sid ?? Elevation.CurrentUserSid;
        _log = log;
    }

    /// <summary>One task per account: two people on one machine do not overwrite each other.</summary>
    public string TaskName => $"{TaskPrefix}-{_sid}";

    /// <summary>
    /// Records the consent that has just been given. Needs administrator rights.
    /// </summary>
    /// <returns>Whether the next start will be silent.</returns>
    public bool TryRegister()
    {
        try
        {
            if (!Elevation.IsElevated || _sid.Length == 0 || !File.Exists(_executable))
            {
                return false;
            }

            if (!IsProtectedLocation(_executable))
            {
                _log?.Invoke("Yetki kaydı yapılmadı: uygulama, standart kullanıcıların değiştirebildiği bir klasörde.");
                return false;
            }

            if (IsReady())
            {
                return true;
            }

            return WithRootFolder(folder =>
            {
                Release(folder.RegisterTask(
                    TaskName, BuildXml(_executable, _sid), CreateOrUpdate, null, null, InteractiveToken, BuildSecurity(_sid)));
                _log?.Invoke("Yönetici izni kaydedildi; bundan sonra açılışta sorulmayacak.");
                return true;
            });
        }
        catch (Exception exception)
        {
            _log?.Invoke($"Yönetici izni kaydedilemedi: {exception.Message}");
            return false;
        }
    }

    /// <summary>Whether a task exists that would start exactly this executable, elevated.</summary>
    public bool IsReady()
    {
        try
        {
            return WithRootFolder(folder =>
            {
                dynamic task = folder.GetTask(TaskName);
                try { return Describes((string)task.Xml, _executable, _sid); }
                finally { Release(task); }
            });
        }
        catch (Exception)
        {
            // Not registered, not readable, or no scheduler: all mean "ask instead".
            return false;
        }
    }

    /// <summary>Starts the engine through the task. False means the caller has to ask.</summary>
    public bool TryRun(string arguments)
    {
        try
        {
            if (!IsReady())
            {
                return false;
            }

            return WithRootFolder(folder =>
            {
                dynamic task = folder.GetTask(TaskName);
                try { Release(task.Run(arguments)); }
                finally { Release(task); }
                return true;
            });
        }
        catch (Exception exception)
        {
            _log?.Invoke($"Motor kayıtlı izinle başlatılamadı: {exception.Message}");
            return false;
        }
    }

    /// <summary>Forgets the consent of every account, and the recovery task with it. Used by the uninstaller.</summary>
    public static void RemoveAll(Action<string>? log = null)
    {
        try
        {
            WithRootFolder(folder =>
            {
                dynamic tasks = folder.GetTasks(1);
                var names = new List<string>();
                foreach (dynamic task in tasks)
                {
                    var name = (string)task.Name;
                    if (name.StartsWith(TaskPrefix + "-", StringComparison.OrdinalIgnoreCase) || name == DnsRecoveryTask.TaskName) names.Add(name);
                }

                foreach (var name in names)
                {
                    folder.DeleteTask(name, 0);
                    log?.Invoke($"Kayıtlı izin kaldırıldı: {name}");
                }

                return true;
            });
        }
        catch (Exception exception)
        {
            log?.Invoke($"Kayıtlı izin kaldırılamadı: {exception.Message}");
        }
    }

    internal static string BuildXml(string executable, string sid)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var document = new XDocument(new XElement(ns + "Task", new XAttribute("version", "1.4"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Author", AppPaths.Author),
                new XElement(ns + "Description",
                    $"{AppPaths.ProductName} - koruma motorunu her açılışta yeniden izin sormadan başlatır.")),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", sid),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                // A window reopened while the previous engine is still closing starts its
                // own; the engine's lock file already keeps the two from overlapping.
                new XElement(ns + "MultipleInstancesPolicy", "Parallel"),
                new XElement(ns + "DisallowStartIfOnBatteries", false),
                new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "AllowStartOnDemand", true),
                new XElement(ns + "Enabled", true),
                new XElement(ns + "Hidden", false),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "Priority", 4)),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", executable),
                    new XElement(ns + "Arguments", ArgumentsPlaceholder),
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(executable) ?? string.Empty)))));
        return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Administrators own the task; the account it belongs to may read and start it, and
    /// nothing else - being able to edit it would be being able to run anything elevated.
    /// </summary>
    internal static string BuildSecurity(string sid) => $"D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;GRGX;;;{sid})";

    /// <summary>
    /// Whether a registered definition is still the one this build would write.
    /// </summary>
    /// <remarks>
    /// Checked before every start. After the app has been moved, the task still points at
    /// the old place, and starting that would leave the window waiting for an engine that
    /// is not coming.
    /// </remarks>
    internal static bool Describes(string xml, string executable, string sid)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root is null) return false;
            var ns = root.Name.Namespace;
            var actions = root.Element(ns + "Actions")?.Elements().ToArray() ?? [];
            var principal = root.Element(ns + "Principals")?.Element(ns + "Principal");
            var enabled = root.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value;
            return actions.Length == 1
                && string.Equals(actions[0].Element(ns + "Command")?.Value.Trim('"'), executable, StringComparison.OrdinalIgnoreCase)
                && actions[0].Element(ns + "Arguments")?.Value == ArgumentsPlaceholder
                && principal?.Element(ns + "RunLevel")?.Value == "HighestAvailable"
                && IsAccount(principal.Element(ns + "UserId")?.Value, sid)
                && !string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    /// <summary>Some Windows builds hand back the account name for a task registered by SID.</summary>
    private static bool IsAccount(string? identity, string sid)
    {
        if (string.IsNullOrWhiteSpace(identity)) return false;
        if (string.Equals(identity, sid, StringComparison.OrdinalIgnoreCase)) return true;
        if (!OperatingSystem.IsWindows() || identity.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return false;
        try { return new NTAccount(identity).Translate(typeof(SecurityIdentifier)).Value == sid; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Whether only administrators can change this executable, or anything on the way to it.
    /// </summary>
    public static bool IsProtectedLocation(string executable)
    {
        try
        {
            var file = new FileInfo(executable);
            if (!file.Exists || file.LinkTarget is not null
                || !OnlyAdministratorsCan(file.GetAccessControl(), ReplaceFile))
            {
                return false;
            }

            var rights = ReplaceContents;
            for (var folder = file.Directory; folder is not null; folder = folder.Parent)
            {
                if (folder.LinkTarget is not null)
                {
                    return false;
                }

                // Creating a new folder beside Program Files is harmless and Windows lets
                // everybody do it; what matters further up is only whether the next step
                // down can be renamed away.
                if (!OnlyAdministratorsCan(folder.GetAccessControl(), folder.Parent is null ? ReplaceRoot : rights))
                {
                    return false;
                }

                rights = ReplaceFolder;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private const FileSystemRights ReplaceRoot = FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private const FileSystemRights ReplaceFolder = ReplaceRoot | FileSystemRights.Delete;
    private const FileSystemRights ReplaceContents = ReplaceFolder
        | FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories;
    private const FileSystemRights ReplaceFile = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>GENERIC_ALL and GENERIC_WRITE, which can appear unmapped in an access rule.</summary>
    private const int GenericWriteOrAll = 0x5000_0000;

    internal static bool OnlyAdministratorsCan(FileSystemSecurity security, FileSystemRights rights)
    {
        // An owner can always rewrite the permissions, whatever they currently say.
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrusted(owner))
        {
            return false;
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                && !IsTrusted((SecurityIdentifier)rule.IdentityReference)
                && ((rule.FileSystemRights & rights) != 0 || ((int)rule.FileSystemRights & GenericWriteOrAll) != 0))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTrusted(SecurityIdentifier sid) => sid.Value is
        "S-1-5-32-544" // Administrators
        or "S-1-5-18" // SYSTEM
        or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    internal static T WithRootFolder<T>(Func<dynamic, T> action)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        try
        {
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            try { return action(folder); }
            finally { Release(folder); }
        }
        finally { Release(service); }
    }

    internal static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}

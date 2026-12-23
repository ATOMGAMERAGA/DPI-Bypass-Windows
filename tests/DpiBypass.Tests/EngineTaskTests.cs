using Xunit;
using System.Security.Principal;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Startup;

namespace DpiBypass.Tests;

/// <summary>The task that turns "asked at every logon" into "asked once".</summary>
public sealed class EngineTaskTests
{
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private const string Exe = @"C:\Program Files\DPI Bypass\DpiBypass.exe";

    [Fact]
    public void TheTaskRunsThisExecutableElevatedAndOnlyWhenAsked()
    {
        var xml = EngineTask.BuildXml(Exe, Sid);

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml, StringComparison.Ordinal);
        Assert.Contains($"<UserId>{Sid}</UserId>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("Trigger", xml, StringComparison.Ordinal);
        Assert.True(EngineTask.Describes(xml, Exe, Sid));
    }

    [Fact]
    public void ACharacterThatMeansSomethingInXmlSurvivesThePath()
    {
        const string awkward = @"C:\Program Files\A & B <x>\DpiBypass.exe";
        Assert.True(EngineTask.Describes(EngineTask.BuildXml(awkward, Sid), awkward, Sid));
    }

    [Fact]
    public void ATaskForAnotherCopyAnotherAccountOrLowerRightsIsNotUsed()
    {
        var xml = EngineTask.BuildXml(Exe, Sid);

        Assert.False(EngineTask.Describes(xml, @"D:\DpiBypass.exe", Sid));
        Assert.False(EngineTask.Describes(xml, Exe, "S-1-5-21-1-2-3-1002"));
        Assert.False(EngineTask.Describes(xml.Replace("HighestAvailable", "LeastPrivilege", StringComparison.Ordinal), Exe, Sid));
        Assert.False(EngineTask.Describes(xml.Replace("<Enabled>true", "<Enabled>false", StringComparison.Ordinal), Exe, Sid));
        Assert.False(EngineTask.Describes(xml.Replace("$(Arg0)", "--something-else", StringComparison.Ordinal), Exe, Sid));
        Assert.False(EngineTask.Describes("<not xml", Exe, Sid));
    }

    [Fact]
    public void TheAccountMayStartTheTaskButNotRewriteIt()
    {
        var security = EngineTask.BuildSecurity(Sid);
        Assert.Contains($"(A;;GRGX;;;{Sid})", security, StringComparison.Ordinal);
        Assert.StartsWith("D:P", security, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyAnAdministratorOwnedLocationCountsAsProtected()
    {
        if (!OperatingSystem.IsWindows()) return;

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.True(EngineTask.IsProtectedLocation(Path.Combine(windows, "schtasks.exe")));

        var mine = Path.Combine(Path.GetTempPath(), $"dpibypass-{Guid.NewGuid():N}.exe");
        File.WriteAllText(mine, "x");
        try { Assert.False(EngineTask.IsProtectedLocation(mine)); }
        finally { File.Delete(mine); }
    }

    /// <summary>
    /// The real scheduler, on the machine that builds the release: registered, read back,
    /// recognised, and removed again.
    /// </summary>
    [Fact]
    public void WindowsAcceptsTheTaskAndHandsBackTheSameDefinition()
    {
        if (!OperatingSystem.IsWindows() || !Elevation.IsElevated) return;

        var log = new List<string>();
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var task = new EngineTask(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), log.Add, sid);
        try
        {
            Assert.True(task.TryRegister(), string.Join(Environment.NewLine, log));
            Assert.True(task.IsReady());
            Assert.True(task.TryRun("/Query /TN DpiBypass-Nothing"), string.Join(Environment.NewLine, log));
        }
        finally
        {
            EngineTask.RemoveAll(log.Add);
        }

        Assert.False(task.IsReady());
    }
}

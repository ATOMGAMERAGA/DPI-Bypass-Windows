using DpiBypass.Core.Interop;
using DpiBypass.Core.Startup;
using Xunit;

namespace DpiBypass.Tests;

public sealed class DnsRecoveryTaskTests
{
    private const string Exe = @"C:\Program Files\DPI Bypass\DpiBypass.Recovery.exe";

    [Fact]
    public void WindowsRunsItAtStartupAndAtLogonAndNobodyElseCanChangeIt()
    {
        var xml = DnsRecoveryTask.BuildXml(Exe);

        Assert.Contains("<BootTrigger>", xml, StringComparison.Ordinal);
        Assert.Contains("<LogonTrigger>", xml, StringComparison.Ordinal);
        Assert.Contains("<UserId>S-1-5-18</UserId>", xml, StringComparison.Ordinal);
        Assert.True(DnsRecoveryTask.Describes(xml, Exe));
        Assert.True(DnsRecoveryTask.Describes(DnsRecoveryTask.BuildXml(@"C:\A & B\r.exe"), @"C:\A & B\r.exe"));
    }

    [Fact]
    public void ATaskOfAnotherCopyOrAnotherKindIsWrittenAgain()
    {
        var xml = DnsRecoveryTask.BuildXml(Exe);

        Assert.False(DnsRecoveryTask.Describes(xml, @"D:\DpiBypass.Recovery.exe"));
        Assert.False(DnsRecoveryTask.Describes(xml.Replace(DnsRecoveryTask.Verb, "--restore-dns", StringComparison.Ordinal), Exe));
        Assert.False(DnsRecoveryTask.Describes(xml.Replace("BootTrigger", "TimeTrigger", StringComparison.Ordinal), Exe));
        Assert.False(DnsRecoveryTask.Describes("<not xml", Exe));
    }

    [Fact]
    public void ACopyAnybodyCanReplaceIsNeverRunAsTheMachine()
    {
        if (!OperatingSystem.IsWindows() || !Elevation.IsElevated) return;

        using var directory = new TempDirectory();
        File.WriteAllText(directory.File("DpiBypass.exe"), "x");
        File.WriteAllText(directory.File("DpiBypass.Recovery.exe"), "x");
        Assert.False(DnsRecoveryTask.TryRegister(directory.File("DpiBypass.exe")));
    }
}

using System.Text.Json;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>Temporary: asks a real Windows what the adapter script sees. Always fails, to show it.</summary>
public sealed class AdapterScriptProbe
{
    [Fact]
    public async Task Show()
    {
        if (!OperatingSystem.IsWindows()) return;

        var list = new Dictionary<string, string?> { ["DPI_BYPASS_KEYWORDS"] = JsonSerializer.Serialize(AdapterInterventionCatalog.WritableKeywords) };
        var old = await ProcessRunner.PowerShellWithEnvironmentAsync(
            "$w = @($env:DPI_BYPASS_KEYWORDS | ConvertFrom-Json | ForEach-Object { [string]$_ }); \"$($PSVersionTable.PSVersion) count=$($w.Count) first=$($w[0]) match=$($w -contains '*RSS')\"",
            list, TimeSpan.FromSeconds(60), default);
        var fresh = await ProcessRunner.PowerShellWithEnvironmentAsync(
            "$w = @(foreach ($i in (ConvertFrom-Json $env:DPI_BYPASS_KEYWORDS)) { [string]$i }); \"count=$($w.Count) first=$($w[0]) match=$($w -contains '*RSS')\"",
            list, TimeSpan.FromSeconds(60), default);
        var cards = await ProcessRunner.PowerShellWithEnvironmentAsync(
            "Get-NetAdapter -IncludeHidden | Where-Object Status -eq 'Up' | ForEach-Object { \"$($_.Name) hw=$($_.HardwareInterface) virtual=$($_.Virtual) guid=$($_.InterfaceGuid) :: \" + (@(Get-NetAdapterAdvancedProperty -Name $_.Name -AllProperties -ErrorAction SilentlyContinue | ForEach-Object { \"$($_.RegistryKeyword)=$($_.RegistryValue)[$($_.ValidRegistryValues -join '/')]\" }) -join ' ') }",
            list, TimeSpan.FromSeconds(60), default);

        var network = NetworkFingerprint.Capture();
        var logs = new List<string>();
        var seen = await new WindowsLatencyAdapterController(logs.Add).DetectAsync(network);

        Assert.Fail($"OLD {old.StandardOutput}{old.StandardError}\nNEW {fresh.StandardOutput}{fresh.StandardError}\nCARDS {cards.StandardOutput}{cards.StandardError}\n"
            + $"APP {network.AdapterName} {network.AdapterId}: {seen?.AdvancedProperties.Count.ToString() ?? "null"} physical={seen?.IsPhysical} virtual={seen?.IsVirtual} rsc={seen?.RscIPv4Operational} {string.Join('|', logs)}");
    }
}

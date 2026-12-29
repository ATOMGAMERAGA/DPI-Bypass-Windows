using System.Reflection;
using DpiBypass.Core;
using DpiBypass.Core.Config;
using DpiBypass.Core.Dns;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>
/// A DNS restore that fails leaves every adapter asking this app for names. Whatever it
/// happened in, somebody has to try again.
/// </summary>
public sealed class DnsHandBackTests
{
    [Fact]
    public async Task AFailedStartThatCouldNotPutDnsBackIsFinishedByStopping()
    {
        using var directory = new TempDirectory();
        await using var service = await RedirectedAsync(directory, failures: 1);

        await service.AbandonStartAsync(new InvalidOperationException("Paket sürücüsü açılamadı."));

        Assert.Equal(ProtectionState.Stopped, service.State);
        Assert.NotNull(service.DnsRestorePending);
        Assert.Equal("Başlatılamadı: Paket sürücüsü açılamadı.", service.StatusDetail);
        Assert.True(File.Exists(directory.File("state/dns-snapshot.json")));

        await service.StopAsync();

        Assert.Null(service.DnsRestorePending);
        Assert.False(File.Exists(directory.File("state/dns-snapshot.json")));
    }

    [Fact]
    public async Task AFailedStartThatPutDnsBackLeavesNothingToDo()
    {
        using var directory = new TempDirectory();
        await using var service = await RedirectedAsync(directory, failures: 0);

        await service.AbandonStartAsync(new InvalidOperationException("Paket sürücüsü açılamadı."));

        Assert.Null(service.DnsRestorePending);
        Assert.False(File.Exists(directory.File("state/dns-snapshot.json")));
    }

    [Fact]
    public async Task TheWatchdogTriesAgainUntilTheMachineHasItsOwnServers()
    {
        using var directory = new TempDirectory();
        await using var service = await RedirectedAsync(directory, failures: 2);
        var now = DateTimeOffset.UtcNow;

        // Nothing has failed yet, so there is nothing to retry.
        await service.RetryDnsRestoreIfNeededAsync(now, CancellationToken.None);
        Assert.True(File.Exists(directory.File("state/dns-snapshot.json")));

        await service.AbandonStartAsync(new InvalidOperationException("Paket sürücüsü açılamadı."));
        Assert.NotNull(service.DnsRestorePending);

        await service.RetryDnsRestoreIfNeededAsync(now, CancellationToken.None);
        Assert.NotNull(service.DnsRestorePending);

        // Too soon: each attempt starts a PowerShell.
        await service.RetryDnsRestoreIfNeededAsync(now.AddSeconds(1), CancellationToken.None);
        Assert.NotNull(service.DnsRestorePending);

        await service.RetryDnsRestoreIfNeededAsync(now.AddMinutes(1), CancellationToken.None);
        Assert.Null(service.DnsRestorePending);
        Assert.False(File.Exists(directory.File("state/dns-snapshot.json")));
    }

    [Theory]
    [InlineData(0, 100_000, false)]
    [InlineData(900, 899, false)]
    [InlineData(900, 900, true)]
    [InlineData(21600, 3600, false)]
    [InlineData(5, 30, false)]
    [InlineData(5, 60, true)]
    public void TheRecheckFollowsTheSettingAsItIsNow(int interval, int waited, bool due)
        => Assert.Equal(due, ProtectionService.RecheckIsDue(interval, TimeSpan.FromSeconds(waited)));

    /// <summary>A service whose one adapter points at us, and whose next restores fail.</summary>
    private static async Task<ProtectionService> RedirectedAsync(TempDirectory directory, int failures)
    {
        var redirected = false;
        var configurator = new DnsConfigurator(directory.File("state"),
            _ => Task.FromResult<IReadOnlyList<AdapterDnsSnapshot>>(
                [new AdapterDnsSnapshot("wifi", "Wi-Fi", 17, 17, ["192.168.43.1"], [])]),
            (writes, _, _) =>
            {
                var works = !redirected || failures-- <= 0;
                return Task.FromResult(writes.Select(_ => works).ToArray());
            })
        {
            Present = () => new() { ["wifi"] = (17, 17) },
            Configured = (_, _) => null,
        };
        Assert.True(await configurator.ApplyAsync(DnsMode.EncryptedLoopback, false, false));
        redirected = true;

        var service = new ProtectionService(
            new ConfigStore(directory.File("settings.json")),
            new LearnedDomainStore(directory.File("learned.json")));
        typeof(ProtectionService)
            .GetField("_dnsConfigurator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, configurator);
        return service;
    }
}

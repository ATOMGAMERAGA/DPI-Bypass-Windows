using System.Text.Json;
using DpiBypass.Core.Dns;
using Xunit;

namespace DpiBypass.Tests;

public sealed class DnsApplyRecoveryTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task IncompleteWritesFailAndKeepTheOriginalsForRecovery(bool v4Accepted, bool v6Accepted)
    {
        using var directory = new TempDirectory();
        var adapter = new AdapterDnsSnapshot("wifi", "Wi-Fi", 17, 17, ["192.168.43.1"], ["fe80::1%17"]);
        var configurator = new DnsConfigurator(directory.File("state"),
            _ => Task.FromResult<IReadOnlyList<AdapterDnsSnapshot>>([adapter]),
            (_, _, _) => Task.FromResult(new[] { v4Accepted, v6Accepted }));

        Assert.False(await configurator.ApplyAsync(DnsMode.EncryptedLoopback, false, true));
        Assert.True(configurator.HasPendingRestore);
        var saved = JsonSerializer.Deserialize<AdapterDnsSnapshot[]>(
            File.ReadAllText(directory.File("state/dns-snapshot.json")))!;
        Assert.Equal(adapter.OriginalV4, saved[0].OriginalV4);
        Assert.Equal(adapter.OriginalV6, saved[0].OriginalV6);
    }

    [Fact]
    public async Task ReapplyingOnTheSameAdapterClearsNewIpv6DnsAndKeepsTheFirstOriginals()
    {
        using var directory = new TempDirectory();
        var adapter = new AdapterDnsSnapshot("wifi", "Wi-Fi", 17, 17, ["192.168.43.1"], ["fe80::1%17"]);
        var batches = new List<DnsConfigurator.DnsWrite[]>();
        var configurator = new DnsConfigurator(directory.File("state"),
            _ => Task.FromResult<IReadOnlyList<AdapterDnsSnapshot>>([adapter]),
            (writes, _, _) =>
            {
                batches.Add(writes.ToArray());
                return Task.FromResult(writes.Select(_ => true).ToArray());
            });
        Assert.True(await configurator.ApplyAsync(DnsMode.EncryptedLoopback, false, true));
        adapter = adapter with { OriginalV4 = ["127.0.0.1"], OriginalV6 = ["2606:4700:4700::1111"] };
        Assert.True(await configurator.ApplyAsync(DnsMode.EncryptedLoopback, false, true));

        Assert.Equal(2, batches.Count);
        Assert.All(batches, batch => Assert.Empty(batch[1].Servers!));
        var saved = JsonSerializer.Deserialize<AdapterDnsSnapshot[]>(
            File.ReadAllText(directory.File("state/dns-snapshot.json")))!;
        Assert.Equal(["192.168.43.1"], saved[0].OriginalV4);
        Assert.Equal(["fe80::1%17"], saved[0].OriginalV6);
    }

    /// <summary>
    /// After a power cut Windows starts with other interface numbers. The saved servers
    /// belong to the adapter, not to whichever one has its old number now.
    /// </summary>
    [Fact]
    public async Task ServersGoBackToTheAdapterTheyCameFromWhateverItsNumberIsNow()
    {
        using var directory = new TempDirectory();
        var written = new List<DnsConfigurator.DnsWrite>();
        DnsConfigurator Configurator(Dictionary<string, (int, int)> present) => new(directory.File("state"),
            _ => Task.FromResult<IReadOnlyList<AdapterDnsSnapshot>>(
            [
                new AdapterDnsSnapshot("wifi", "Wi-Fi", 17, 17, ["195.175.39.39"], []),
                new AdapterDnsSnapshot("dongle", "USB", 21, 21, [], []),
            ]),
            (writes, _, _) =>
            {
                written = [.. writes];
                return Task.FromResult(writes.Select(_ => true).ToArray());
            })
        {
            Configured = (_, _) => null,
            Present = () => present,
        };

        Assert.True(await Configurator([]).ApplyAsync(DnsMode.EncryptedLoopback, false));

        // Ours is in place by now, and what was there before is still known.
        var known = Configurator(new() { ["wifi"] = (17, 0), ["cable"] = (3, 3) });
        Assert.DoesNotContain(known.NetworkServers(), server => System.Net.IPAddress.IsLoopback(server.Address));

        // The number the Wi-Fi had now belongs to something that was never touched.
        var later = Configurator(new() { ["wifi"] = (5, 0), ["other"] = (17, 17) });
        await later.RestoreAsync();

        Assert.All(written, write => Assert.Equal(5, write.InterfaceIndex));
        Assert.Contains(written, write => write.Servers is ["195.175.39.39"]);
        Assert.True(later.HasPendingRestore); // the dongle's row waits for the dongle
    }

    [Fact]
    public async Task AnAdapterWithoutIpv6DoesNotRequireAnIpv6Write()
    {
        using var directory = new TempDirectory();
        var adapter = new AdapterDnsSnapshot("wifi", "Wi-Fi", 17, 0, ["192.168.43.1"], []);
        var configurator = new DnsConfigurator(directory.File("state"),
            _ => Task.FromResult<IReadOnlyList<AdapterDnsSnapshot>>([adapter]),
            (writes, _, _) =>
            {
                Assert.Equal(["127.0.0.1"], Assert.Single(writes).Servers!);
                return Task.FromResult(new[] { true });
            });
        Assert.True(await configurator.ApplyAsync(DnsMode.EncryptedLoopback, false, true));
    }
}

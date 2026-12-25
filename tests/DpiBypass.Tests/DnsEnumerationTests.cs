using System.Net;
using System.Net.NetworkInformation;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;
using Xunit;

namespace DpiBypass.Tests;

public sealed class DnsEnumerationTests
{
    [Fact]
    public async Task CompleteNativeSnapshotNeedsNoPowerShellAndPreservesServerOrder()
    {
        var adapter = new Adapter("Wi-Fi", 7, 9,
            ["1.1.1.1", "127.0.0.1", "fe80::1%9", "::1", "9.9.9.9", "2606:4700:4700::1111"]);
        var snapshots = await new DnsConfigurator("unused").EnumerateAsync([adapter], UnexpectedProbe);

        var snapshot = Assert.Single(snapshots);
        Assert.Equal("Wi-Fi-id", snapshot.Id);
        Assert.Equal(7, snapshot.InterfaceIndexV4);
        Assert.Equal(9, snapshot.InterfaceIndexV6);
        Assert.Equal(["1.1.1.1", "9.9.9.9"], snapshot.OriginalV4);
        Assert.Equal(["fe80::1%9", "2606:4700:4700::1111"], snapshot.OriginalV6);
    }

    /// <summary>
    /// The name servers a network hands out went back as though somebody had typed them in:
    /// switching protection off pinned the adapter to that day's router, and on the next
    /// Wi-Fi nothing resolved.
    /// </summary>
    [Fact]
    public async Task OnlyServersSomebodyChoseAreRemembered()
    {
        var settings = new Dictionary<(string, bool), (string[], string[])?>
        {
            [("Automatic-id", false)] = ([], ["192.168.1.1"]),
            [("Automatic-id", true)] = ([], []),
            [("Chosen-id", false)] = (["9.9.9.9", "1.1.1.1"], ["192.168.1.1"]),
            [("Chosen-id", true)] = (["2620:fe::fe"], []),

            // What an older version left behind. On the same network it can be told apart.
            [("Pinned-id", false)] = (["192.168.1.1"], ["192.168.1.1"]),
            [("Unreadable-id", false)] = null,
        };
        var dns = new DnsConfigurator("unused") { Configured = (id, v6) => settings.GetValueOrDefault((id, v6)) };

        var asked = new DnsConfigurator("unused")
        {
            Configured = (id, v6) => settings.GetValueOrDefault((id, v6)),
            Present = () => new() { ["Chosen-id"] = (2, 2), ["Pinned-id"] = (3, 3), ["Unreadable-id"] = (4, 4) },
        };
        Assert.Contains(asked.NetworkServers(), server => server.ToString() == "192.168.1.1:53");
        Assert.Contains(asked.NetworkServers(), server => server.ToString() == "[2620:fe::fe]:53");
        Assert.True(asked.NetworkServers()[^1].AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);

        var found = await dns.EnumerateAsync(
            [new Adapter("Automatic", 1, 1, ["192.168.1.1", "fe80::1%1"]),
             new Adapter("Chosen", 2, 2, ["9.9.9.9", "1.1.1.1", "2620:fe::fe"]),
             new Adapter("Pinned", 3, 3, ["192.168.1.1"]),
             new Adapter("Unreadable", 4, 4, ["8.8.8.8"])], UnexpectedProbe);

        Assert.Empty(found[0].OriginalV4);
        Assert.Empty(found[0].OriginalV6);
        Assert.Equal(["9.9.9.9", "1.1.1.1"], found[1].OriginalV4);
        Assert.Equal(["2620:fe::fe"], found[1].OriginalV6);
        Assert.Empty(found[2].OriginalV4);
        Assert.Equal(["8.8.8.8"], found[3].OriginalV4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("9.9.9.9", "9.9.9.9")]
    [InlineData("9.9.9.9,1.1.1.1", "9.9.9.9", "1.1.1.1")]
    [InlineData("192.168.1.1 192.168.1.2", "192.168.1.1", "192.168.1.2")]
    public void WindowsListsServersInTwoWays(string? stored, params string[] servers)
        => Assert.Equal(servers, DnsConfigurator.SplitServers(stored));

    [Fact]
    public async Task DisabledIpv6DoesNotForceAShellProbe()
    {
        var snapshots = await new DnsConfigurator("unused").EnumerateAsync(
            [new Adapter("Ethernet", 3, 0, ["8.8.8.8"])], UnexpectedProbe);
        Assert.Equal(0, Assert.Single(snapshots).InterfaceIndexV6);
    }

    [Fact]
    public async Task NoActiveAdaptersNeedsNoPowerShell()
    {
        var snapshots = await new DnsConfigurator("unused").EnumerateAsync(
            [new Adapter("Down", 2, 2, []) { Status = OperationalStatus.Down },
             new Adapter("Loopback", 1, 1, []) { Type = NetworkInterfaceType.Loopback },
             new Adapter("Tunnel", 4, 4, []) { Type = NetworkInterfaceType.Tunnel }], UnexpectedProbe);
        Assert.Empty(snapshots);
    }

    /// <summary>
    /// A game booster's or VPN client's adapter belongs to that program; pointing it at
    /// the loopback resolver is what broke ExitLag and GearUP routing.
    /// </summary>
    [Fact]
    public async Task BoosterAndVpnAdaptersAreLeftToTheirOwners()
    {
        var snapshots = await new DnsConfigurator("unused").EnumerateAsync(
            [new Adapter("Wi-Fi", 7, 7, ["1.1.1.1"]),
             new Adapter("ExitLag Adapter", 21, 21, ["10.8.0.1"]),
             new Adapter("GearUP Booster", 22, 22, ["10.9.0.1"]),
             new Adapter("Wintun Userspace Tunnel", 23, 23, []),
             new Adapter("Ethernet 3", 24, 24, []) { Type = (NetworkInterfaceType)53 }],
            UnexpectedProbe);

        Assert.Equal("Wi-Fi-id", Assert.Single(snapshots).Id);
    }

    /// <summary>The packet path asks about interface indexes; boosters' must be recognised.</summary>
    [Fact]
    public void TunnelInterfaceSetKnowsWhichIndexesAreBoosterTunnels()
    {
        using var tunnels = new TunnelInterfaceSet(() =>
        [
            new Adapter("Wi-Fi", 7, 9, []),
            new Adapter("vEthernet (External)", 11, 11, []),
            new Adapter("PPPoE Geniş Bant", 12, 12, []) { Type = NetworkInterfaceType.Ppp },
            new Adapter("GearUP Booster", 21, 22, []),
            new Adapter("Local Area Connection", 31, 31, []) { Type = (NetworkInterfaceType)53 },
        ]);

        Assert.False(tunnels.IsTunnel(7));
        Assert.False(tunnels.IsTunnel(9));
        Assert.False(tunnels.IsTunnel(11));
        Assert.False(tunnels.IsTunnel(12));
        Assert.True(tunnels.IsTunnel(21));
        Assert.True(tunnels.IsTunnel(22));
        Assert.True(tunnels.IsTunnel(31));
        Assert.False(tunnels.IsTunnel(0));
        Assert.False(tunnels.IsTunnel(99));
    }

    [Theory]
    [InlineData("ExitLag", true)]
    [InlineData("GearUP Booster Adapter", true)]
    [InlineData("TAP-Windows Adapter V9", true)]
    [InlineData("WireGuard Tunnel", true)]
    [InlineData("Nord VPN", true)]
    [InlineData("Intel(R) Wi-Fi 6 AX201 160MHz", false)]
    [InlineData("Realtek PCIe GbE Family Controller", false)]
    [InlineData("Hyper-V Virtual Ethernet Adapter", false)]
    public void AdapterNamesAreClassifiedConservatively(string description, bool tunnel)
        => Assert.Equal(tunnel, TunnelAdapters.IsTunnel("Ethernet", description, NetworkInterfaceType.Ethernet));

    [Fact]
    public async Task NativeReadFailureUsesOneFallbackAndRetainsOtherAdapters()
    {
        var calls = 0;
        var snapshots = await new DnsConfigurator("unused").EnumerateAsync(
            [new Adapter("Good", 2, 2, ["9.9.9.9"]),
             new Adapter("Fallback", 7, 7, []) { FailRead = true },
             new Adapter("Fallback2", 8, 8, []) { FailRead = true }],
            (_, _) =>
            {
                calls++;
                return Task.FromResult(new ProcessResult(0, """
                    [{"Index":7,"Alias":"Fallback","Family":"v4","Servers":["8.8.8.8"]},
                     {"Index":7,"Alias":"Fallback","Family":"v6","Servers":["2001:4860:4860::8888"]},
                     {"Index":8,"Alias":"Fallback2","Family":"v4","Servers":["1.1.1.1"]}]
                    """, ""));
            });

        Assert.Equal(1, calls);
        Assert.Equal(3, snapshots.Count);
        Assert.Equal(["9.9.9.9"], snapshots[0].OriginalV4);
        Assert.Equal(["8.8.8.8"], snapshots[1].OriginalV4);
        Assert.Equal(["2001:4860:4860::8888"], snapshots[1].OriginalV6);
        Assert.Equal(["1.1.1.1"], snapshots[2].OriginalV4);
    }

    [Fact]
    public async Task CancellationDoesNotStartAProbe()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DnsConfigurator("unused")
            .EnumerateAsync([new Adapter("Wi-Fi", 7, 7, [])], UnexpectedProbe, new CancellationToken(true)));
    }

    private static Task<ProcessResult> UnexpectedProbe(string script, CancellationToken token)
        => throw new Xunit.Sdk.XunitException("A complete native read must not launch PowerShell.");

    private sealed class Adapter(string name, int v4, int v6, string[] servers) : NetworkInterface
    {
        public bool FailRead { get; init; }
        public OperationalStatus Status { get; init; } = OperationalStatus.Up;
        public NetworkInterfaceType Type { get; init; } = NetworkInterfaceType.Ethernet;
        public override string Id => name + "-id";
        public override string Name => name;
        public override string Description => name;
        public override bool IsReceiveOnly => false;
        public override bool SupportsMulticast => true;
        public override long Speed => 1_000_000_000;
        public override OperationalStatus OperationalStatus => Status;
        public override NetworkInterfaceType NetworkInterfaceType => Type;
        public override bool Supports(NetworkInterfaceComponent component)
            => component == NetworkInterfaceComponent.IPv4 ? v4 > 0 : v6 > 0;
        public override IPInterfaceProperties GetIPProperties()
            => FailRead ? throw new NetworkInformationException() : new Properties(v4, v6, servers);
        public override IPv4InterfaceStatistics GetIPv4Statistics() => throw new NotSupportedException();
        public override PhysicalAddress GetPhysicalAddress() => PhysicalAddress.None;
    }

    private sealed class Properties(int v4, int v6, string[] servers) : IPInterfaceProperties
    {
        public override IPAddressCollection DnsAddresses => new Addresses(servers);
        public override IPv4InterfaceProperties GetIPv4Properties() => new V4(v4);
        public override IPv6InterfaceProperties GetIPv6Properties() => new V6(v6);
        public override bool IsDnsEnabled => true;
        public override bool IsDynamicDnsEnabled => true;
        public override string DnsSuffix => "";
        public override IPAddressInformationCollection AnycastAddresses => throw new NotSupportedException();
        public override IPAddressCollection DhcpServerAddresses => throw new NotSupportedException();
        public override GatewayIPAddressInformationCollection GatewayAddresses => throw new NotSupportedException();
        public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotSupportedException();
        public override UnicastIPAddressInformationCollection UnicastAddresses => throw new NotSupportedException();
        public override IPAddressCollection WinsServersAddresses => throw new NotSupportedException();
    }

    private sealed class Addresses(string[] addresses) : IPAddressCollection
    {
        public override IEnumerator<IPAddress> GetEnumerator() => addresses.Select(IPAddress.Parse).GetEnumerator();
    }

    private sealed class V4(int index) : IPv4InterfaceProperties
    {
        public override int Index => index;
        public override int Mtu => 1500;
        public override bool IsAutomaticPrivateAddressingActive => false;
        public override bool IsAutomaticPrivateAddressingEnabled => false;
        public override bool IsDhcpEnabled => true;
        public override bool IsForwardingEnabled => false;
        public override bool UsesWins => false;
    }

    private sealed class V6(int index) : IPv6InterfaceProperties
    {
        public override int Index => index;
        public override int Mtu => 1500;
    }
}

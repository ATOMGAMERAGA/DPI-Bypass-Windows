using System.Net;
using System.Net.Sockets;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using DpiBypass.Core.Vodafone;
using Xunit;
using Xunit.Abstractions;

namespace DpiBypass.Tests;

/// <summary>What the ping page asks of Windows itself, asked of a real one.</summary>
[Collection("driver")]
public sealed class LatencyDriverTests(ITestOutputHelper output)
{
    /// <summary>
    /// The send limit is written, read back as asked for, really slows that program down,
    /// is found again and taken off.
    /// </summary>
    [Fact]
    public async Task WindowsKeepsTheSendLimitAsItWasAskedFor()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var controller = new WindowsQosController(output.WriteLine);
        var request = new QosPolicyRequest
        {
            Name = WindowsQosController.NameFor("test", "bulk"),
            AppPathName = Curl,
            ThrottleBitsPerSecond = 2_000_000,
        };

        // A build machine's line can be slow at one moment and not at the next.
        var free = 0.0;
        for (var i = 0; i < 3 && free < 5; i++) free = Math.Max(free, await UploadMbpsAsync(8_000_000));

        try
        {
            var created = await controller.CreateAsync(request);
            Assert.True(created.Created, created.Reason);
            var seen = await controller.DetectAsync();
            Assert.True(seen.Available, seen.Reason);
            Assert.Contains(request.Name, seen.OwnedPolicies, StringComparer.OrdinalIgnoreCase);
            Assert.Empty(seen.CompetingPolicies);

            // The limit holds every time. How close to it an upload comes is also up to the
            // line and the server at that moment, so that is asked of the best one.
            var limited = new[] { await UploadMbpsAsync(2_000_000), await UploadMbpsAsync(2_000_000), await UploadMbpsAsync(2_000_000) };
            output.WriteLine($"send limit of 2 Mbit/s: {free:F1} Mbit/s without, {string.Join(" / ", limited.Select(speed => speed.ToString("F1")))} with");
            Assert.True(free > 5, "the line is too slow to tell the limit from it");
            Assert.All(limited, speed => Assert.InRange(speed, 0.1, 2.5));
            Assert.InRange(limited.Max(), 1, 2.5);
        }
        finally
        {
            Assert.Equal(1, await controller.RemoveAllOwnedAsync());
        }

        Assert.Empty((await controller.DetectAsync()).OwnedPolicies);
        output.WriteLine($"send limit taken off: {await UploadMbpsAsync(8_000_000):F1} Mbit/s");
    }

    private static string Curl => Path.Combine(Environment.SystemDirectory, "curl.exe");

    /// <summary>What one upload by curl gets, in megabits a second.</summary>
    private static async Task<double> UploadMbpsAsync(int bytes)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, new byte[bytes]);
            var start = new System.Diagnostics.ProcessStartInfo(Curl)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[]
            {
                "--silent", "--max-time", "60", "--output", "NUL", "--write-out", "%{speed_upload}",
                "--data-binary", $"@{file}", "https://speed.cloudflare.com/__up",
            })
            {
                start.ArgumentList.Add(argument);
            }

            using var curl = System.Diagnostics.Process.Start(start)!;
            var speed = await curl.StandardOutput.ReadToEndAsync();
            await curl.WaitForExitAsync();
            return double.Parse(speed, System.Globalization.CultureInfo.InvariantCulture) * 8 / 1e6;
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>What Windows itself measured for a connection a game has open.</summary>
    [Fact]
    public async Task WindowsTellsThePingOfAnOpenConnection()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Parse("1.1.1.1"), 80).WaitAsync(TimeSpan.FromSeconds(10));
        var local = (IPEndPoint)client.Client.LocalEndPoint!;
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;

        var enabled = TcpEStats.Enable(local, remote);
        Assert.True(enabled.Enabled, enabled.Failure);

        var stream = client.GetStream();
        var buffer = new byte[4096];
        TcpEStats.PathRead read = default;
        for (var i = 0; i < 10 && !read.HasSample; i++)
        {
            await stream.WriteAsync("GET / HTTP/1.1\r\nHost: 1.1.1.1\r\n\r\n"u8.ToArray());
            Assert.True(await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) > 0);
            await Task.Delay(200);
            read = TcpEStats.Read(local, remote);
        }

        output.WriteLine($"open connection: {read.Describe()}, {read.Sample?.SmoothedRttMs:F0} ms");
        Assert.True(read.HasSample, read.Describe());
        Assert.InRange(read.Sample!.SmoothedRttMs, 1, 1000);
    }

    /// <summary>A program's new connection is seen, with the address and port it really has.</summary>
    [Fact]
    public async Task ANewConnectionIsSeenWithItsOwnAddress()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        await using var observer = new WinDivertFlowObserver(output.WriteLine);
        Assert.True(await observer.StartAsync(), observer.Unavailable);

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Parse("1.1.1.1"), 443).WaitAsync(TimeSpan.FromSeconds(10));
        var local = (IPEndPoint)client.Client.LocalEndPoint!;

        ObservedFlow? flow = null;
        for (var i = 0; i < 50 && flow is null; i++)
        {
            await Task.Delay(100);
            flow = observer.Flows().FirstOrDefault(seen => seen.Local.Port == local.Port && seen.Protocol == LatencyProtocol.Tcp);
        }

        Assert.NotNull(flow);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443), flow.Remote);
        Assert.Equal(local.Address, flow.Local.Address);
        Assert.Equal((uint)Environment.ProcessId, flow.ProcessId);

        await observer.StopAsync();
        Assert.False(observer.IsRunning);
    }

    /// <summary>
    /// The real Windows scripts find the card's settings, change one and put it back, while
    /// an open connection keeps working and the hop limit of Vodafone Sınırsız Modu stays.
    /// Windows PowerShell once glued the list of names together, so no setting was ever
    /// found on any computer.
    /// </summary>
    [Fact]
    public async Task TheCardsSettingsChangeWithoutCuttingTheConnection()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var log = new List<string>();
        var controller = new WindowsLatencyAdapterController(log.Add);
        var network = NetworkFingerprint.Capture();
        var adapter = await controller.DetectAsync(network);
        Assert.NotNull(adapter);
        Assert.NotEmpty(adapter.AdvancedProperties);
        output.WriteLine($"{adapter.InterfaceDescription}: "
            + string.Join(' ', adapter.AdvancedProperties.Select(entry => $"{entry.RegistryKeyword}={string.Join(',', entry.RegistryValues)}")));

        var property = adapter.AdvancedProperties.First(entry => entry.RegistryKeyword == AdapterInterventionCatalog.RscIPv4Keyword);
        var original = Assert.Single(property.RegistryValues);
        var candidate = new LatencyOptimizationCandidate
        {
            Kind = LatencySettingKind.AdvancedProperty,
            PropertyName = property.RegistryKeyword,
            OriginalValues = [original],
            DesiredValues = [original == "0" ? "1" : "0"],
            Description = "test",
        };
        var snapshot = candidate.ToSnapshot(adapter);

        // One connection, opened before the first write and used again after each step.
        using var http = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ConnectCallback = async (context, token) =>
            {
                Interlocked.Increment(ref _connections);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(context.DnsEndPoint, token);
                return new NetworkStream(socket, ownsSocket: true);
            },
        }) { Timeout = TimeSpan.FromSeconds(15) };
        async Task AskAsync()
        {
            using var answer = await http.GetAsync("https://1.1.1.1/cdn-cgi/trace");
            await answer.Content.ReadAsStringAsync();
            Assert.True(answer.IsSuccessStatusCode);
        }

        using var hopLimit = new NativeHopLimit(log: output.WriteLine);
        await hopLimit.Set(network.InterfaceIndex, 65);
        Assert.Equal((network.InterfaceIndex, (byte)65), hopLimit.Applied);

        LatencyApplyResult applied;
        LatencyRestoreOutcome restored;
        var ttl = new List<int>();
        try
        {
            ttl.Add(await HopLimitAsync(network.InterfaceIndex));
            await AskAsync();
            applied = await controller.ApplyAsync(adapter, candidate, new AdapterRestartPolicy { UserConsented = true });
            await AskAsync();
            ttl.Add(await HopLimitAsync(network.InterfaceIndex));
            output.WriteLine($"applied: {applied.State}, restarted {applied.RestartPerformed}, {applied.Reason}, "
                + $"link {applied.Operational.LinkUsable}, stored {string.Join(',', applied.Operational.RegistryValues)}, rsc {applied.Operational.RscIPv4Operational}");
        }
        finally
        {
            restored = await controller.RestoreAsync(snapshot);
            output.WriteLine($"restored: {restored} {string.Join(" | ", log)}");
            ttl.Add(await HopLimitAsync(network.InterfaceIndex));
            await hopLimit.Clear();
        }

        await AskAsync();
        output.WriteLine($"restored: connections opened {_connections}, hop limit {string.Join(',', ttl)}");

        Assert.NotEqual(LatencyApplyState.Refused, applied.State);
        Assert.NotEqual(LatencyApplyState.LinkNotRestored, applied.State);
        Assert.Equal(candidate.DesiredValues, applied.Operational.RegistryValues);
        Assert.True(applied.Operational.LinkUsable);
        Assert.Equal(LatencyRestoreOutcome.Restored, restored);
        Assert.False(applied.RestartPerformed);
        Assert.Equal(1, _connections);
        Assert.Equal([65, 65, 65], ttl);
        Assert.Equal(network.InterfaceIndex, NetworkFingerprint.Capture().InterfaceIndex);

        var after = await controller.DetectAsync(NetworkFingerprint.Capture());
        Assert.Equal(original, after!.AdvancedProperties.First(entry => entry.RegistryKeyword == property.RegistryKeyword).RegistryValues.Single());
        Assert.True((await controller.ReadOperationalStateAsync(adapter.AdapterId)).LinkUsable);
    }

    private int _connections;

    private static async Task<int> HopLimitAsync(int interfaceIndex)
    {
        using var shell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "powershell.exe",
            $"-NoProfile -Command \"(Get-NetIPInterface -InterfaceIndex {interfaceIndex} -AddressFamily IPv4 -PolicyStore ActiveStore).CurrentHopLimit\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        var text = await shell.StandardOutput.ReadToEndAsync();
        await shell.WaitForExitAsync();
        return int.Parse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }
}

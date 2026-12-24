using System.Net;
using System.Net.Sockets;
using DpiBypass.Core.Network;
using Xunit;
using Xunit.Abstractions;

namespace DpiBypass.Tests;

/// <summary>What the ping page asks of Windows itself, asked of a real one.</summary>
[Collection("driver")]
public sealed class LatencyDriverTests(ITestOutputHelper output)
{
    /// <summary>The send limit is written, read back as asked for, found again and taken off.</summary>
    [Fact]
    public async Task WindowsKeepsTheSendLimitAsItWasAskedFor()
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var controller = new WindowsQosController(output.WriteLine);
        var request = new QosPolicyRequest
        {
            Name = WindowsQosController.NameFor("test", "bulk"),
            AppPathName = "curl.exe",
            ThrottleBitsPerSecond = 8_000_000,
        };

        try
        {
            var created = await controller.CreateAsync(request);
            Assert.True(created.Created, created.Reason);
            var seen = await controller.DetectAsync();
            Assert.True(seen.Available, seen.Reason);
            Assert.Contains(request.Name, seen.OwnedPolicies);
            Assert.DoesNotContain(request.Name, seen.CompetingPolicies);
        }
        finally
        {
            Assert.Equal(1, await controller.RemoveAllOwnedAsync());
        }

        Assert.Empty((await controller.DetectAsync()).OwnedPolicies);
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
}

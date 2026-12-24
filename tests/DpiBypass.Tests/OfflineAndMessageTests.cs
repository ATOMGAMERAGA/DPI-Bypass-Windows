using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using DpiBypass.Core;
using DpiBypass.Core.Connection;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>What the app does and says when there is no internet to protect.</summary>
public sealed class OfflineAndMessageTests
{
    private static readonly NetworkFingerprint Wired = new() { InterfaceIndex = 7, GatewayAddress = "192.168.1.1" };
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(400);

    [Fact]
    public async Task OneAnswerAmongDeadEndsIsAnInternetConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        // 192.0.2.0/24 is reserved for documentation and answers nobody.
        EndPoint[] targets = [new IPEndPoint(IPAddress.Parse("192.0.2.1"), 443), listener.LocalEndpoint];
        Assert.Equal(InternetState.Online, await InternetCheck.CheckAsync(Wired, targets, TimeSpan.FromSeconds(5), default));

        // Even where no adapter was recognised: dial-up and some VPNs look like that.
        Assert.Equal(InternetState.Online, await InternetCheck.CheckAsync(new(), targets, TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task ARefusalProvesSomebodyIsThere()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var address = closed.LocalEndpoint;
        closed.Stop();

        Assert.Equal(InternetState.Online, await InternetCheck.CheckAsync(Wired, [address], TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task SilenceIsToldApartByWhetherThereIsANetworkAtAll()
    {
        Assert.Equal(InternetState.NoNetwork, await InternetCheck.CheckAsync(new(), [], Budget, default));
        Assert.Equal(InternetState.NoInternet, await InternetCheck.CheckAsync(Wired, [], Budget, default));
    }

    [Fact]
    public async Task NoAdapterIsNotADnsFailure()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"dpibypass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var dns = new DnsConfigurator(folder,
                _ => Task.FromResult<IReadOnlyList<AdapterDnsSnapshot>>([]),
                (_, _, _) => throw new InvalidOperationException("nothing should be written"));

            Assert.False(await dns.ApplyAsync(DnsMode.EncryptedLoopback, false));
            Assert.True(dns.NoActiveAdapter);
            Assert.False(dns.HasPendingRestore);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void WaitingIsCalmSaysSoAndIsLeftByConnecting()
    {
        var flow = new ConnectionFlow();
        Assert.True(flow.TryBeginConnect(out var attempt));
        Assert.True(flow.Report(attempt, ConnectionPhase.WaitingForInternet, InternetCheck.NoNetworkDetail));

        Assert.Equal("İnternet bağlantısı bulunamadı", flow.Current.Title);
        Assert.False(flow.Current.IsFailed);
        Assert.False(flow.Current.IsWorking);

        Assert.True(flow.Report(attempt, ConnectionPhase.CheckingNetwork));
        Assert.True(flow.Report(attempt, ConnectionPhase.Connected));
    }

    [Theory]
    [InlineData("HELPER_START_FAILED")]
    [InlineData("HELPER_START_TIMEOUT")]
    [InlineData("OPERATION_FAILED")]
    [InlineData("SOME_CODE_ADDED_LATER")]
    [InlineData("The system cannot find the file specified.")]
    [InlineData("Exception of type 'System.Exception' was thrown.")]
    [InlineData("")]
    public void NoCodeAndNoEnglishReachesTheWindow(string message)
    {
        var shown = UserMessages.For(new InvalidOperationException(message));

        Assert.DoesNotContain('_', shown);
        if (message.Length > 0) Assert.DoesNotContain(message, shown, StringComparison.Ordinal);
        Assert.Contains("yeniden", shown, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASentenceWrittenForTheUserIsShownAsItIs()
    {
        const string written = "53 numaralı port başka bir program tarafından kullanılıyor.";
        Assert.Equal(written, UserMessages.For(new InvalidOperationException(written)));
        Assert.Equal(UserMessages.PermissionDeclined, UserMessages.For(new Win32Exception(1223)));

        // The driver's own reasons are English and each has something to do about it.
        var said = new[] { 2, 5, 577, 1275, 1753, 4242 }
            .Select(error => UserMessages.For(new WinDivertException(error, "WinDivertOpen failed."))).ToArray();
        Assert.Equal(said.Length, said.Distinct().Count());
        Assert.All(said, sentence => Assert.DoesNotContain("failed", sentence));
        Assert.DoesNotContain(UserMessages.For(new InvalidOperationException("?")), said);
        Assert.Equal(UserMessages.PermissionDeclined, UserMessages.For(new InvalidOperationException("PERMISSION_DECLINED")));
    }
}

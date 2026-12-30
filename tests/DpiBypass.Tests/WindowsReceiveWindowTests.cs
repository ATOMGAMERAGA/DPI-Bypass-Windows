using DpiBypass.Core.Network;
using Xunit;

namespace DpiBypass.Tests;

public sealed class WindowsReceiveWindowTests
{
    [Theory]
    [InlineData(0, 0, ReceiveWindowState.Limited)]
    [InlineData(1, 0, ReceiveWindowState.Limited)]
    [InlineData(2, 0, ReceiveWindowState.Limited)]
    [InlineData(3, 0, ReceiveWindowState.Normal)]
    [InlineData(4, 0, ReceiveWindowState.Normal)]
    [InlineData(0, 1, ReceiveWindowState.Managed)]
    [InlineData(-1, 0, ReceiveWindowState.Unknown)]
    [InlineData(9, 0, ReceiveWindowState.Unknown)]
    public void OnlyALimitTheUserCanRemoveIsReportedAsOne(int level, int source, ReceiveWindowState expected)
        => Assert.Equal(expected, WindowsReceiveWindow.Judge(level, source));

    [Theory]
    [InlineData(3, 0, ReceiveWindowState.Limited)]
    [InlineData(0, 1, ReceiveWindowState.Managed)]
    [InlineData(-1, 0, ReceiveWindowState.Unknown)]
    public void ReceivingSwitchedBackForEveryCardIsALimitToo(int level, int source, ReceiveWindowState expected)
        => Assert.Equal(expected, WindowsReceiveWindow.Judge(level, source, offload: false));
}

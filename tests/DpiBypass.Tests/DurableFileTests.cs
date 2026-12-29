using DpiBypass.Core.Config;
using DpiBypass.Core.Network;
using DpiBypass.Tests.Latency;
using Xunit;

namespace DpiBypass.Tests;

public sealed class DurableFileTests
{
    /// <summary>
    /// Keeps this thread, where awaiting a delay gives it away. With every other test
    /// running, getting one back once took longer than the second the reader waits.
    /// </summary>
    private static void HoldForAMoment() => Thread.Sleep(200);

    [Fact]
    public void WhatIsWrittenIsWhatIsRead()
    {
        using var directory = new TempDirectory();
        var path = directory.File("a.json");

        DurableFile.WriteText(path, "uzun bir önceki içerik");
        DurableFile.WriteText(path, "şöyle");

        Assert.Equal("şöyle", DurableFile.ReadText(path));
        Assert.Equal((byte)0xC5, File.ReadAllBytes(path)[0]); // no byte order mark in front
    }

    /// <summary>
    /// A virus scanner or a backup holds the file for a moment while the app starts. The
    /// app used to go on with defaults, and the next change was saved over the real ones.
    /// </summary>
    [Fact]
    public async Task SettingsThatAreBusyForAMomentAreNotLost()
    {
        using var directory = new TempDirectory();
        var path = directory.File("settings.json");
        var saved = new ConfigStore(path).Load();
        saved.ExtraDomains.Add("ornek.com");
        Assert.True(new ConfigStore(path).Save(saved).Succeeded);

        Task<AppSettings> loading;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            loading = Task.Run(() => new ConfigStore(path).Load());
            HoldForAMoment();
        }

        Assert.Contains("ornek.com", (await loading).ExtraDomains);
    }

    /// <summary>What puts the network card back is worth the same wait.</summary>
    [Fact]
    public async Task TheNetworkCardsOriginalValuesAreReadOnceTheFileIsFree()
    {
        using var directory = new TempDirectory();
        var path = directory.File("latency.json");
        await new LatencySnapshotStore(path).SaveAsync(Fake.Snapshot("ev", Fake.DefaultKeyword));

        Task<LatencyOptimizationSnapshot?> loading;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            loading = Task.Run(() => new LatencySnapshotStore(path).LoadAsync());
            HoldForAMoment();
        }

        Assert.Single((await loading)!.Settings);
    }

    [Fact]
    public void ConnectionsThatEndedMakeRoomForNewOnes()
    {
        var start = DateTimeOffset.UtcNow;
        var flows = Enumerable.Range(1, 8)
            .Select(i => new ObservedFlow
            {
                ProcessId = 1,
                Local = new(System.Net.IPAddress.Parse("192.168.1.2"), 1000 + i),
                Remote = new(System.Net.IPAddress.Parse("203.0.113.5"), 443),
                Protocol = LatencyProtocol.Tcp,
                EstablishedAt = start,
                DeletedAt = i <= 6 ? start.AddSeconds(i) : null,
            })
            .ToDictionary(flow => flow.Key);

        Assert.True(WinDivertFlowObserver.MakeRoom(flows, 9));
        Assert.Equal(8, flows.Count);

        Assert.True(WinDivertFlowObserver.MakeRoom(flows, 8));
        Assert.Equal([1003, 1004, 1005, 1006, 1007, 1008], flows.Values.Select(flow => flow.Local.Port).Order());

        foreach (var ended in flows.Values.Where(flow => !flow.IsOpen).ToList())
        {
            flows[ended.Key] = ended with { DeletedAt = null };
        }

        Assert.False(WinDivertFlowObserver.MakeRoom(flows, 6));
        Assert.Equal(6, flows.Count);
    }
}

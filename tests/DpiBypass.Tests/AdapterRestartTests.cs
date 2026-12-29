using DpiBypass.Core.Network;
using DpiBypass.Tests.Latency;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>What a restart of the network card means for putting its settings back.</summary>
public sealed class AdapterRestartTests
{
    private static readonly AdapterRestartPolicy Consent = new() { UserConsented = true };

    /// <summary>
    /// A driver that needed a restart to take our value keeps running with it until the next
    /// one, whatever the registry says. Only settings that were restarted in are restarted out.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AValueThatTookARestartIsTakenBackWithOne(bool needsRestart)
    {
        var controller = new FakeController { NeedsRestart = needsRestart ? Fake.DefaultKeyword : null };
        var scenario = new LatencyScenario(controller, FakeProbe.Improves(controller, gain: 6));
        scenario.Optimizer.Restart = Consent;

        var result = await scenario.Optimizer.OptimizeAsync(Fake.Network("home"));
        Assert.Equal(LatencyOptimizationStatus.Active, result.Status);
        Assert.Equal(needsRestart, Assert.Single(scenario.Snapshots.Value!.Settings).RestartNeeded);

        var before = controller.RestartsToRestore;
        await scenario.Optimizer.RestoreAsync();

        Assert.Equal(needsRestart ? 1 : 0, controller.RestartsToRestore - before);
        Assert.Null(scenario.Snapshots.Value);
    }

    /// <summary>Several settings of one card come back with one interruption, not one each.</summary>
    [Fact]
    public async Task SettingsOfOneCardShareTheRestart()
    {
        var controller = new FakeController();
        var snapshot = Fake.Snapshot("card", "*EEE");
        var second = Fake.Snapshot("card", "*InterruptModeration").Settings[0];
        var snapshots = new FakeSnapshotStore
        {
            Value = snapshot with
            {
                Settings = [snapshot.Settings[0] with { RestartNeeded = true }, second with { RestartNeeded = true }],
            },
        };

        Assert.True(await new LatencySnapshotRestorer(snapshots, controller, []).RestoreAllAsync());

        Assert.Equal(["*InterruptModeration", "*EEE", "*EEE"], controller.Restored);
        Assert.Equal(1, controller.RestartsToRestore);
        Assert.Null(snapshots.Value);
    }

    /// <summary>The records stay until the restart has worked, or nothing would ask for it again.</summary>
    [Fact]
    public async Task AFailedRestartKeepsTheRecord()
    {
        var snapshot = Fake.Snapshot("card", "*EEE");
        var snapshots = new FakeSnapshotStore
        {
            Value = snapshot with { Settings = [snapshot.Settings[0] with { RestartNeeded = true }] },
        };

        Assert.False(await new LatencySnapshotRestorer(snapshots, new RefusesToRestart(), []).RestoreAllAsync());
        Assert.True(Assert.Single(snapshots.Value!.Settings).RestartNeeded);
    }

    /// <summary>
    /// The network going away and coming back because of our own restart is not a network
    /// change. Believing it was one restarted the measurement, and the card with it, forever.
    /// </summary>
    [Fact]
    public async Task OurOwnRestartIsNotANetworkChange()
    {
        var home = Fake.Network("home");
        var changes = new List<string>();
        var restarts = new OwnAdapterRestarts
        {
            Grace = TimeSpan.FromMilliseconds(80),
            CurrentKey = () => home.Key,
            Capture = () => home,
        };

        await restarts.RunAsync(() =>
        {
            Assert.True(restarts.Explains(Fake.Network("home", online: false), Record));
            return Task.FromResult(0);
        });
        await Task.Delay(500);

        // The watch only hears of the return at its next look, after things have settled.
        Assert.True(restarts.Explains(home, Record));
        Assert.Empty(changes);

        // From then on a change is a change again.
        Assert.False(restarts.Explains(Fake.Network("away"), Record));

        void Record(NetworkFingerprint network) => changes.Add(network.Key);
    }

    /// <summary>Another network after the restart is still acted on, only a little later.</summary>
    [Fact]
    public async Task AnotherNetworkAfterTheRestartIsReported()
    {
        var away = Fake.Network("away");
        var reported = new TaskCompletionSource<string>();
        var restarts = new OwnAdapterRestarts
        {
            Grace = TimeSpan.FromMilliseconds(80),
            CurrentKey = () => Fake.Network("home").Key,
            Capture = () => away,
        };

        await restarts.RunAsync(() =>
        {
            Assert.True(restarts.Explains(away, network => reported.TrySetResult(network.Key)));
            return Task.FromResult(0);
        });

        Assert.Equal(away.Key, await reported.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>A card that did not come back is not restarted again until the user asks.</summary>
    [Fact]
    public async Task ALostLinkEndsTheRestartsUntilTheUserMeasuresAgain()
    {
        var controller = new FakeController { LinkNotRestored = Fake.DefaultKeyword };
        var scenario = new LatencyScenario(controller);
        scenario.Optimizer.Restart = Consent;

        await scenario.Optimizer.OptimizeAsync(Fake.Network("home"));
        Assert.True(controller.RestartPolicies[^1].Allowed);

        await scenario.Optimizer.OptimizeAsync(Fake.Network("away"));
        Assert.False(controller.RestartPolicies[^1].Allowed);

        await scenario.Optimizer.RetestAsync(Fake.Network("away"));
        Assert.True(controller.RestartPolicies[^1].Allowed);
    }

    private sealed class RefusesToRestart : ILatencyAdapterController
    {
        private readonly FakeController _inner = new();

        public Task<AdapterLatencyCapability?> DetectAsync(NetworkFingerprint network, CancellationToken cancellationToken = default)
            => _inner.DetectAsync(network, cancellationToken);

        public Task<LatencyApplyResult> ApplyAsync(
            AdapterLatencyCapability adapter,
            LatencyOptimizationCandidate candidate,
            AdapterRestartPolicy restart,
            CancellationToken cancellationToken = default)
            => _inner.ApplyAsync(adapter, candidate, restart, cancellationToken);

        public Task<LatencyRestoreOutcome> RestoreAsync(LatencySettingSnapshot setting, CancellationToken cancellationToken = default)
            => Task.FromResult(setting.RestartNeeded ? LatencyRestoreOutcome.Failed : LatencyRestoreOutcome.Restored);

        public Task<AdapterOperationalState> ReadOperationalStateAsync(string adapterId, CancellationToken cancellationToken = default)
            => _inner.ReadOperationalStateAsync(adapterId, cancellationToken);
    }
}

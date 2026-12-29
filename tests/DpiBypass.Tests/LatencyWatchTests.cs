using DpiBypass.Core.Network;
using DpiBypass.Tests.Latency;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>What happens when the internet goes away after settings were kept.</summary>
public sealed class LatencyWatchTests
{
    private static readonly LatencyConnectivity Down = new(false, false);

    /// <summary>Holds the wait before the first check, so the test decides when it comes.</summary>
    private sealed class Clock
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SecondWaitReached => _second.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Release() => _first.TrySetResult();

        public Task Delay(TimeSpan wait, CancellationToken token)
        {
            var checks = new LatencyOptimizerOptions().ChecksAfterCommit;
            if (wait == checks[0])
            {
                return _first.Task;
            }

            if (wait == checks[1])
            {
                _second.TrySetResult();
                return Task.Delay(Timeout.Infinite, CancellationToken.None);
            }

            return Task.CompletedTask;
        }
    }

    private static (LatencyScenario Scenario, FakeController Controller, FakeProbe Probe) Build(Clock clock)
    {
        var controller = new FakeController();
        var probe = FakeProbe.Improves(controller, gain: 9);
        return (new LatencyScenario(controller, probe, delay: clock.Delay), controller, probe);
    }

    private static Task<LatencyOptimizationResult> NextResult(LatencyOptimizer optimizer)
    {
        var next = new TaskCompletionSource<LatencyOptimizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        optimizer.Changed += result => next.TrySetResult(result);
        return next.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ASettingIsTakenBackAndLeftAloneWhenTheConnectionReturnsWithoutIt()
    {
        var clock = new Clock();
        var (scenario, controller, probe) = Build(clock);
        Assert.Equal(LatencyOptimizationStatus.Active, (await scenario.Optimizer.OptimizeAsync(Fake.Network("watch"))).Status);
        Assert.NotEmpty(controller.Live);

        probe.BreaksConnectivity = Fake.DefaultKeyword;
        var next = NextResult(scenario.Optimizer);
        clock.Release();
        var result = await next;

        Assert.Empty(controller.Live);
        Assert.Null(scenario.Snapshots.Value);
        Assert.Equal(LatencyOptimizationStatus.NoGain, result.Status);
        Assert.Contains("kendiliğinden geri alındı", result.StatusLine, StringComparison.Ordinal);

        // The same network does not get the setting again.
        await scenario.Optimizer.OptimizeAsync(Fake.Network("watch"));
        Assert.Empty(controller.Live);
        var profile = await scenario.Profiles.FindAsync(Fake.Network("watch").Key, "adapter-watch");
        Assert.Contains(Fake.DefaultKeyword, profile!.RejectedProperties);
    }

    [Fact]
    public async Task ALineThatIsDownByItselfDoesNotBlameTheSetting()
    {
        var clock = new Clock();
        var (scenario, controller, probe) = Build(clock);
        await scenario.Optimizer.OptimizeAsync(Fake.Network("line"));

        probe.Connectivity = Down;
        var next = NextResult(scenario.Optimizer);
        clock.Release();
        var result = await next;

        Assert.Empty(controller.Live);
        Assert.Empty(result.Verdicts);
        var profile = await scenario.Profiles.FindAsync(Fake.Network("line").Key, "adapter-line");
        Assert.DoesNotContain(Fake.DefaultKeyword, profile!.RejectedProperties);
    }

    [Fact]
    public async Task AWorkingConnectionKeepsTheSetting()
    {
        var clock = new Clock();
        var (scenario, controller, _) = Build(clock);
        await scenario.Optimizer.OptimizeAsync(Fake.Network("fine"));

        clock.Release();
        await clock.SecondWaitReached;

        Assert.NotEmpty(controller.Live);
        Assert.Equal(LatencyOptimizationStatus.Active, scenario.Optimizer.Current.Status);
    }
}

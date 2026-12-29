namespace DpiBypass.Core.Network;

/// <summary>
/// Keeps the adapter restarts this feature makes apart from the network really changing.
/// </summary>
/// <remarks>
/// Restarting an adapter takes its network away for a few seconds, and the network watch
/// reports that like any other loss. Taken at its word, the report would cancel the run that
/// made the restart, undo its work with another restart and start again when the network
/// returned - without end. So what the watch says during a restart, and briefly after, is
/// held back and checked against the network that is there once things have settled.
/// </remarks>
internal sealed class OwnAdapterRestarts
{
    private readonly Lock _gate = new();
    private int _running;
    private long _quietUntil = long.MinValue;
    private string? _before;
    private string? _expected;
    private bool _checking;

    /// <summary>How long after a restart the network is given to settle.</summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The network key the watch holds; set once there is a watch.</summary>
    public Func<string?> CurrentKey { get; set; } = () => null;

    public Func<NetworkFingerprint> Capture { get; set; } = NetworkFingerprint.Capture;

    /// <summary>A restart in this session left the adapter without a link.</summary>
    public bool LinkWasLost { get; set; }

    public async Task<T> RunAsync<T>(Func<Task<T>> restart)
    {
        var current = CurrentKey();
        lock (_gate)
        {
            if (!IsQuiet)
            {
                // Still waiting to hear that the network is back: the watch has not caught up.
                _before = _expected ?? current;
            }

            _running++;
        }

        try
        {
            return await restart().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _running--;
                _quietUntil = Environment.TickCount64 + (long)Grace.TotalMilliseconds;
            }
        }
    }

    /// <summary>
    /// Whether a reported change is our own restart. When it may not be, the network is looked
    /// at again after the restart and <paramref name="changed"/> is told if it is another one.
    /// </summary>
    public bool Explains(NetworkFingerprint network, Action<NetworkFingerprint> changed)
    {
        lock (_gate)
        {
            if (!IsQuiet)
            {
                var returned = _expected is not null && string.Equals(_expected, network.Key, StringComparison.Ordinal);
                _expected = null;
                return returned;
            }

            _expected = string.Equals(_before, network.Key, StringComparison.Ordinal) ? null : _before;
            if (!_checking)
            {
                _checking = true;
                _ = Task.Run(() => CheckAsync(changed));
            }

            return true;
        }
    }

    private bool IsQuiet => _running > 0 || Environment.TickCount64 < _quietUntil;

    private async Task CheckAsync(Action<NetworkFingerprint> changed)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(Grace.TotalMilliseconds / 4, 10, 1000)))
                .ConfigureAwait(false);

            lock (_gate)
            {
                if (!IsQuiet)
                {
                    _checking = false;
                    break;
                }
            }
        }

        var now = Capture();
        lock (_gate)
        {
            if (string.Equals(now.Key, _before, StringComparison.Ordinal))
            {
                return;
            }

            _expected = null;
        }

        changed(now);
    }
}

/// <summary>Announces every call that may restart the adapter, and remembers a lost link.</summary>
internal sealed class RestartReportingController(ILatencyAdapterController inner, OwnAdapterRestarts restarts)
    : ILatencyAdapterController
{
    public Task<AdapterLatencyCapability?> DetectAsync(
        NetworkFingerprint network,
        CancellationToken cancellationToken = default)
        => inner.DetectAsync(network, cancellationToken);

    public async Task<LatencyApplyResult> ApplyAsync(
        AdapterLatencyCapability adapter,
        LatencyOptimizationCandidate candidate,
        AdapterRestartPolicy restart,
        CancellationToken cancellationToken = default)
    {
        if (!restart.Allowed || candidate.Kind != LatencySettingKind.AdvancedProperty)
        {
            return await inner.ApplyAsync(adapter, candidate, restart, cancellationToken).ConfigureAwait(false);
        }

        var result = await restarts
            .RunAsync(() => inner.ApplyAsync(adapter, candidate, restart, cancellationToken))
            .ConfigureAwait(false);
        restarts.LinkWasLost |= result.State == LatencyApplyState.LinkNotRestored;
        return result;
    }

    public Task<LatencyRestoreOutcome> RestoreAsync(
        LatencySettingSnapshot setting,
        CancellationToken cancellationToken = default)
        => setting.RestartNeeded
            ? restarts.RunAsync(() => inner.RestoreAsync(setting, cancellationToken))
            : inner.RestoreAsync(setting, cancellationToken);

    public Task<AdapterOperationalState> ReadOperationalStateAsync(
        string adapterId,
        CancellationToken cancellationToken = default)
        => inner.ReadOperationalStateAsync(adapterId, cancellationToken);
}

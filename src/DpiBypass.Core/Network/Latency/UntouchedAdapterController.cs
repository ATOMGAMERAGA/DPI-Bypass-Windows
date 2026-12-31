namespace DpiBypass.Core.Network;

/// <summary>
/// Finds nothing to change on any network card.
/// </summary>
/// <remarks>
/// For a Store copy: a card's settings outlive the app, and a package that Windows removes
/// gets no moment to put them back. Values that a copy from Setup left behind still are.
/// </remarks>
internal sealed class UntouchedAdapterController(ILatencyAdapterController real) : ILatencyAdapterController
{
    public Task<AdapterLatencyCapability?> DetectAsync(NetworkFingerprint network, CancellationToken cancellationToken = default)
        => Task.FromResult<AdapterLatencyCapability?>(null);

    public Task<LatencyApplyResult> ApplyAsync(
        AdapterLatencyCapability adapter,
        LatencyOptimizationCandidate candidate,
        AdapterRestartPolicy restart,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new LatencyApplyResult { State = LatencyApplyState.NotVerified, Reason = "Store sürümü ağ kartı ayarlarını değiştirmez." });

    public Task<LatencyRestoreOutcome> RestoreAsync(LatencySettingSnapshot setting, CancellationToken cancellationToken = default)
        => real.RestoreAsync(setting, cancellationToken);

    public Task<AdapterOperationalState> ReadOperationalStateAsync(string adapterId, CancellationToken cancellationToken = default)
        => real.ReadOperationalStateAsync(adapterId, cancellationToken);
}

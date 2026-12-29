namespace DpiBypass.Core.Network;

/// <summary>
/// Undoes everything a run recorded, from the snapshot file alone.
/// </summary>
/// <remarks>
/// <para>
/// The snapshot is the whole contract: whatever is in it was changed, whatever is not
/// was not. Recovery therefore never asks the live system what it thinks should be true,
/// and never depends on the objects that made the changes still existing - the machine
/// that needs recovering is usually the one that crashed.
/// </para>
/// <para>
/// Resources are undone before adapter settings, and each list in reverse order. A QoS
/// policy that depends on an adapter still being configured a certain way is removed
/// while that is still true, and the adapter is walked backwards so the last write is
/// the first thing put back.
/// </para>
/// </remarks>
public sealed class LatencySnapshotRestorer
{
    private readonly ILatencySnapshotStore _snapshots;
    private readonly ILatencyAdapterController _controller;
    private readonly IReadOnlyList<ILatencyResourceRestorer> _restorers;

    // The originals of adapters that were not there when it was their turn. An unplugged
    // USB card is not in anybody's way: its rows wait here for its return, and the card
    // that is in use can be worked on meanwhile.
    private readonly ILatencySnapshotStore? _absent;
    private readonly Action<string>? _log;

    public LatencySnapshotRestorer(
        ILatencySnapshotStore snapshots,
        ILatencyAdapterController controller,
        IReadOnlyList<ILatencyResourceRestorer>? restorers = null,
        Action<string>? log = null,
        ILatencySnapshotStore? absent = null)
    {
        _absent = absent;
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _restorers = restorers ?? [];
        _log = log;
    }

    /// <summary>True when nothing is left changed; false leaves the snapshot for next time.</summary>
    public async Task<bool> RestoreAllAsync(CancellationToken cancellationToken = default)
    {
        var current = await _snapshots.LoadAsync(cancellationToken).ConfigureAwait(false);
        var waiting = _absent is null ? null : await _absent.LoadAsync(cancellationToken).ConfigureAwait(false);
        if ((current ?? waiting) is not { } snapshot)
        {
            return true;
        }

        // Older rows first, so that walking backwards ends on the value that was there
        // before this application ever touched the adapter.
        List<LatencySettingSnapshot> settings = [.. waiting?.Settings ?? [], .. current?.Settings ?? []];
        var stillAway = new List<LatencySettingSnapshot>();
        var away = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var unresolvedResources = new List<LatencyResourceSnapshot>();
        foreach (var resource in (current?.Resources ?? []).AsEnumerable().Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!await RestoreResourceAsync(resource, cancellationToken).ConfigureAwait(false))
            {
                unresolvedResources.Insert(0, resource);
            }
        }

        // One restart puts every value of an adapter back in effect, so the originals are all
        // written first and the restart is left for the end.
        var restarts = new Dictionary<string, List<LatencySettingSnapshot>>(StringComparer.OrdinalIgnoreCase);
        var unresolvedSettings = new List<LatencySettingSnapshot>();
        foreach (var setting in settings.AsEnumerable().Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (away.Contains(setting.AdapterId))
            {
                stillAway.Insert(0, setting);
                continue;
            }

            var outcome = await RestoreSettingAsync(setting with { RestartNeeded = false }, cancellationToken)
                .ConfigureAwait(false);

            if (outcome == LatencyRestoreOutcome.MissingAdapter && _absent is not null)
            {
                _log?.Invoke($"latency.rollback: '{setting.AdapterName}' takılı değil; özgün ayarları takılınca geri yüklenecek.");
                away.Add(setting.AdapterId);
                stillAway.Insert(0, setting);
            }
            else if (!IsTerminal(outcome))
            {
                // Added at the front to preserve original apply order in the retained file.
                unresolvedSettings.Insert(0, setting);
            }
            else if (setting.RestartNeeded && outcome != LatencyRestoreOutcome.MissingProperty)
            {
                if (!restarts.TryGetValue(setting.AdapterId, out var waitingForRestart))
                {
                    restarts[setting.AdapterId] = waitingForRestart = [];
                }

                waitingForRestart.Insert(0, setting);
            }
        }

        foreach (var written in restarts.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The oldest row: its value is the one that was there before this application.
            if (!IsTerminal(await RestoreSettingAsync(written[0], cancellationToken).ConfigureAwait(false)))
            {
                unresolvedSettings.InsertRange(0, written);
            }
        }

        // Kept before the main record is touched: a crash between the two repeats a
        // restore, and never loses a value.
        if (_absent is not null && stillAway.Count > 0)
        {
            await _absent.SaveAsync(
                snapshot with
                {
                    Settings = [.. stillAway.DistinctBy(entry => (entry.AdapterId.ToUpperInvariant(), entry.PropertyName.ToUpperInvariant()))],
                    Resources = [],
                },
                cancellationToken).ConfigureAwait(false);
        }
        else if (waiting is not null)
        {
            await _absent!.ClearAsync(cancellationToken).ConfigureAwait(false);
        }

        if (unresolvedSettings.Count == 0 && unresolvedResources.Count == 0)
        {
            await _snapshots.ClearAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        // One resource refusing to come back must not strand the ones that already did:
        // the file is rewritten with only what is still outstanding.
        await _snapshots.SaveAsync(
            snapshot with
            {
                Settings = unresolvedSettings,
                Resources = unresolvedResources,
                State = LatencyTransactionState.CandidateApplied,
                PendingProperty = unresolvedSettings.Count > 0
                    ? unresolvedSettings[0].PropertyName
                    : unresolvedResources.FirstOrDefault()?.TargetId,
            },
            cancellationToken).ConfigureAwait(false);

        return false;
    }

    private async Task<LatencyRestoreOutcome> RestoreSettingAsync(
        LatencySettingSnapshot setting,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _controller.RestoreAsync(setting, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.rollback.failed: '{setting.PropertyName}' ({ex.Message}).");
            return LatencyRestoreOutcome.Failed;
        }
    }

    private async Task<bool> RestoreResourceAsync(
        LatencyResourceSnapshot resource,
        CancellationToken cancellationToken)
    {
        var restorer = _restorers.FirstOrDefault(entry => entry.CanRestore(resource.Kind));
        if (restorer is null)
        {
            // Nothing here can undo it, and pretending otherwise would drop the record
            // of a change that is still in place.
            _log?.Invoke($"latency.rollback.failed: '{resource.TargetId}' için geri yükleyici yok.");
            return false;
        }

        try
        {
            var outcome = await restorer.RestoreAsync(resource, cancellationToken).ConfigureAwait(false);
            return IsTerminal(outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"latency.rollback.failed: '{resource.TargetId}' ({ex.Message}).");
            return false;
        }
    }

    public static bool IsTerminal(LatencyRestoreOutcome outcome) => outcome is
        LatencyRestoreOutcome.Restored
        or LatencyRestoreOutcome.AlreadyOriginal
        or LatencyRestoreOutcome.MissingProperty;
}

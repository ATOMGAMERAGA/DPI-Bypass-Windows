using System.Text.Json;
using System.Text.Json.Serialization;
using DpiBypass.Core.Config;
using DpiBypass.Core.Logging;

namespace DpiBypass.Core.Network;

public interface ILatencySnapshotStore
{
    Task<LatencyOptimizationSnapshot?> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(LatencyOptimizationSnapshot snapshot, CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Crash-safe record of every persistent NIC value touched by latency mode.
/// </summary>
public sealed class LatencySnapshotStore : ILatencySnapshotStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly Lock _gate = new();

    public LatencySnapshotStore(string? path = null) => _path = path ?? AppPaths.LatencySnapshotFile;

    public Task<LatencyOptimizationSnapshot?> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!File.Exists(_path))
            {
                return Task.FromResult<LatencyOptimizationSnapshot?>(null);
            }

            try
            {
                return Task.FromResult<LatencyOptimizationSnapshot?>(JsonSerializer.Deserialize<LatencyOptimizationSnapshot>(DurableFile.ReadText(_path), Options)
                    ?? throw new JsonException("The file is empty."));
            }
            catch (JsonException ex)
            {
                // Nothing in it can be read, today or tomorrow. Left where it is, it would
                // end every later run before it began.
                AppLog.Warning($"latency.snapshot: okunamayan geri alma kaydı kenara ayrıldı ({ex.Message}).");
                File.Move(_path, _path + ".unreadable", overwrite: true);
                return Task.FromResult<LatencyOptimizationSnapshot?>(null);
            }
        }
    }

    public Task SaveAsync(LatencyOptimizationSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("Gecikme anlık görüntüsü için klasör belirlenemedi.");
            Directory.CreateDirectory(directory);

            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot, Options));

            // Flush the file contents before the atomic rename/replace. A crash can
            // leave the old complete snapshot or the new complete snapshot, never a
            // half-written JSON document that prevents recovery.
            using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_path))
            {
                File.Replace(temporary, _path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporary, _path);
            }
        }

        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }

            var temporary = _path + ".tmp";
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return Task.CompletedTask;
    }
}

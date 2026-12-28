namespace Waymark.Cache;

/// <summary>
/// Configures snapshot recovery resource limits and clock behavior.
/// </summary>
public sealed class SnapshotLoadOptions
{
    /// <summary>
    /// Gets or initializes the capacity for an empty cache when the snapshot is absent.
    /// </summary>
    public long DefaultCapacityBytes { get; init; } =
        InMemoryKeyValueCache.DefaultCapacityBytes;

    /// <summary>
    /// Gets or initializes the maximum permitted snapshot file size in bytes.
    /// </summary>
    public long MaxSnapshotBytes { get; init; } =
        InMemorySnapshotStore.DefaultMaxSnapshotBytes;

    /// <summary>
    /// Gets or initializes the maximum cache capacity a snapshot may record.
    /// </summary>
    public long MaxRestoredCapacityBytes { get; init; } =
        InMemorySnapshotStore.DefaultMaxRestoredCapacityBytes;

    /// <summary>
    /// Gets or initializes the wall and monotonic clock used during recovery.
    /// </summary>
    public TimeProvider? TimeProvider { get; init; }
}

namespace Waymark.Cache;

/// <summary>
/// Configures limits for snapshots produced by the snapshot store.
/// </summary>
public sealed class SnapshotSaveOptions
{
    /// <summary>
    /// Gets or initializes the maximum permitted snapshot file size in bytes.
    /// </summary>
    public long MaxSnapshotBytes { get; init; } =
        InMemorySnapshotStore.DefaultMaxSnapshotBytes;

    /// <summary>
    /// Gets or initializes the maximum recorded capacity permitted for recovery.
    /// </summary>
    public long MaxRestoredCapacityBytes { get; init; } =
        InMemorySnapshotStore.DefaultMaxRestoredCapacityBytes;
}

namespace Waymark.Cache;

/// <summary>Indicates that a snapshot cannot be recovered safely.</summary>
public sealed class CacheSnapshotException : IOException
{
    /// <summary>
    /// Initializes an exception for a snapshot that exceeds its configured limit.
    /// </summary>
    public CacheSnapshotException(long snapshotSizeBytes, long maxSnapshotBytes)
        : base(
            $"The snapshot is {snapshotSizeBytes} bytes, which exceeds the " +
            $"{maxSnapshotBytes}-byte recovery limit.")
    {
        SnapshotSizeBytes = snapshotSizeBytes;
        MaxSnapshotBytes = maxSnapshotBytes;
    }

    /// <summary>Initializes an exception with a description of the failure.</summary>
    public CacheSnapshotException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception with an underlying cause.</summary>
    public CacheSnapshotException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Gets the snapshot size for a resource-limit failure, or <see langword="null"/>.
    /// </summary>
    public long? SnapshotSizeBytes { get; }

    /// <summary>
    /// Gets the configured snapshot limit for a resource-limit failure, or
    /// <see langword="null"/>.
    /// </summary>
    public long? MaxSnapshotBytes { get; }
}

namespace Waymark.Cache;

/// <summary>
/// The exception thrown when one cache entry is larger than the cache's total
/// payload-byte capacity.
/// </summary>
public sealed class CacheEntryTooLargeException : InvalidOperationException
{
    /// <summary>
    /// Initializes an exception describing an entry that cannot fit.
    /// </summary>
    /// <param name="entrySizeBytes">The payload size of the rejected entry.</param>
    /// <param name="capacityBytes">The cache's total payload-byte capacity.</param>
    public CacheEntryTooLargeException(long entrySizeBytes, long capacityBytes)
        : base(
            $"The cache entry requires {entrySizeBytes} payload bytes, " +
            $"which exceeds the configured capacity of {capacityBytes} bytes.")
    {
        EntrySizeBytes = entrySizeBytes;
        CapacityBytes = capacityBytes;
    }

    /// <summary>
    /// Gets the payload size of the rejected entry.
    /// </summary>
    public long EntrySizeBytes { get; }

    /// <summary>
    /// Gets the cache's configured payload-byte capacity.
    /// </summary>
    public long CapacityBytes { get; }
}

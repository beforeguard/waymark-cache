namespace Waymark.Cache;

/// <summary>
/// Provides a thread-safe, process-local cache with lazy expiration and
/// least-recently-used eviction.
/// </summary>
public sealed class InMemoryKeyValueCache : IKeyValueCache
{
    /// <summary>
    /// The payload-byte capacity used by constructors without an explicit limit.
    /// </summary>
    public const long DefaultCapacityBytes = 64 * 1024 * 1024;

    /// <summary>
    /// The maximum key length in UTF-8 bytes.
    /// </summary>
    public const int MaxKeyLengthBytes = 1024;

    private readonly object operationLock = new();
    private readonly Dictionary<string, CacheEntry> values =
        new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> leastRecentlyUsed = new();
    private readonly TimeProvider timeProvider;
    private readonly long timestampOrigin;
    private long accountedBytes;

    /// <summary>
    /// Initializes a cache using the system monotonic clock.
    /// </summary>
    public InMemoryKeyValueCache()
        : this(DefaultCapacityBytes, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a cache with an explicit payload-byte capacity.
    /// </summary>
    /// <param name="capacityBytes">The positive payload-byte capacity.</param>
    public InMemoryKeyValueCache(long capacityBytes)
        : this(capacityBytes, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a cache using the specified monotonic time provider.
    /// </summary>
    /// <param name="timeProvider">The provider of monotonic timestamps.</param>
    public InMemoryKeyValueCache(TimeProvider timeProvider)
        : this(DefaultCapacityBytes, timeProvider)
    {
    }

    /// <summary>
    /// Initializes a cache with an explicit payload-byte capacity and monotonic
    /// time provider.
    /// </summary>
    /// <param name="capacityBytes">The positive payload-byte capacity.</param>
    /// <param name="timeProvider">The provider of monotonic timestamps.</param>
    public InMemoryKeyValueCache(long capacityBytes, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (capacityBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacityBytes),
                capacityBytes,
                "The cache capacity must be greater than zero.");
        }

        CapacityBytes = capacityBytes;
        this.timeProvider = timeProvider;
        timestampOrigin = timeProvider.GetTimestamp();
    }

    /// <summary>
    /// Gets the configured logical payload-byte capacity.
    /// </summary>
    public long CapacityBytes { get; }

    /// <summary>
    /// Gets the current accounted payload bytes.
    /// </summary>
    public long AccountedBytes
    {
        get
        {
            lock (operationLock)
            {
                return accountedBytes;
            }
        }
    }

    /// <inheritdoc />
    public Task<CacheLookupResult> GetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CacheKey.Validate(key);

        lock (operationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!values.TryGetValue(key, out var entry))
            {
                return Task.FromResult(CacheLookupResult.Missing);
            }

            if (entry.ExpiresAtTicks is decimal deadline &&
                GetMonotonicTicks() >= deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Remove(entry);
                return Task.FromResult(CacheLookupResult.Missing);
            }

            byte[] result = (byte[])entry.Value.Clone();
            cancellationToken.ThrowIfCancellationRequested();
            Touch(entry);

            return Task.FromResult(
                CacheLookupResult.FromValue(result));
        }
    }

    /// <inheritdoc />
    public Task PutAsync(
        string key,
        byte[] value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int keyLengthBytes = CacheKey.Validate(key);
        ArgumentNullException.ThrowIfNull(value);

        return PutCore(key, keyLengthBytes, value, null, cancellationToken);
    }

    /// <inheritdoc />
    public Task PutAsync(
        string key,
        byte[] value,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int keyLengthBytes = CacheKey.Validate(key);
        ArgumentNullException.ThrowIfNull(value);

        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttl),
                ttl,
                "The time-to-live must be greater than zero.");
        }

        return PutCore(key, keyLengthBytes, value, ttl, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CacheKey.Validate(key);

        lock (operationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!values.TryGetValue(key, out var entry))
            {
                return Task.FromResult(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Remove(entry);
            return Task.FromResult(true);
        }
    }

    internal SnapshotState CaptureSnapshot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (operationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset capturedAt = timeProvider.GetUtcNow();
            decimal now = GetMonotonicTicks();
            List<SnapshotEntry> entries = new(values.Count);
            foreach (CacheEntry entry in leastRecentlyUsed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.ExpiresAtTicks is decimal deadline && deadline <= now)
                {
                    continue;
                }

                long? remainingTicks = entry.ExpiresAtTicks is decimal expiration
                    ? decimal.ToInt64(expiration - now)
                    : null;
                entries.Add(new SnapshotEntry(entry.Key, entry.Value, remainingTicks));
            }

            return new SnapshotState(CapacityBytes, capturedAt, entries);
        }
    }

    internal static InMemoryKeyValueCache RestoreSnapshot(
        SnapshotState snapshot,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cache = new InMemoryKeyValueCache(snapshot.CapacityBytes, timeProvider);
        decimal now = cache.GetMonotonicTicks();
        DateTimeOffset recoveredAt = timeProvider.GetUtcNow();
        if (recoveredAt < snapshot.CapturedAt)
        {
            throw new CacheSnapshotException(
                "The recovery clock is earlier than the snapshot capture time.");
        }

        long elapsedTicks = (recoveredAt - snapshot.CapturedAt).Ticks;
        foreach (SnapshotEntry entry in snapshot.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.RemainingTtlTicks is long remaining && remaining <= elapsedTicks)
            {
                continue;
            }

            decimal? deadline = entry.RemainingTtlTicks is long ttl
                ? now + (ttl - elapsedTicks)
                : null;
            long size = CacheKey.Validate(entry.Key) + (long)entry.Value.Length;
            CacheEntry restored = new(entry.Key, entry.Value, deadline, size);
            cache.values.Add(entry.Key, restored);
            cache.leastRecentlyUsed.AddLast(restored.RecencyNode);
            cache.accountedBytes += size;
        }

        return cache;
    }

    internal sealed record SnapshotEntry(string Key, byte[] Value, long? RemainingTtlTicks);

    internal sealed record SnapshotState(
        long CapacityBytes,
        DateTimeOffset CapturedAt,
        IReadOnlyList<SnapshotEntry> Entries);

    private Task PutCore(
        string key,
        int keyLengthBytes,
        byte[] value,
        TimeSpan? ttl,
        CancellationToken cancellationToken)
    {
        long entrySizeBytes = keyLengthBytes + (long)value.LongLength;
        if (entrySizeBytes > CapacityBytes)
        {
            throw new CacheEntryTooLargeException(entrySizeBytes, CapacityBytes);
        }

        byte[] storedValue = (byte[])value.Clone();

        lock (operationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            values.TryGetValue(key, out var existing);
            long projectedAccountedBytes = accountedBytes;
            if (existing is not null)
            {
                projectedAccountedBytes -= existing.SizeBytes;
            }

            decimal? nowTicks =
                ttl is not null ||
                ExceedsCapacity(projectedAccountedBytes, entrySizeBytes)
                    ? GetMonotonicTicks()
                    : null;
            decimal? expiresAtTicks = ttl is TimeSpan duration
                ? nowTicks!.Value + duration.Ticks
                : null;
            CacheEntry newEntry = new(key, storedValue, expiresAtTicks, entrySizeBytes);
            HashSet<CacheEntry> entriesToRemove = [];

            cancellationToken.ThrowIfCancellationRequested();
            if (existing is not null)
            {
                entriesToRemove.Add(existing);
            }

            if (nowTicks is decimal timestamp)
            {
                PlanExpiredRemovals(
                    timestamp,
                    entrySizeBytes,
                    ref projectedAccountedBytes,
                    entriesToRemove);
            }

            PlanLiveRemovals(
                entrySizeBytes,
                ref projectedAccountedBytes,
                entriesToRemove);

            cancellationToken.ThrowIfCancellationRequested();
            foreach (CacheEntry entry in entriesToRemove)
            {
                Remove(entry);
            }

            values.Add(key, newEntry);
            leastRecentlyUsed.AddLast(newEntry.RecencyNode);
            accountedBytes += entrySizeBytes;

            return Task.CompletedTask;
        }
    }

    private void PlanExpiredRemovals(
        decimal nowTicks,
        long incomingEntrySizeBytes,
        ref long projectedAccountedBytes,
        HashSet<CacheEntry> entriesToRemove)
    {
        LinkedListNode<CacheEntry>? node = leastRecentlyUsed.First;
        while (
            node is not null &&
            ExceedsCapacity(projectedAccountedBytes, incomingEntrySizeBytes))
        {
            CacheEntry entry = node.Value;
            if (
                !entriesToRemove.Contains(entry) &&
                entry.ExpiresAtTicks is decimal deadline &&
                nowTicks >= deadline)
            {
                entriesToRemove.Add(entry);
                projectedAccountedBytes -= entry.SizeBytes;
            }

            node = node.Next;
        }
    }

    private void PlanLiveRemovals(
        long incomingEntrySizeBytes,
        ref long projectedAccountedBytes,
        HashSet<CacheEntry> entriesToRemove)
    {
        LinkedListNode<CacheEntry>? node = leastRecentlyUsed.First;
        while (
            node is not null &&
            ExceedsCapacity(projectedAccountedBytes, incomingEntrySizeBytes))
        {
            CacheEntry entry = node.Value;
            if (entriesToRemove.Add(entry))
            {
                projectedAccountedBytes -= entry.SizeBytes;
            }

            node = node.Next;
        }
    }

    private bool ExceedsCapacity(long accountedBytes, long incomingEntrySizeBytes) =>
        accountedBytes > CapacityBytes - incomingEntrySizeBytes;

    private void Touch(CacheEntry entry)
    {
        leastRecentlyUsed.Remove(entry.RecencyNode);
        leastRecentlyUsed.AddLast(entry.RecencyNode);
    }

    private void Remove(CacheEntry entry)
    {
        values.Remove(entry.Key);
        leastRecentlyUsed.Remove(entry.RecencyNode);
        accountedBytes -= entry.SizeBytes;
    }

    private decimal GetMonotonicTicks() =>
        timeProvider.GetElapsedTime(
            timestampOrigin,
            timeProvider.GetTimestamp()).Ticks;

    private sealed class CacheEntry
    {
        public CacheEntry(
            string key,
            byte[] value,
            decimal? expiresAtTicks,
            long sizeBytes)
        {
            Key = key;
            Value = value;
            ExpiresAtTicks = expiresAtTicks;
            SizeBytes = sizeBytes;
            RecencyNode = new LinkedListNode<CacheEntry>(this);
        }

        public string Key { get; }

        public byte[] Value { get; }

        public decimal? ExpiresAtTicks { get; }

        public long SizeBytes { get; }

        public LinkedListNode<CacheEntry> RecencyNode { get; }
    }
}

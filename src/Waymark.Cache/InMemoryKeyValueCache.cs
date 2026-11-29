namespace Waymark.Cache;

/// <summary>
/// Provides a thread-safe, process-local cache with lazy expiration and no
/// persistence or eviction.
/// </summary>
public sealed class InMemoryKeyValueCache : IKeyValueCache
{
    private readonly object operationLock = new();
    private readonly Dictionary<string, CacheEntry> values =
        new(StringComparer.Ordinal);
    private readonly TimeProvider timeProvider;
    private readonly long timestampOrigin;

    /// <summary>
    /// Initializes a cache using the system monotonic clock.
    /// </summary>
    public InMemoryKeyValueCache()
        : this(TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a cache using the specified monotonic time provider.
    /// </summary>
    /// <param name="timeProvider">The provider of monotonic timestamps.</param>
    public InMemoryKeyValueCache(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        this.timeProvider = timeProvider;
        timestampOrigin = timeProvider.GetTimestamp();
    }

    /// <inheritdoc />
    public Task<CacheLookupResult> GetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(key);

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
                values.Remove(key);
                return Task.FromResult(CacheLookupResult.Missing);
            }

            return Task.FromResult(
                CacheLookupResult.FromValue((byte[])entry.Value.Clone()));
        }
    }

    /// <inheritdoc />
    public Task PutAsync(
        string key,
        byte[] value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);

        return PutCore(key, (byte[])value.Clone(), null, cancellationToken);
    }

    /// <inheritdoc />
    public Task PutAsync(
        string key,
        byte[] value,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);

        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttl),
                ttl,
                "The time-to-live must be greater than zero.");
        }

        return PutCore(key, (byte[])value.Clone(), ttl, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (operationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(values.Remove(key));
        }
    }

    private Task PutCore(
        string key,
        byte[] storedValue,
        TimeSpan? ttl,
        CancellationToken cancellationToken)
    {
        lock (operationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            decimal? expiresAtTicks = ttl is TimeSpan duration
                ? GetMonotonicTicks() + duration.Ticks
                : null;

            values[key] = new CacheEntry(storedValue, expiresAtTicks);
            return Task.CompletedTask;
        }
    }

    private decimal GetMonotonicTicks() =>
        timeProvider.GetElapsedTime(
            timestampOrigin,
            timeProvider.GetTimestamp()).Ticks;

    private sealed record CacheEntry(byte[] Value, decimal? ExpiresAtTicks);
}

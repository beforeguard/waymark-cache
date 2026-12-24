namespace Waymark.Cache;

/// <summary>
/// Defines the single-node byte-oriented cache contract.
/// </summary>
/// <remarks>
/// Keys use exact ordinal comparison, are not Unicode-normalized, must contain
/// a non-whitespace character, and cannot exceed
/// <see cref="InMemoryKeyValueCache.MaxKeyLengthBytes"/> UTF-8 bytes. Control,
/// format, line-separator, and paragraph-separator characters are not accepted.
/// </remarks>
public interface IKeyValueCache
{
    /// <summary>
    /// Looks up a value by key and makes a found live entry most recently used.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is
    /// <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> violates the
    /// documented key length, whitespace, Unicode, or character policy.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/>
    /// is canceled.</exception>
    Task<CacheLookupResult> GetAsync(
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a copy of a value for a key without expiration, replacing any
    /// current value and expiration policy, and making the entry most recently
    /// used. If necessary, expired entries are reclaimed before the least
    /// recently used live entries are evicted.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or
    /// <paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> violates the
    /// documented key length, whitespace, Unicode, or character policy.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/>
    /// is canceled.</exception>
    /// <exception cref="CacheEntryTooLargeException">The key and value payload is
    /// larger than the cache's configured capacity.</exception>
    Task PutAsync(
        string key,
        byte[] value,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a copy of a value for a key with a relative time-to-live, replacing
    /// any current value and expiration policy, and making the entry most recently
    /// used. If necessary, expired entries are reclaimed before the least
    /// recently used live entries are evicted.
    /// </summary>
    /// <remarks>
    /// The value is expired when the current monotonic time is greater than or
    /// equal to the absolute deadline calculated from the write time and
    /// <paramref name="ttl"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or
    /// <paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> violates the
    /// documented key length, whitespace, Unicode, or character policy.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ttl"/> is zero
    /// or negative.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/>
    /// is canceled.</exception>
    /// <exception cref="CacheEntryTooLargeException">The key and value payload is
    /// larger than the cache's configured capacity.</exception>
    Task PutAsync(
        string key,
        byte[] value,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the value for a key and reports whether a value existed.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is
    /// <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> violates the
    /// documented key length, whitespace, Unicode, or character policy.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/>
    /// is canceled.</exception>
    Task<bool> DeleteAsync(
        string key,
        CancellationToken cancellationToken = default);
}

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Waymark.Cache;

/// <summary>
/// Saves and recovers explicitly requested, point-in-time cache snapshots.
/// Saves through the same instance are serialized.
/// </summary>
public sealed class InMemorySnapshotStore : IDisposable
{
    /// <summary>
    /// The default maximum snapshot file size used when saving or recovering.
    /// </summary>
    public const long DefaultMaxSnapshotBytes = 128 * 1024 * 1024;

    /// <summary>
    /// The default maximum cache capacity recorded in a recovered snapshot.
    /// </summary>
    public const long DefaultMaxRestoredCapacityBytes = 128 * 1024 * 1024;

    private const int Version = 1;
    private const int DigestLength = 32;
    private const int MinimumEntryLength = 17;
    private static readonly byte[] Magic = "WAYCACHE"u8.ToArray();
    private readonly SemaphoreSlim saveGate = new(1, 1);

    /// <summary>
    /// Saves a point-in-time view without modifying the cache. Cancellation
    /// before publication leaves the previous snapshot unchanged.
    /// </summary>
    public async Task SaveAsync(
        InMemoryKeyValueCache cache,
        string path,
        CancellationToken cancellationToken = default) =>
        await SaveAsync(
            cache,
            path,
            new SnapshotSaveOptions(),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Saves a point-in-time view subject to the supplied snapshot limits.
    /// Cancellation before publication leaves the previous snapshot unchanged.
    /// </summary>
    public async Task SaveAsync(
        InMemoryKeyValueCache cache,
        string path,
        SnapshotSaveOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxSnapshotBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxRestoredCapacityBytes);
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("The snapshot path must have a directory.", nameof(path));

        await saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InMemoryKeyValueCache.SnapshotState snapshot = cache.CaptureSnapshot(cancellationToken);
            long snapshotSize = GetSnapshotSize(
                snapshot,
                options.MaxSnapshotBytes,
                options.MaxRestoredCapacityBytes,
                cancellationToken);
            string temporaryPath = Path.Combine(directory, $".waymark-{Guid.NewGuid():N}.tmp");
            bool temporaryCreated = false;
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    65536, FileOptions.Asynchronous))
                {
                    temporaryCreated = true;
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    {
                        WriteSnapshot(writer, snapshot, cancellationToken);
                        writer.Flush();
                    }

                    long payloadLength = stream.Position;
                    if (payloadLength + DigestLength != snapshotSize)
                    {
                        throw new InvalidOperationException(
                            "The snapshot size changed after capture.");
                    }

                    stream.Position = 0;
                    byte[] digest = await ComputeDigestAsync(
                        stream, payloadLength, cancellationToken).ConfigureAwait(false);
                    await stream.WriteAsync(digest, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Flush(flushToDisk: true);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryPath, fullPath, overwrite: true);
                temporaryCreated = false;
            }
            finally
            {
                if (temporaryCreated)
                {
                    File.Delete(temporaryPath);
                }
            }
        }
        finally
        {
            saveGate.Release();
        }
    }

    /// <summary>
    /// Loads a snapshot or creates an empty cache when the file is absent.
    /// Existing snapshots retain their recorded capacity.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Load and save are provided by the same snapshot store API.")]
    public async Task<InMemoryKeyValueCache> LoadAsync(
        string path,
        long capacityBytes = InMemoryKeyValueCache.DefaultCapacityBytes,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default) =>
        await LoadAsync(
            path,
            new SnapshotLoadOptions
            {
                DefaultCapacityBytes = capacityBytes,
                TimeProvider = timeProvider,
            },
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Loads a snapshot subject to the supplied recovery limits, or creates an
    /// empty cache when the file is absent.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Load and save are provided by the same snapshot store API.")]
    public async Task<InMemoryKeyValueCache> LoadAsync(
        string path,
        SnapshotLoadOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.DefaultCapacityBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxSnapshotBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxRestoredCapacityBytes);
        TimeProvider clock = options.TimeProvider ?? TimeProvider.System;

        FileStream stream;
        try
        {
            stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous);
        }
        catch (FileNotFoundException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new InMemoryKeyValueCache(options.DefaultCapacityBytes, clock);
        }
        catch (DirectoryNotFoundException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new InMemoryKeyValueCache(options.DefaultCapacityBytes, clock);
        }

        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > options.MaxSnapshotBytes)
            {
                throw new CacheSnapshotException(stream.Length, options.MaxSnapshotBytes);
            }

            long payloadLength = stream.Length - DigestLength;
            if (payloadLength < Magic.Length + (3 * sizeof(int)) + (2 * sizeof(long)))
            {
                throw new CacheSnapshotException("The snapshot is truncated.");
            }

            byte[] calculated = await ComputeDigestAsync(
                stream, payloadLength, cancellationToken).ConfigureAwait(false);
            byte[] stored = new byte[DigestLength];
            try
            {
                await stream.ReadExactlyAsync(stored, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException exception)
            {
                throw new CacheSnapshotException("The snapshot is truncated.", exception);
            }

            if (!CryptographicOperations.FixedTimeEquals(calculated, stored))
            {
                throw new CacheSnapshotException("The snapshot integrity check failed.");
            }

            stream.Position = 0;
            InMemoryKeyValueCache.SnapshotState snapshot;
            try
            {
                snapshot = ReadSnapshot(
                    stream,
                    payloadLength,
                    options.MaxRestoredCapacityBytes,
                    cancellationToken);
            }
            catch (EndOfStreamException exception)
            {
                throw new CacheSnapshotException("The snapshot is truncated.", exception);
            }

            return InMemoryKeyValueCache.RestoreSnapshot(snapshot, clock, cancellationToken);
        }
    }

    /// <summary>Releases the save gate after all operations have completed.</summary>
    public void Dispose() => saveGate.Dispose();

    private static void WriteSnapshot(
        BinaryWriter writer,
        InMemoryKeyValueCache.SnapshotState snapshot,
        CancellationToken cancellationToken)
    {
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(snapshot.CapacityBytes);
        writer.Write(snapshot.CapturedAt.UtcTicks);
        writer.Write(snapshot.Entries.Count);
        writer.Write(0);
        foreach (InMemoryKeyValueCache.SnapshotEntry entry in snapshot.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] keyBytes = CacheKey.Encode(entry.Key);
            writer.Write(keyBytes.Length);
            writer.Write(keyBytes);
            writer.Write(entry.Value.Length);
            for (int offset = 0; offset < entry.Value.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(65536, entry.Value.Length - offset);
                writer.Write(entry.Value, offset, count);
                offset += count;
            }

            writer.Write(entry.RemainingTtlTicks ?? -1);
        }
    }

    private static InMemoryKeyValueCache.SnapshotState ReadSnapshot(
        Stream stream,
        long payloadLength,
        long maxRestoredCapacityBytes,
        CancellationToken cancellationToken)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
        {
            throw new CacheSnapshotException("The snapshot magic is invalid.");
        }

        if (reader.ReadInt32() != Version)
        {
            throw new CacheSnapshotException("The snapshot version is not supported.");
        }

        long capacity = reader.ReadInt64();
        long capturedTicks = reader.ReadInt64();
        int count = reader.ReadInt32();
        int flags = reader.ReadInt32();
        if (capacity <= 0 ||
            capturedTicks < DateTimeOffset.MinValue.UtcTicks ||
            capturedTicks > DateTimeOffset.MaxValue.UtcTicks ||
            count < 0 ||
            flags != 0 ||
            count > capacity ||
            count > (payloadLength - stream.Position) / MinimumEntryLength)
        {
            throw new CacheSnapshotException("The snapshot header is invalid.");
        }

        if (capacity > maxRestoredCapacityBytes)
        {
            throw CacheSnapshotException.ForRestoredCapacity(
                capacity, maxRestoredCapacityBytes);
        }

        List<InMemoryKeyValueCache.SnapshotEntry> entries = [];
        HashSet<string> keys = new(StringComparer.Ordinal);
        long accounted = 0;
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureAvailable(stream, payloadLength, sizeof(int));
            int keyLength = reader.ReadInt32();
            if (keyLength <= 0 ||
                keyLength > InMemoryKeyValueCache.MaxKeyLengthBytes ||
                keyLength > capacity - accounted)
            {
                throw new CacheSnapshotException("The snapshot key length is invalid.");
            }

            EnsureAvailable(stream, payloadLength, keyLength + sizeof(int));
            byte[] keyBytes = reader.ReadBytes(keyLength);
            string key;
            try
            {
                key = CacheKey.Decode(keyBytes);
                if (CacheKey.Validate(key) != keyLength)
                {
                    throw new CacheSnapshotException(
                        "The snapshot key length does not match its UTF-8 payload.");
                }
            }
            catch (DecoderFallbackException exception)
            {
                throw new CacheSnapshotException(
                    "The snapshot key is not well-formed UTF-8.", exception);
            }
            catch (ArgumentException exception)
            {
                throw new CacheSnapshotException(
                    "The snapshot key violates the cache key contract.", exception);
            }

            long keySize = keyLength;
            int valueLength = reader.ReadInt32();
            if (valueLength < 0 || keySize > capacity - accounted ||
                valueLength > capacity - accounted - keySize)
            {
                throw new CacheSnapshotException("The snapshot exceeds its capacity.");
            }

            EnsureAvailable(stream, payloadLength, (long)valueLength + sizeof(long));
            byte[] value = reader.ReadBytes(valueLength);
            if (value.Length != valueLength)
            {
                throw new CacheSnapshotException("The snapshot is truncated.");
            }

            long ttl = reader.ReadInt64();
            if (ttl != -1 && ttl <= 0)
            {
                throw new CacheSnapshotException("The snapshot TTL is invalid.");
            }

            if (!keys.Add(key))
            {
                throw new CacheSnapshotException("The snapshot contains duplicate keys.");
            }

            accounted += keySize + valueLength;
            entries.Add(new InMemoryKeyValueCache.SnapshotEntry(key, value, ttl == -1 ? null : ttl));
        }

        if (stream.Position != payloadLength)
        {
            throw new CacheSnapshotException("The snapshot contains unexpected data.");
        }

        return new InMemoryKeyValueCache.SnapshotState(
            capacity, new DateTimeOffset(capturedTicks, TimeSpan.Zero), entries);
    }

    private static long GetSnapshotSize(
        InMemoryKeyValueCache.SnapshotState snapshot,
        long maxSnapshotBytes,
        long maxRestoredCapacityBytes,
        CancellationToken cancellationToken)
    {
        if (snapshot.CapacityBytes > maxRestoredCapacityBytes)
        {
            throw CacheSnapshotException.ForRestoredCapacity(
                snapshot.CapacityBytes, maxRestoredCapacityBytes);
        }

        long size = Magic.Length +
            sizeof(int) +
            (2 * sizeof(long)) +
            (2 * sizeof(int)) +
            DigestLength;
        foreach (InMemoryKeyValueCache.SnapshotEntry entry in snapshot.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long entrySize =
                sizeof(int) +
                CacheKey.Validate(entry.Key) +
                sizeof(int) +
                entry.Value.Length +
                sizeof(long);
            if (entrySize > maxSnapshotBytes - size)
            {
                throw new CacheSnapshotException(size + entrySize, maxSnapshotBytes);
            }

            size += entrySize;
        }

        if (size > maxSnapshotBytes)
        {
            throw new CacheSnapshotException(size, maxSnapshotBytes);
        }

        return size;
    }

    private static void EnsureAvailable(Stream stream, long payloadLength, long length)
    {
        if (length < 0 || stream.Position > payloadLength - length)
        {
            throw new CacheSnapshotException("The snapshot is truncated.");
        }
    }

    private static async Task<byte[]> ComputeDigestAsync(
        Stream stream,
        long length,
        CancellationToken cancellationToken)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        while (length > 0)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new CacheSnapshotException("The snapshot is truncated.");
            }

            hash.AppendData(buffer, 0, read);
            length -= read;
        }

        return hash.GetHashAndReset();
    }
}

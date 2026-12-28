using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Waymark.Cache.Tests;

public sealed class InMemorySnapshotStoreTests : IDisposable
{
    private readonly string directory = Path.Combine(
        Path.GetTempPath(), $"waymark-snapshot-tests-{Guid.NewGuid():N}");
    private readonly InMemorySnapshotStore store = new();

    public InMemorySnapshotStoreTests()
    {
        Directory.CreateDirectory(directory);
    }

    [Fact]
    public async Task RoundTripPreservesCapacityValuesAndLruOrder()
    {
        var cache = new InMemoryKeyValueCache(6);
        await cache.PutAsync("a", [1]);
        await cache.PutAsync("b", [2]);
        await cache.PutAsync("c", [3]);
        await cache.GetAsync("a");

        await store.SaveAsync(cache, SnapshotPath);
        var restored = await store.LoadAsync(SnapshotPath, capacityBytes: 100);
        Assert.Equal(6, restored.CapacityBytes);
        Assert.Equal(6, restored.AccountedBytes);

        await restored.PutAsync("d", [4]);
        Assert.False((await restored.GetAsync("b")).Found);
        Assert.Equal([1], (await restored.GetAsync("a")).Value);
        Assert.Equal([3], (await restored.GetAsync("c")).Value);
        Assert.Equal([4], (await restored.GetAsync("d")).Value);
    }

    [Fact]
    public async Task RoundTripPreservesUnicodeKeysAndUtf8Accounting()
    {
        var cache = new InMemoryKeyValueCache(100);
        await cache.PutAsync("\uD83D\uDE00", [1]);
        await cache.PutAsync("\uFFFD", [2]);
        await cache.PutAsync("é", [3, 4]);
        long accounted = cache.AccountedBytes;

        await store.SaveAsync(cache, SnapshotPath);
        var restored = await store.LoadAsync(SnapshotPath);

        Assert.Equal(accounted, restored.AccountedBytes);
        Assert.Equal([1], (await restored.GetAsync("\uD83D\uDE00")).Value);
        Assert.Equal([2], (await restored.GetAsync("\uFFFD")).Value);
        Assert.Equal([3, 4], (await restored.GetAsync("é")).Value);
    }

    [Fact]
    public async Task SnapshotUsesDocumentedVersionOneEncoding()
    {
        var clock = new ManualClock();
        var cache = new InMemoryKeyValueCache(10, clock);
        await cache.PutAsync("a", [7], TimeSpan.FromTicks(2));
        await store.SaveAsync(cache, SnapshotPath);

        byte[] expected = Convert.FromHexString(
            "5741594341434845" + "01000000" + "0A00000000000000" +
            "0000000000000000" + "01000000" + "00000000" + "01000000" + "61" +
            "01000000" + "07" + "0200000000000000");
        BinaryPrimitives.WriteInt64LittleEndian(expected.AsSpan(20), clock.GetUtcNow().UtcTicks);
        byte[] actual = await File.ReadAllBytesAsync(SnapshotPath);
        Assert.Equal(expected, actual[..^32]);
        Assert.Equal(SHA256.HashData(expected), actual[^32..]);
    }

    [Fact]
    public async Task SnapshotSerializesUnicodeKeysAsUtf8Bytes()
    {
        var cache = new InMemoryKeyValueCache();
        await cache.PutAsync("\uD83D\uDE00", [1]);
        await store.SaveAsync(cache, SnapshotPath);

        byte[] snapshot = await File.ReadAllBytesAsync(SnapshotPath);
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(snapshot.AsSpan(36)));
        Assert.Equal(
            Convert.FromHexString("F09F9880"),
            snapshot[40..44]);
    }

    [Theory]
    [MemberData(nameof(InvalidSnapshotKeys))]
    public async Task RejectsSnapshotKeysOutsideTheCacheContract(byte[] keyBytes)
    {
        await File.WriteAllBytesAsync(
            SnapshotPath,
            CreateSnapshot(keyBytes, capacityBytes: 2048));

        await Assert.ThrowsAsync<CacheSnapshotException>(
            () => store.LoadAsync(SnapshotPath));
    }

    [Fact]
    public async Task RecoverySubtractsElapsedWallTimeAndRestoresMonotonicDeadline()
    {
        var clock = new ManualClock();
        var cache = new InMemoryKeyValueCache(clock);
        await cache.PutAsync("ttl", [1], TimeSpan.FromSeconds(10));
        await cache.PutAsync("permanent", [2]);
        clock.Advance(TimeSpan.FromSeconds(2));
        await store.SaveAsync(cache, SnapshotPath);
        clock.AdvanceWall(TimeSpan.FromSeconds(4));

        var restored = await store.LoadAsync(SnapshotPath, timeProvider: clock);
        clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
        Assert.True((await restored.GetAsync("ttl")).Found);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False((await restored.GetAsync("ttl")).Found);
        Assert.True((await restored.GetAsync("permanent")).Found);
    }

    [Fact]
    public async Task CaptureSkipsExpiredEntriesWithoutChangingOriginalCache()
    {
        var clock = new ManualClock();
        var cache = new InMemoryKeyValueCache(clock);
        await cache.PutAsync("expired", [1], TimeSpan.FromSeconds(1));
        long accounted = cache.AccountedBytes;
        clock.Advance(TimeSpan.FromSeconds(1));

        await store.SaveAsync(cache, SnapshotPath);
        Assert.Equal(accounted, cache.AccountedBytes);
        Assert.True(await cache.DeleteAsync("expired"));
        var restored = await store.LoadAsync(SnapshotPath, timeProvider: clock);
        Assert.Equal(0, restored.AccountedBytes);
        Assert.False((await restored.GetAsync("expired")).Found);
    }

    [Fact]
    public async Task RecoveryOmitsEntriesThatExpiredAfterCapture()
    {
        var clock = new ManualClock();
        var cache = new InMemoryKeyValueCache(clock);
        await cache.PutAsync("short", [1], TimeSpan.FromSeconds(2));
        await cache.PutAsync("long", [2], TimeSpan.FromSeconds(3));
        await store.SaveAsync(cache, SnapshotPath);
        clock.AdvanceWall(TimeSpan.FromSeconds(2));

        var restored = await store.LoadAsync(SnapshotPath, timeProvider: clock);
        Assert.False((await restored.GetAsync("short")).Found);
        Assert.True((await restored.GetAsync("long")).Found);
    }

    [Fact]
    public async Task ClockSamplingDelayDoesNotExtendRecoveredTtl()
    {
        var clock = new AdvancingClock();
        var cache = new InMemoryKeyValueCache(clock);
        await cache.PutAsync("key", [1], TimeSpan.FromSeconds(10));
        await store.SaveAsync(cache, SnapshotPath);

        var restored = await store.LoadAsync(SnapshotPath, timeProvider: clock);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False((await restored.GetAsync("key")).Found);
    }

    [Fact]
    public async Task RecoveryRejectsClockBeforeCapture()
    {
        var clock = new ManualClock();
        await store.SaveAsync(new InMemoryKeyValueCache(clock), SnapshotPath);
        clock.AdvanceWall(TimeSpan.FromTicks(-1));

        await Assert.ThrowsAsync<CacheSnapshotException>(
            () => store.LoadAsync(SnapshotPath, timeProvider: clock));
    }

    [Fact]
    public async Task MissingSnapshotReturnsEmptyCacheWithSelectedCapacity()
    {
        var cache = await store.LoadAsync(SnapshotPath, capacityBytes: 123);
        Assert.Equal(123, cache.CapacityBytes);
        Assert.Equal(0, cache.AccountedBytes);
        Assert.Equal(InMemoryKeyValueCache.DefaultCapacityBytes,
            (await store.LoadAsync(SnapshotPath)).CapacityBytes);
    }

    [Fact]
    public async Task RecoveryAcceptsSnapshotAtExactSizeLimit()
    {
        await store.SaveAsync(new InMemoryKeyValueCache(), SnapshotPath);
        long snapshotSize = new FileInfo(SnapshotPath).Length;

        var restored = await store.LoadAsync(
            SnapshotPath,
            new SnapshotLoadOptions { MaxSnapshotBytes = snapshotSize });

        Assert.Equal(0, restored.AccountedBytes);
    }

    [Fact]
    public async Task SaveAcceptsSnapshotAtExactSizeLimit()
    {
        var cache = new InMemoryKeyValueCache();
        await store.SaveAsync(cache, SnapshotPath);
        long snapshotSize = new FileInfo(SnapshotPath).Length;

        await store.SaveAsync(
            cache,
            SnapshotPath,
            new SnapshotSaveOptions { MaxSnapshotBytes = snapshotSize });

        Assert.Equal(snapshotSize, new FileInfo(SnapshotPath).Length);
    }

    [Fact]
    public async Task OversizedSavePreservesCacheAndPreviousSnapshot()
    {
        var original = new InMemoryKeyValueCache();
        await original.PutAsync("key", [1]);
        await store.SaveAsync(original, SnapshotPath);
        byte[] previous = await File.ReadAllBytesAsync(SnapshotPath);
        var replacement = new InMemoryKeyValueCache();
        await replacement.PutAsync("key", [2]);

        CacheSnapshotException exception =
            await Assert.ThrowsAsync<CacheSnapshotException>(
                () => store.SaveAsync(
                    replacement,
                    SnapshotPath,
                    new SnapshotSaveOptions { MaxSnapshotBytes = previous.LongLength - 1 }));

        Assert.Equal(previous.LongLength, exception.SnapshotSizeBytes);
        Assert.Equal(previous.LongLength - 1, exception.MaxSnapshotBytes);
        Assert.Equal(previous, await File.ReadAllBytesAsync(SnapshotPath));
        Assert.Equal([2], (await replacement.GetAsync("key")).Value);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task SaveRejectsCacheWhoseCapacityExceedsRecoveryLimit()
    {
        var cache = new InMemoryKeyValueCache(
            InMemorySnapshotStore.DefaultMaxRestoredCapacityBytes + 1);

        CacheSnapshotException exception =
            await Assert.ThrowsAsync<CacheSnapshotException>(
                () => store.SaveAsync(cache, SnapshotPath));

        Assert.Equal(cache.CapacityBytes, exception.SnapshotCapacityBytes);
        Assert.Equal(
            InMemorySnapshotStore.DefaultMaxRestoredCapacityBytes,
            exception.MaxRestoredCapacityBytes);
        Assert.False(File.Exists(SnapshotPath));
    }

    [Fact]
    public async Task RecoveryRejectsSnapshotAboveSizeLimit()
    {
        await store.SaveAsync(new InMemoryKeyValueCache(), SnapshotPath);
        long snapshotSize = new FileInfo(SnapshotPath).Length;

        CacheSnapshotException exception =
            await Assert.ThrowsAsync<CacheSnapshotException>(
                () => store.LoadAsync(
                    SnapshotPath,
                    new SnapshotLoadOptions { MaxSnapshotBytes = snapshotSize - 1 }));

        Assert.Equal(snapshotSize, exception.SnapshotSizeBytes);
        Assert.Equal(snapshotSize - 1, exception.MaxSnapshotBytes);
    }

    [Fact]
    public async Task RecoveryRejectsSnapshotAboveRestoredCapacityLimit()
    {
        var cache = new InMemoryKeyValueCache(10);
        await store.SaveAsync(cache, SnapshotPath);

        CacheSnapshotException exception =
            await Assert.ThrowsAsync<CacheSnapshotException>(
                () => store.LoadAsync(
                    SnapshotPath,
                    new SnapshotLoadOptions { MaxRestoredCapacityBytes = 9 }));

        Assert.Equal(10, exception.SnapshotCapacityBytes);
        Assert.Equal(9, exception.MaxRestoredCapacityBytes);

        var restored = await store.LoadAsync(
            SnapshotPath,
            new SnapshotLoadOptions { MaxRestoredCapacityBytes = 10 });
        Assert.Equal(10, restored.CapacityBytes);
    }

    [Fact]
    public async Task RecoveryValidatesOptionsBeforeOpeningSnapshot()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.LoadAsync(
                SnapshotPath,
                new SnapshotLoadOptions { MaxSnapshotBytes = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.LoadAsync(
                SnapshotPath,
                new SnapshotLoadOptions { DefaultCapacityBytes = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.LoadAsync(
                SnapshotPath,
                new SnapshotLoadOptions { MaxRestoredCapacityBytes = 0 }));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => store.LoadAsync(SnapshotPath, options: null!));
    }

    [Fact]
    public async Task SaveValidatesOptionsBeforeWritingSnapshot()
    {
        var cache = new InMemoryKeyValueCache();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.SaveAsync(
                cache,
                SnapshotPath,
                new SnapshotSaveOptions { MaxSnapshotBytes = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.SaveAsync(
                cache,
                SnapshotPath,
                new SnapshotSaveOptions { MaxRestoredCapacityBytes = 0 }));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => store.SaveAsync(cache, SnapshotPath, options: null!));
        Assert.False(File.Exists(SnapshotPath));
    }

    [Fact]
    public async Task MissingSnapshotUsesOptionsAndDefaultLimit()
    {
        var cache = await store.LoadAsync(
            SnapshotPath,
            new SnapshotLoadOptions
            {
                DefaultCapacityBytes = 123,
                MaxRestoredCapacityBytes = 122,
            });

        Assert.Equal(123, cache.CapacityBytes);
        Assert.Equal(128 * 1024 * 1024, InMemorySnapshotStore.DefaultMaxSnapshotBytes);
        Assert.Equal(
            128 * 1024 * 1024,
            InMemorySnapshotStore.DefaultMaxRestoredCapacityBytes);
    }

    [Fact]
    public async Task CancellationBeforeSavePreservesPreviousSnapshot()
    {
        var cache = new InMemoryKeyValueCache();
        await cache.PutAsync("key", [1]);
        await store.SaveAsync(cache, SnapshotPath);
        byte[] before = await File.ReadAllBytesAsync(SnapshotPath);
        await cache.PutAsync("key", [2]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.SaveAsync(cache, SnapshotPath, cancellation.Token));
        Assert.Equal(before, await File.ReadAllBytesAsync(SnapshotPath));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.LoadAsync(SnapshotPath, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task CancelingSaveWhileWaitingDoesNotPublishOrChangePreviousSnapshot()
    {
        await store.SaveAsync(new InMemoryKeyValueCache(), SnapshotPath);
        byte[] before = await File.ReadAllBytesAsync(SnapshotPath);
        using var clock = new BlockingClock();
        var cache = new InMemoryKeyValueCache(clock);
        Task first = Task.Run(() => store.SaveAsync(cache, SnapshotPath));
        try
        {
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var cancellation = new CancellationTokenSource();
            Task second = store.SaveAsync(cache, SnapshotPath, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.Equal(before, await File.ReadAllBytesAsync(SnapshotPath));
        }
        finally
        {
            clock.Release();
            await first;
        }
    }

    [Fact]
    public async Task FailedPublicationCleansUpTemporaryFile()
    {
        string destination = Path.Combine(directory, "existing-directory");
        Directory.CreateDirectory(destination);

        Exception exception = await Assert.ThrowsAnyAsync<Exception>(
            () => store.SaveAsync(new InMemoryKeyValueCache(), destination));
        Assert.True(exception is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(directory));
        Assert.True(Directory.Exists(destination));
    }

    [Fact]
    public async Task RejectsTruncatedAndDamagedSnapshots()
    {
        await store.SaveAsync(new InMemoryKeyValueCache(), SnapshotPath);
        byte[] data = await File.ReadAllBytesAsync(SnapshotPath);
        await File.WriteAllBytesAsync(SnapshotPath, data[..^1]);
        await Assert.ThrowsAsync<CacheSnapshotException>(() => store.LoadAsync(SnapshotPath));
        data[8] ^= 1;
        await File.WriteAllBytesAsync(SnapshotPath, data);
        await Assert.ThrowsAsync<CacheSnapshotException>(() => store.LoadAsync(SnapshotPath));
    }

    [Theory]
    [InlineData("magic")]
    [InlineData("version")]
    [InlineData("capacity")]
    [InlineData("count")]
    [InlineData("flags")]
    [InlineData("key-length")]
    [InlineData("key-utf8")]
    [InlineData("value-length")]
    [InlineData("ttl")]
    [InlineData("duplicate")]
    public async Task RejectsStructurallyInvalidSnapshotsEvenWithMatchingDigest(string kind)
    {
        var cache = new InMemoryKeyValueCache(100);
        await cache.PutAsync("a", [1]);
        await cache.PutAsync("b", [2]);
        await store.SaveAsync(cache, SnapshotPath);
        byte[] data = await File.ReadAllBytesAsync(SnapshotPath);
        switch (kind)
        {
            case "magic": data[0] ^= 1; break;
            case "version": BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 2); break;
            case "capacity": BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(12), 1); break;
            case "count": BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), int.MaxValue); break;
            case "flags": BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32), 1); break;
            case "key-length": BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(36), int.MaxValue); break;
            case "key-utf8": data[40] = 0xFF; break;
            case "value-length": BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(41), int.MaxValue); break;
            case "ttl": BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(46), 0); break;
            case "duplicate": data[58] = (byte)'a'; break;
        }

        SHA256.HashData(data.AsSpan(0, data.Length - 32)).CopyTo(data, data.Length - 32);
        await File.WriteAllBytesAsync(SnapshotPath, data);
        await Assert.ThrowsAsync<CacheSnapshotException>(() => store.LoadAsync(SnapshotPath));
    }

    [Fact]
    public async Task OverlappingSavesAndMutationsProduceACompleteSnapshot()
    {
        var cache = new InMemoryKeyValueCache();
        await cache.PutAsync("key", [0]);
        Task[] operations = Enumerable.Range(1, 25).Select(async i =>
        {
            await Task.Run(() => cache.PutAsync("key", [(byte)i]));
            await store.SaveAsync(cache, SnapshotPath);
        }).ToArray();

        await Task.WhenAll(operations);
        var restored = await store.LoadAsync(SnapshotPath);
        Assert.True((await restored.GetAsync("key")).Found);
        Assert.Equal(4, restored.AccountedBytes);
        Assert.Single(Directory.GetFiles(directory));
    }

    public void Dispose()
    {
        store.Dispose();
        Directory.Delete(directory, recursive: true);
    }

    private string SnapshotPath => Path.Combine(directory, "snapshot.bin");

    public static TheoryData<byte[]> InvalidSnapshotKeys() =>
        new()
        {
            new byte[] { 0xFF },
            Encoding.UTF8.GetBytes(" "),
            Encoding.UTF8.GetBytes("\0"),
            Encoding.UTF8.GetBytes("\u200E"),
            Encoding.ASCII.GetBytes(new string('a', 1025)),
        };

    private static byte[] CreateSnapshot(byte[] keyBytes, long capacityBytes)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("WAYCACHE"u8.ToArray());
            writer.Write(1);
            writer.Write(capacityBytes);
            writer.Write(DateTimeOffset.MinValue.UtcTicks);
            writer.Write(1);
            writer.Write(0);
            writer.Write(keyBytes.Length);
            writer.Write(keyBytes);
            writer.Write(1);
            writer.Write((byte)7);
            writer.Write(-1L);
        }

        byte[] payload = stream.ToArray();
        byte[] result = new byte[payload.Length + 32];
        payload.CopyTo(result, 0);
        SHA256.HashData(payload).CopyTo(result, payload.Length);
        return result;
    }

    private sealed class ManualClock : TimeProvider
    {
        private long timestamp;
        private DateTimeOffset utc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public override DateTimeOffset GetUtcNow() => utc;

        public void Advance(TimeSpan duration)
        {
            timestamp += duration.Ticks;
            utc += duration;
        }

        public void AdvanceWall(TimeSpan duration) => utc += duration;
    }

    private sealed class BlockingClock : TimeProvider, IDisposable
    {
        private readonly ManualResetEventSlim release = new();
        public TaskCompletionSource<bool> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow()
        {
            Entered.TrySetResult(true);
            release.Wait();
            return DateTimeOffset.UtcNow;
        }

        public void Release() => release.Set();

        public void Dispose() => release.Dispose();
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long timestamp;
        private DateTimeOffset utc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private bool advanced;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;

        public override DateTimeOffset GetUtcNow()
        {
            DateTimeOffset result = utc;
            if (!advanced)
            {
                advanced = true;
                Advance(TimeSpan.FromSeconds(3));
            }

            return result;
        }

        public void Advance(TimeSpan duration)
        {
            timestamp += duration.Ticks;
            utc += duration;
        }
    }
}

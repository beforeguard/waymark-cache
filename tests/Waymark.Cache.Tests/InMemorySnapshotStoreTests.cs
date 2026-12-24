using System.Buffers.Binary;
using System.Security.Cryptography;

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
            "0000000000000000" + "01000000" + "00000000" + "01000000" + "6100" +
            "01000000" + "07" + "0200000000000000");
        BinaryPrimitives.WriteInt64LittleEndian(expected.AsSpan(20), clock.GetUtcNow().UtcTicks);
        byte[] actual = await File.ReadAllBytesAsync(SnapshotPath);
        Assert.Equal(expected, actual[..^32]);
        Assert.Equal(SHA256.HashData(expected), actual[^32..]);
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

        await Assert.ThrowsAnyAsync<IOException>(
            () => store.SaveAsync(new InMemoryKeyValueCache(), destination));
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
    [InlineData("key-unicode")]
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
            case "key-unicode": BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(40), 0xD800); break;
            case "value-length": BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(42), int.MaxValue); break;
            case "ttl": BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(47), 0); break;
            case "duplicate": data[59] = (byte)'a'; break;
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

using System.Diagnostics;
using System.Text;
using Xunit.Abstractions;

namespace Waymark.Cache.Tests;

public sealed class InMemoryKeyValueCacheCapacityTests
{
    private readonly ITestOutputHelper output;

    public InMemoryKeyValueCacheCapacityTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public void ConstructorsExposeAndValidateCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new InMemoryKeyValueCache(0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new InMemoryKeyValueCache(-1));

        var cache = new InMemoryKeyValueCache(123);

        Assert.Equal(123, cache.CapacityBytes);
        Assert.Equal(0, cache.AccountedBytes);
        Assert.Equal(
            InMemoryKeyValueCache.DefaultCapacityBytes,
            new InMemoryKeyValueCache().CapacityBytes);
    }

    [Fact]
    public async Task AccountsUtf8KeyAndValuePayloadBytes()
    {
        var cache = new InMemoryKeyValueCache(10);

        await cache.PutAsync("é", [1, 2], CancellationToken.None);

        Assert.Equal(Encoding.UTF8.GetByteCount("é") + 2, cache.AccountedBytes);
    }

    [Fact]
    public async Task EntryThatExactlyFitsCapacityIsAdmitted()
    {
        var cache = new InMemoryKeyValueCache(3);

        await cache.PutAsync("k", [1, 2], CancellationToken.None);

        Assert.Equal(3, cache.AccountedBytes);
        Assert.Equal([1, 2], (await cache.GetAsync("k", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task OversizedEntryIsRejectedBeforeChangingStateOrRecency()
    {
        var cache = new InMemoryKeyValueCache(4);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CacheEntryTooLargeException>(
            () => cache.PutAsync("z", [1, 2, 3, 4], CancellationToken.None));

        Assert.Equal(5, exception.EntrySizeBytes);
        Assert.Equal(4, exception.CapacityBytes);
        Assert.Equal(4, cache.AccountedBytes);

        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.False((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("c", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task OversizedOverwriteKeepsTheExistingEntryAndRecency()
    {
        var cache = new InMemoryKeyValueCache(4);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);

        await Assert.ThrowsAsync<CacheEntryTooLargeException>(
            () => cache.PutAsync("a", [1, 2, 3, 4], CancellationToken.None));
        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.False((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.Equal([2], (await cache.GetAsync("b", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task SuccessfulReadPromotesEntryToMostRecentlyUsed()
    {
        var cache = new InMemoryKeyValueCache(4);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);

        Assert.True((await cache.GetAsync("a", CancellationToken.None)).Found);
        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.True((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.False((await cache.GetAsync("b", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task SuccessfulOverwritePromotesEntryToMostRecentlyUsed()
    {
        var cache = new InMemoryKeyValueCache(6);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        await cache.PutAsync("c", [3], CancellationToken.None);

        await cache.PutAsync("a", [4], CancellationToken.None);
        await cache.PutAsync("d", [5], CancellationToken.None);

        Assert.True((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.False((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("c", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("d", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task GrowingOverwriteEvictsEnoughEntriesToFit()
    {
        var cache = new InMemoryKeyValueCache(6);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        await cache.PutAsync("c", [3], CancellationToken.None);

        await cache.PutAsync("a", [1, 2, 3], CancellationToken.None);

        Assert.Equal([1, 2, 3], (await cache.GetAsync("a", CancellationToken.None)).Value);
        Assert.False((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("c", CancellationToken.None)).Found);
        Assert.Equal(6, cache.AccountedBytes);
    }

    [Fact]
    public async Task GrowingOverwriteCanEvictMultipleOldestEntries()
    {
        var cache = new InMemoryKeyValueCache(8);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        await cache.PutAsync("c", [3], CancellationToken.None);

        await cache.PutAsync("a", [1, 2, 3, 4, 5, 6], CancellationToken.None);

        Assert.Equal([1, 2, 3, 4, 5, 6], (
            await cache.GetAsync("a", CancellationToken.None)).Value);
        Assert.False((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.False((await cache.GetAsync("c", CancellationToken.None)).Found);
        Assert.Equal(7, cache.AccountedBytes);
    }

    [Fact]
    public async Task ShrinkingOverwriteReleasesCapacity()
    {
        var cache = new InMemoryKeyValueCache(4);
        await cache.PutAsync("a", [1, 2, 3], CancellationToken.None);

        await cache.PutAsync("a", [4], CancellationToken.None);
        await cache.PutAsync("b", [5], CancellationToken.None);

        Assert.True((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.Equal(4, cache.AccountedBytes);
    }

    [Fact]
    public async Task ExpiredMostRecentlyUsedEntryIsReclaimedBeforeLiveLruEntry()
    {
        var clock = new ManualTimeProvider();
        var cache = new InMemoryKeyValueCache(4, clock);
        await cache.PutAsync("a", [1], TimeSpan.FromSeconds(10), CancellationToken.None);
        await cache.PutAsync("b", [2], TimeSpan.FromSeconds(1), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));

        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.True((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.False((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("c", CancellationToken.None)).Found);
        Assert.Equal(4, cache.AccountedBytes);
    }

    [Fact]
    public async Task GetExpiredEntryReleasesCapacity()
    {
        var clock = new ManualTimeProvider();
        var cache = new InMemoryKeyValueCache(4, clock);
        await cache.PutAsync("a", [1], TimeSpan.FromSeconds(1), CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.False((await cache.GetAsync("a", CancellationToken.None)).Found);
        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.Equal(4, cache.AccountedBytes);
        Assert.True((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("c", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task DeleteReleasesCapacity()
    {
        var cache = new InMemoryKeyValueCache(4);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);

        Assert.True(await cache.DeleteAsync("a", CancellationToken.None));
        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.Equal(4, cache.AccountedBytes);
        Assert.True((await cache.GetAsync("b", CancellationToken.None)).Found);
        Assert.True((await cache.GetAsync("c", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task CanceledOperationsDoNotChangeRecencyOrCapacity()
    {
        var cache = new InMemoryKeyValueCache(4);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.PutAsync("a", [9], cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.GetAsync("a", cancellation.Token));
        Assert.Equal(4, cache.AccountedBytes);

        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.False((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.Equal([2], (await cache.GetAsync("b", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task TimeProviderFailureLeavesOverwriteAndRecencyUnchanged()
    {
        var clock = new ManualTimeProvider();
        var cache = new InMemoryKeyValueCache(4, clock);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        clock.ThrowOnRead = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.PutAsync("a", [9, 10], CancellationToken.None));
        clock.ThrowOnRead = false;
        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.False((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.Equal([2], (await cache.GetAsync("b", CancellationToken.None)).Value);
        Assert.Equal(4, cache.AccountedBytes);
    }

    [Fact]
    public async Task CancellationDuringPreparationLeavesOverwriteAndRecencyUnchanged()
    {
        var clock = new ManualTimeProvider();
        var cache = new InMemoryKeyValueCache(4, clock);
        await cache.PutAsync("a", [1], CancellationToken.None);
        await cache.PutAsync("b", [2], CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        clock.OnRead = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.PutAsync(
                "a",
                [9, 10],
                cancellation.Token));
        clock.OnRead = null;
        await cache.PutAsync("c", [3], CancellationToken.None);

        Assert.False((await cache.GetAsync("a", CancellationToken.None)).Found);
        Assert.Equal([2], (await cache.GetAsync("b", CancellationToken.None)).Value);
        Assert.Equal(4, cache.AccountedBytes);
    }

    [Fact]
    public async Task ConcurrentPressureNeverExceedsCapacity()
    {
        const long capacity = 128;
        var cache = new InMemoryKeyValueCache(capacity);

        Task[] workers = Enumerable.Range(0, 12).Select(worker => Task.Run(async () =>
        {
            for (var operation = 0; operation < 200; operation++)
            {
                string key = $"worker-{worker % 6}";
                byte[] value = Enumerable
                    .Range(0, 1 + (operation % 17))
                    .Select(index => (byte)(worker + index + operation))
                    .ToArray();

                await cache.PutAsync(key, value, CancellationToken.None);
                await cache.GetAsync(key, CancellationToken.None);
                Assert.InRange(cache.AccountedBytes, 0, capacity);

                if (operation % 11 == 0)
                {
                    await cache.DeleteAsync(key, CancellationToken.None);
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.InRange(cache.AccountedBytes, 0, capacity);
    }

    [Fact]
    public async Task CapacityPressureMeasurementReportsEvictionCost()
    {
        const long capacity = 32 * 1024;
        const int operationCount = 5_000;
        var cache = new InMemoryKeyValueCache(capacity);
        byte[] value = new byte[64];
        var elapsed = Stopwatch.StartNew();

        for (var operation = 0; operation < operationCount; operation++)
        {
            await cache.PutAsync(
                $"measurement-{operation:D5}",
                value,
                CancellationToken.None);
        }

        elapsed.Stop();
        output.WriteLine(
            $"{operationCount} writes at a {capacity:N0}-byte logical capacity " +
            $"completed in {elapsed.Elapsed.TotalMilliseconds:N2} ms; " +
            $"accounted bytes: {cache.AccountedBytes:N0}.");
        Assert.InRange(cache.AccountedBytes, 0, capacity);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public bool ThrowOnRead { get; set; }

        public Action? OnRead { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            OnRead?.Invoke();

            if (ThrowOnRead)
            {
                throw new InvalidOperationException("The clock failed.");
            }

            return timestamp;
        }

        public void Advance(TimeSpan duration)
        {
            timestamp += duration.Ticks;
        }
    }
}

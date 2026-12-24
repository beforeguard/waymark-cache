namespace Waymark.Cache.Tests;

public sealed class InMemoryKeyValueCacheContractTests
{
    [Fact]
    public async Task GetAsyncWhenKeyIsMissingReturnsExplicitMiss()
    {
        var cache = CreateCache();
        var result = await cache.GetAsync("missing", CancellationToken.None);

        Assert.False(result.Found);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task PutAsyncThenGetAsyncReturnsEquivalentValue()
    {
        var cache = CreateCache();
        await cache.PutAsync("key", [1, 2, 3], CancellationToken.None);

        var result = await cache.GetAsync("key", CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal([1, 2, 3], result.Value);
    }

    [Fact]
    public async Task PutAsyncWhenKeyExistsOverwritesValue()
    {
        var cache = CreateCache();
        await cache.PutAsync("key", [1], CancellationToken.None);
        await cache.PutAsync("key", [2], CancellationToken.None);

        var result = await cache.GetAsync("key", CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal([2], result.Value);
    }

    [Fact]
    public async Task PutAsyncWithoutTtlClearsAnExistingDeadline()
    {
        var clock = new ManualTimeProvider();
        var cache = CreateCache(clock);
        await cache.PutAsync("key", [1], TimeSpan.FromSeconds(10), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));

        await cache.PutAsync("key", [2], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(10));

        var result = await cache.GetAsync("key", CancellationToken.None);
        Assert.True(result.Found);
        Assert.Equal([2], result.Value);
    }

    [Fact]
    public async Task PutAsyncWithTtlCreatesANewDeadlineOnOverwrite()
    {
        var clock = new ManualTimeProvider();
        var cache = CreateCache(clock);
        await cache.PutAsync("key", [1], TimeSpan.FromSeconds(10), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));
        await cache.PutAsync("key", [2], TimeSpan.FromSeconds(10), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal([2], (await cache.GetAsync("key", CancellationToken.None)).Value);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False((await cache.GetAsync("key", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task GetAsyncReturnsAValueUntilItsExactDeadline()
    {
        var clock = new ManualTimeProvider();
        var cache = CreateCache(clock);
        var ttl = TimeSpan.FromSeconds(10);
        await cache.PutAsync("key", [1], ttl, CancellationToken.None);

        clock.Advance(ttl - TimeSpan.FromTicks(1));
        Assert.Equal([1], (await cache.GetAsync("key", CancellationToken.None)).Value);

        clock.Advance(TimeSpan.FromTicks(1));
        var result = await cache.GetAsync("key", CancellationToken.None);
        Assert.False(result.Found);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task GetAsyncRemovesAnExpiredEntry()
    {
        var clock = new ManualTimeProvider();
        var cache = CreateCache(clock);
        await cache.PutAsync("key", [1], TimeSpan.FromSeconds(10), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(11));

        Assert.False((await cache.GetAsync("key", CancellationToken.None)).Found);
        Assert.False(await cache.DeleteAsync("key", CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsyncPreventsAnExpiredValueFromReappearing()
    {
        var clock = new ManualTimeProvider();
        var cache = CreateCache(clock);
        await cache.PutAsync("key", [1], TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.True(await cache.DeleteAsync("key", CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(11));

        Assert.False((await cache.GetAsync("key", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task DeleteAsyncReportsWhetherTheValueExisted()
    {
        var cache = CreateCache();
        Assert.False(await cache.DeleteAsync("missing", CancellationToken.None));

        await cache.PutAsync("key", [1], CancellationToken.None);

        Assert.True(await cache.DeleteAsync("key", CancellationToken.None));
        Assert.False((await cache.GetAsync("key", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task PutAsyncCopiesTheValue()
    {
        var cache = CreateCache();
        byte[] value = [1, 2, 3];
        await cache.PutAsync("key", value, CancellationToken.None);

        value[1] = 9;

        Assert.Equal([1, 2, 3], (await cache.GetAsync("key", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task GetAsyncReturnsACopyOfTheStoredValue()
    {
        var cache = CreateCache();
        await cache.PutAsync("key", [1, 2, 3], CancellationToken.None);
        var first = await cache.GetAsync("key", CancellationToken.None);

        first.Value![1] = 9;
        var second = await cache.GetAsync("key", CancellationToken.None);

        Assert.Equal([1, 2, 3], second.Value);
    }

    [Fact]
    public async Task GetAsyncRejectsInvalidKeys()
    {
        var cache = CreateCache();
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => cache.GetAsync(null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.GetAsync(string.Empty, CancellationToken.None));
    }

    [Fact]
    public async Task PutAsyncRejectsInvalidArguments()
    {
        var cache = CreateCache();
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => cache.PutAsync(null!, [1], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(string.Empty, [1], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => cache.PutAsync("key", null!, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task PutAsyncRejectsNonPositiveTtl(long ticks)
    {
        var cache = CreateCache();
        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => cache.PutAsync("key", [1], TimeSpan.FromTicks(ticks), CancellationToken.None));

        Assert.Equal("ttl", exception.ParamName);
    }

    [Fact]
    public async Task InMemoryKeyValueCacheRejectsNullTimeProvider()
    {
        Assert.Throws<ArgumentNullException>(() => new InMemoryKeyValueCache(null!));
    }

    [Fact]
    public async Task DeleteAsyncRejectsInvalidKeys()
    {
        var cache = CreateCache();
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => cache.DeleteAsync(null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.DeleteAsync(string.Empty, CancellationToken.None));
    }

    [Theory]
    [InlineData(0xD800, false)]
    [InlineData(0xDC00, false)]
    [InlineData(0xD800, true)]
    [InlineData(0xDC00, true)]
    public async Task PublicMethodsRejectMalformedUnicodeKeys(int codeUnit, bool embedded)
    {
        string malformed = new((char)codeUnit, 1);
        string key = embedded ? $"before{malformed}after" : malformed;
        var cache = CreateCache();
        await cache.PutAsync("existing", [1], CancellationToken.None);
        long accounted = cache.AccountedBytes;

        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.GetAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(key, [2], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(
                key, [2], TimeSpan.FromSeconds(1), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.DeleteAsync(key, CancellationToken.None));

        Assert.Equal(accounted, cache.AccountedBytes);
        Assert.Equal([1], (await cache.GetAsync("existing", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task PublicMethodsAcceptValidUnicodeSurrogatePairs()
    {
        const string key = "\uD83D\uDE00";
        var cache = CreateCache();

        await cache.PutAsync(key, [1], CancellationToken.None);
        Assert.Equal([1], (await cache.GetAsync(key, CancellationToken.None)).Value);
        Assert.True(await cache.DeleteAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task PublicMethodsEnforceTheMaximumKeyLengthInUtf8Bytes()
    {
        string maximum = new('a', InMemoryKeyValueCache.MaxKeyLengthBytes);
        string oversized = maximum + "a";
        var cache = CreateCache();
        await cache.PutAsync("existing", [1], CancellationToken.None);
        long accounted = cache.AccountedBytes;

        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.GetAsync(oversized, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(oversized, [2], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(
                oversized, [2], TimeSpan.FromSeconds(1), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.DeleteAsync(oversized, CancellationToken.None));

        Assert.Equal(accounted, cache.AccountedBytes);
        await cache.PutAsync(maximum, [2], CancellationToken.None);
        Assert.True((await cache.GetAsync(maximum, CancellationToken.None)).Found);
        Assert.True(await cache.DeleteAsync(maximum, CancellationToken.None));
    }

    [Fact]
    public async Task PublicMethodsMeasureKeyLengthAsUtf8Bytes()
    {
        string maximum = new('é', InMemoryKeyValueCache.MaxKeyLengthBytes / 2);
        string oversized = maximum + "a";
        var cache = CreateCache();

        await cache.PutAsync(maximum, [1], CancellationToken.None);
        Assert.Equal(
            InMemoryKeyValueCache.MaxKeyLengthBytes + 1,
            cache.AccountedBytes);
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(oversized, [1], CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(DisallowedKeys))]
    public async Task PublicMethodsRejectDisallowedCharacters(string key)
    {
        var cache = CreateCache();
        await cache.PutAsync("existing", [1], CancellationToken.None);
        long accounted = cache.AccountedBytes;

        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.GetAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(key, [2], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.PutAsync(
                key, [2], TimeSpan.FromSeconds(1), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => cache.DeleteAsync(key, CancellationToken.None));

        Assert.Equal(accounted, cache.AccountedBytes);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("\uD83D\uDE00")]
    [InlineData("é")]
    public async Task PublicMethodsAcceptVisibleKeysContainingSupportedCharacters(string key)
    {
        var cache = CreateCache();

        await cache.PutAsync(key, [1], CancellationToken.None);

        Assert.Equal([1], (await cache.GetAsync(key, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task KeyEqualityIsCaseSensitiveAndDoesNotNormalizeUnicode()
    {
        var cache = CreateCache();
        await cache.PutAsync("Key", [1], CancellationToken.None);
        await cache.PutAsync("key", [2], CancellationToken.None);
        await cache.PutAsync("é", [3], CancellationToken.None);
        await cache.PutAsync("e\u0301", [4], CancellationToken.None);

        Assert.Equal([1], (await cache.GetAsync("Key")).Value);
        Assert.Equal([2], (await cache.GetAsync("key")).Value);
        Assert.Equal([3], (await cache.GetAsync("é")).Value);
        Assert.Equal([4], (await cache.GetAsync("e\u0301")).Value);
    }

    [Fact]
    public async Task PublicMethodsRespectCancellation()
    {
        var cache = CreateCache();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.GetAsync("key", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.PutAsync("key", [1], cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.PutAsync("key", [1], TimeSpan.FromSeconds(1), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.DeleteAsync("key", cancellation.Token));

        Assert.False((await cache.GetAsync("key", CancellationToken.None)).Found);
    }

    [Fact]
    public async Task ConcurrentAccessDoesNotCorruptIndependentKeys()
    {
        const int workerCount = 16;
        const int operationCount = 100;
        var cache = CreateCache();

        var operations = Enumerable.Range(0, workerCount).Select(async worker =>
        {
            var key = $"key-{worker}";

            for (var operation = 0; operation < operationCount; operation++)
            {
                byte[] value = [(byte)worker, (byte)operation];
                await cache.PutAsync(key, value, CancellationToken.None);

                var result = await cache.GetAsync(key, CancellationToken.None);
                Assert.True(result.Found);
                Assert.Equal(value, result.Value);
            }

            return key;
        });

        var keys = await Task.WhenAll(operations);

        foreach (var key in keys)
        {
            Assert.True((await cache.DeleteAsync(key, CancellationToken.None)));
        }
    }

    private static InMemoryKeyValueCache CreateCache() => new();

    private static InMemoryKeyValueCache CreateCache(TimeProvider timeProvider) => new(timeProvider);

    public static TheoryData<string> DisallowedKeys() =>
        new()
        {
            "\0",
            "\t",
            "before\u007Fafter",
            "\u2028",
            "\u2029",
            "\u200B",
            "\u200E",
            "\u2060",
            " ",
            "\u00A0",
        };

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => timestamp;

        public void Advance(TimeSpan duration)
        {
            timestamp += duration.Ticks;
        }
    }
}

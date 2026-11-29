# Waymark Cache

Waymark is an **educational distributed-systems project** that builds a key/value
cache in C#/.NET. It prioritizes explicit correctness guarantees, bounded resources,
reproducible failures, and learning each systems concept in small reviewable steps.

> **Learning-focused, production-minded, not production-ready.** Waymark is a place
> to study routing, replication, consistency, failure handling, observability, and
> performance with careful engineering discipline. It should not be used as an
> authoritative data store or as a production Redis replacement.

## Prerequisites

- .NET SDK 10.0.301 or a later patch release
- Docker Engine or Docker Desktop

## Build and test

```bash
dotnet restore Waymark.Cache.slnx
dotnet build Waymark.Cache.slnx --no-restore
dotnet test Waymark.Cache.slnx --no-build
```

To run the same validation in a container:

```bash
docker compose run --rm test
```

## Chapters 1-3: in-memory cache with TTL and bounded LRU

`IKeyValueCache` is the API boundary for a single-node, process-local cache. It
stores non-null byte arrays under non-null, non-empty string keys. The string
comparison is ordinal.

- `GetAsync` returns a `CacheLookupResult`. A missing entry has `Found == false`
  and `Value == null`; a found value is never null.
- `PutAsync(key, value, token)` stores a new defensive copy without expiration
  and replaces any existing value and expiration policy.
- `PutAsync(key, value, ttl, token)` accepts a strictly positive relative
  `TimeSpan`. At write time, the cache converts it to an absolute deadline on a
  monotonic clock. An entry is expired when the current monotonic time is
  greater than or equal to that deadline.
- Expiration is lazy. `GetAsync` treats an expired entry as missing and removes
  it; there is no background scan or periodic cleanup. A pressured write also
  scans for expired entries and reclaims them before evicting a live entry.
- Replacing an entry replaces its complete expiration policy. A no-TTL write
  clears an older deadline, while a TTL write starts a new deadline from its
  own write time. Deleting an entry also removes its deadline.
- `DeleteAsync` returns whether a value existed before the deletion.
- `PutAsync` rejects a null value, and the TTL overload rejects zero or negative
  durations with `ArgumentOutOfRangeException`. Every method rejects a null key
  with `ArgumentNullException` and an empty key with `ArgumentException`.
- Each cache has a positive payload-byte `CapacityBytes` limit. The default is
  `InMemoryKeyValueCache.DefaultCapacityBytes` (64 MiB), and both `capacityBytes`
  constructors require an explicit positive limit.
- An entry costs the UTF-8 byte count of its string key plus the length of its
  stored byte-array value. This is a logical, cache-managed payload budget; it
  deliberately excludes array/string/object headers, dictionary and linked-list
  storage, runtime padding, and temporary defensive copies. It is not a guarantee
  about the process's total allocated memory.
- `AccountedBytes` reports the current logical payload usage while holding the
  same lock as cache operations. A completed successful write never leaves usage
  above `CapacityBytes`.
- Recency is an operation order, not a timestamp. Found reads, successful writes,
  and overwrites move an entry to the most-recently-used end. Misses, validation
  failures, canceled operations, and rejected writes do not alter recency. When
  pressure remains after expired entries are reclaimed, entries are evicted from
  the least-recently-used end until the incoming write fits.
- An eviction-pressure write first scans the linked recency list for enough expired
  entries. That stale scan is O(n) when no expired entries can be reclaimed; after
  it, each selected live LRU node is removed in O(1).
- An individual entry larger than the total capacity is rejected with
  `CacheEntryTooLargeException`, before cloning, expiration cleanup, overwrite
  removal, eviction, or any other cache-state change. Its attempted and configured
  byte counts are available on the exception.
- Overwrites first account for removal of the old entry, then apply the new
  payload as one atomic decision. Deletion and lazy expiration release accounted
  bytes. Expired entries may remain counted until they are requested or a write
  needs capacity.
- Every method checks its `CancellationToken` before validation and immediately
  before changing or reading cache state. A canceled operation has no effect.
- Values are copied both on put and on get. Mutating a caller's original array or
  a returned result therefore cannot mutate cache state.

The asynchronous method signatures preserve a client-compatible shape for later
chapters, although the in-memory implementation currently completes without I/O.

`InMemoryKeyValueCache` uses `TimeProvider.System` by default. Tests can inject
another `TimeProvider` and control its monotonic timestamp without sleeps or
timing tolerances.

Access is thread-safe. Mutating and lookup operations are serialized in completion
order: the state change occurs before its already-completed `Task` is returned, so
the last completed operation on a key wins. A later overlapping `PutAsync` can
replace an earlier one, while a later overlapping `DeleteAsync` can remove it.

```csharp
var cache = new InMemoryKeyValueCache(capacityBytes: 1_000_000);
var cacheWithClock = new InMemoryKeyValueCache(1_000_000, timeProvider);
```

The cache currently uses only LRU eviction. It deliberately has no periodic
expiration, eviction-policy switching, metrics, networking, persistence,
replication, membership, routing, distributed clock synchronization, or
distribution.

## Learning workflow

Each chapter follows:

1. Learn the concept and its failure modes.
2. Record the design, invariants, and alternatives.
3. Implement the smallest bounded vertical slice.
4. Test normal, boundary, concurrent, and failure behavior.
5. Review the code and explain the result before continuing.

## Project structure

- `src/Waymark.Cache` - cache implementation and public contracts
- `tests/Waymark.Cache.Tests` - unit and invariant tests

Waymark does not target Redis command, protocol, or cluster compatibility unless a
later optional chapter explicitly adds that subset.


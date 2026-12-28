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
- Docker Engine or Docker Desktop (optional; only needed for container validation)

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
stores non-null byte arrays under non-null string keys. A key must contain at
least one non-whitespace character, contain well-formed Unicode, and encode to at
most `InMemoryKeyValueCache.MaxKeyLengthBytes` (1,024) UTF-8 bytes. Control,
format, line-separator, and paragraph-separator characters are rejected,
including NUL, ASCII controls, bidi controls, and zero-width format characters.
Ordinary spaces may occur inside otherwise non-blank keys, and valid surrogate
pairs remain supported.

The string comparison is ordinal: it is case-sensitive and does not normalize
Unicode. `Key` and `key` are distinct, as are composed `é` and decomposed
`e\u0301`; callers must normalize externally if they want canonical-equivalent
forms to address the same entry. Capacity accounting and snapshot/network
boundaries use UTF-8 bytes, while .NET's internal UTF-16 representation remains
an implementation detail.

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
  with `ArgumentNullException` and an empty or malformed Unicode key with
  `ArgumentException`.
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
expiration, eviction-policy switching, metrics, networking, replication,
membership, routing, distributed clock synchronization, or distribution.

## Chapter 4: explicit snapshots

`InMemorySnapshotStore` saves and loads a single-node, point-in-time cache
snapshot; it does not change `IKeyValueCache` or persist mutations automatically.

```csharp
using var snapshots = new InMemorySnapshotStore();
await snapshots.SaveAsync(cache, "cache.snapshot");
var recovered = await snapshots.LoadAsync("cache.snapshot", capacityBytes: 1_000_000);
```

An existing snapshot restores its recorded capacity, values, and LRU order. If
the file or its parent directory is missing, loading returns an empty cache with
the supplied capacity (64 MiB by default). Invalid, truncated, corrupted, or
unsupported snapshots throw `CacheSnapshotException`; ordinary I/O failures are
not treated as an empty cache.

Recovery limits snapshot files to
`InMemorySnapshotStore.DefaultMaxSnapshotBytes` (128 MiB) by default. A
`SnapshotLoadOptions` overload allows callers to choose a different positive
limit. The `SnapshotSaveOptions` overload applies the same physical limit before
publishing a snapshot, so a save within the matching policy cannot produce a
file that load would reject. An oversized save leaves the cache and any previous
snapshot unchanged.

Recovery separately limits the snapshot's recorded logical `CapacityBytes` to
`InMemorySnapshotStore.DefaultMaxRestoredCapacityBytes` (128 MiB) by default.
`MaxRestoredCapacityBytes` can be configured through `SnapshotLoadOptions` and is
checked from the header before entries are parsed or a cache is restored.
`SnapshotSaveOptions` applies the corresponding limit before publication. The
file-size limit is checked before digest calculation or entry allocation; it
bounds physical input and parsing work independently of existing per-entry
logical capacity validation. Recovery into a cache still uses memory
proportional to the restored logical payload.

The restored-capacity policy applies only to existing snapshots. When a file is
absent, loading still creates an empty cache with `DefaultCapacityBytes`.

Capture holds the cache lock while traversing entries and skips expired entries
without changing the live cache. Values written after capture are not present in
the snapshot.
Snapshots do not persist a process-specific monotonic timestamp: they record
remaining TTL and UTC capture time. Recovery subtracts elapsed wall-clock time,
omits expired entries, then starts new monotonic deadlines. Recovery rejects a
clock earlier than capture. Clock corrections that do not result in such a
rollback can still cause early or late expiration; accurate elapsed time across
restarts requires a trustworthy clock. Delays between wall and monotonic clock
samples can also make recovered entries expire early.

Version 1 uses little-endian numeric fields: eight-byte magic `WAYCACHE`, an
Int32 version, Int64 capacity and UTC ticks, and Int32 entry count. Entries
follow an Int32 flags field (zero in version 1). Entries in LRU-to-MRU order
contain an Int32 UTF-8 key byte length, the strict UTF-8 bytes, an Int32 value
length and value bytes, and Int64 TTL ticks (`-1` means no expiration). A SHA-256
digest follows and covers all preceding bytes. Loading rejects malformed UTF-8
and every key that violates the public cache-key contract. Keys use the same
UTF-8 representation for capacity accounting and future networking. The digest
detects accidental corruption, not malicious tampering. Snapshot files are not
encrypted or authenticated and should be stored in a trusted, access-controlled
location.

Saving writes a unique temporary file in the destination directory, flushes file
data, and replaces the target. Failure or cancellation before replacement leaves
the previous snapshot unchanged. Atomic replacement depends on the filesystem;
the containing directory is not explicitly synced, so a successful save does not
guarantee the rename survives power loss. A store instance serializes its own
saves; callers must coordinate other instances and processes targeting the same
path. Dispose the store only after its operations complete. Snapshot capture and
recovery consume additional memory proportional to the saved entries.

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


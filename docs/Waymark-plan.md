# Waymark project plan

## Goal

Waymark is an educational distributed-systems project that builds a byte-oriented
key/value cache in small, reviewable chapters. The project should make difficult
systems concepts concrete through explicit correctness guarantees, controllable
failure, reproducible tests, bounded resource use, and clear operational behavior.

Waymark is **production-minded, not production-ready**. It is not intended to be
an authoritative data store or a Redis replacement. Roadmap items are learning
milestones: future chapters should be designed to teach one bounded concept, not
to promise compatibility or production completeness.

## Principles

1. **Correctness is explicit.** Each chapter states its observable semantics,
   invariants, failure behavior, and concurrency model before implementation.
2. **Keep units of learning small.** Introduce one primary systems concept at a
   time and avoid unrelated features in the same chapter.
3. **Prefer deterministic tests.** Clocks, failure injection, scheduling, and
   randomized scenarios must be controllable and reproducible. Tests do not
   depend on sleeps or timing tolerances when deterministic control is possible.
4. **Bound resources and behavior.** Capacity, queues, retries, request sizes,
   deadlines, and background work receive explicit limits as they are introduced.
5. **Preserve isolation.** Public callers cannot mutate internal values. A later
   operation replaces the complete state and policy of an earlier value.
6. **Separate policy from mechanism.** TTL, eviction, routing, consistency, and
   retry choices should remain explainable independently from storage and wire
   protocols.
7. **Measure before optimizing.** Benchmarks are used to answer a stated question;
   they do not replace correctness and invariant tests.
8. **Expose failure honestly.** Validation, cancellation, overload, timeout,
   replication, and persistence failures must not be hidden by success-shaped
   fallbacks.
9. **Document tradeoffs.** Every chapter records alternatives, constraints, and
   deliberate exclusions as part of the learning outcome.
10. **Remain portable and reproducible.** The local, CI, and container workflows
    run the same code and supported .NET toolchain.

## Foundation

The project foundation is a containerized C#/.NET solution:

- a `Waymark.Cache` library containing public contracts and implementation;
- an xUnit contract/invariant test project;
- a pinned, reproducible .NET SDK version;
- deterministic solution builds and warning-as-error analysis;
- a Docker workflow for the same restore, build, and test sequence used locally;
- GitHub Actions for continuous validation; and
- documentation that evolves with public behavior and chapter status.

The initial API is byte-oriented and asynchronous to keep the client shape useful
for later chapters. The in-memory implementation may complete synchronously
without pretending to provide I/O it does not yet perform.

## Repeated chapter workflow

Every chapter follows the same reviewable loop:

1. **Learn.** Explain the systems concept, the motivating failure, and the
   invariants that matter.
2. **Design.** Record the smallest API and internal state needed, relevant
   alternatives, and non-goals.
3. **Implement.** Make a bounded vertical slice that preserves prior guarantees.
4. **Test.** Cover normal behavior, exact boundaries, invalid input, cancellation,
   concurrency, failure injection, and resource limits where applicable.
5. **Review.** Inspect semantics and races before adding the next chapter.
6. **Reflect.** Update the roadmap, examples, tradeoff notes, and definition of
   done with what the chapter proved or intentionally left unresolved.

No future chapter is considered complete merely because a happy-path feature
exists. Its stated guarantees and deterministic failure cases must also be
demonstrated.

## Roadmap

### Chapter 1: minimal in-memory cache - completed

Deliver a thread-safe, process-local cache with:

- explicit found/missing lookup results;
- ordinal string-key semantics with no case-folding or Unicode normalization;
- a 1,024-byte UTF-8 key limit and rejection of blank, control, separator, and
  format-character keys;
- non-null, non-blank key validation and non-null byte values;
- rejection of malformed UTF-16 at the cache API and malformed UTF-8 at the
  snapshot boundary;
- defensive copies on both write and read;
- cancellation checks before validation and before state access;
- serialized lookup, mutation, and deletion;
- replace and delete semantics that define the last completed operation on a
  key; and
- public contract tests for validation, isolation, cancellation, and concurrent
  independent keys.

Status: **Completed** in the first implementation chapter.

### Chapter 2: deterministic TTL expiration - completed

Add lazy expiration without changing the existing no-expiration write path:

- a relative `TimeSpan` TTL input on a separate `PutAsync` overload;
- a strictly positive TTL validation rule;
- an absolute deadline derived from a controllable monotonic `TimeProvider`;
- expiration at exactly the deadline and afterward;
- lazy removal of a requested expired entry;
- replacement semantics that clear or recompute the complete expiration policy;
- deletion semantics that cannot resurrect an older value; and
- deterministic boundary and overwrite tests with no sleeps.

Background cleanup, capacity, and eviction remained outside this chapter.

Status: **Completed** in the second implementation chapter.

### Chapter 3: bounded capacity and eviction - implemented

This chapter introduces an explicit logical payload-byte capacity and LRU.
Entries cost the UTF-8 key bytes plus byte-array value bytes; runtime/container
overhead is deliberately excluded. Successful found reads, writes, and overwrites
promote entries to MRU. On write pressure, expired entries are reclaimed before live
entries are evicted from the LRU end. Oversized entries are rejected without
changing state. Overwrite, delete, and expiration paths keep accounting within the
configured bound under serialized concurrent access.

The constructors preserve a 64 MiB default for compatibility while allowing an
explicit user limit. Deterministic tests cover exact fits, UTF-8 accounting,
oversized admission, multiple LRU victims, stale-first cleanup, overwrite deltas,
failure/cancellation atomicity, and concurrent capacity pressure.

Periodic expiration, other eviction policies, and persistence remain out of scope.

Status: **Completed** in the bounded-capacity implementation chapter.

### Chapter 4: persistence and recovery - current

The first slice is an explicitly requested single-node snapshot. Its versioned
binary format retains capacity, UTF-8 keys, values, LRU order, remaining TTL, and a
corruption-detection digest. Recovery subtracts wall-clock time since capture,
rejects a recovery clock earlier than capture, and establishes new monotonic
deadlines. Clock adjustments can still affect expiration across restarts.

Writes use a same-directory temporary file, flush its contents, and replace the
target; rename atomicity depends on the filesystem, and directory metadata is not
explicitly flushed. Snapshots contain point-in-time state only, and writes after
capture are not durable until another snapshot. Compare this with an append-only
journal or hybrid design before adding replay, compaction, or stronger durability.
Save and load share a 128 MiB physical-size policy by default, with compatible
options-based overloads for callers that need another positive limit. Save
calculates the complete size before opening a temporary file, and limit failure
preserves the cache and any previously published snapshot.

UTF-8 is the common external representation for key limits, capacity accounting,
snapshots, and the future network protocol. The project has no released
compatibility commitment, so the development snapshot version may change
directly when its contract changes; invalid-key snapshots are rejected.

Recovery applies a configurable 128 MiB default file-size limit before hashing or
parsing a snapshot. A separate, also configurable 128 MiB limit on recorded cache
capacity is checked from the header before entries are parsed or a cache is
restored. Save applies both corresponding limits before publication. These
policies bound physical input and restored logical scale independently while
preserving the format's existing capacity and per-entry validation. Restoring a
valid cache still requires memory proportional to its payload.

Status: **Completed** in the snapshot persistence and recovery chapter.

### Chapter 5: networking and protocol - current

Add a bounded client/server protocol over a chosen transport. Define framing,
message correlation, request size limits, timeouts, cancellation, malformed input,
partial reads, and clean connection shutdown. Keep protocol DTOs separate from
the cache contract and test them with scripted transports and framed fixtures.

### Chapter 6: routing and sharding

Distribute ownership across nodes with a documented routing algorithm, initially
favoring a simple consistent assignment before evaluating consistent hashing and
virtual nodes. Define key placement, rebalance boundaries, missing-owner behavior,
duplicate routes, and transient topology changes. Test routing stability, node
add/remove behavior, and deterministic ownership.

### Chapter 7: replication and failure handling

Replicate entries across a small, explicit replica set. Choose and document read
and write quorum semantics, retry boundaries, replica roles, request fencing,
conflict handling, and behavior when quorum cannot be reached. Inject partial
success, reordered responses, duplicate requests, slow nodes, and network
partitions. Keep consistency claims aligned with the implemented mechanism.

### Chapter 8: consistency and coordination

Study versioning, conflict detection, leases, fencing tokens, read-your-writes
options, and repair. Compare stronger and weaker consistency modes without
claiming that a distributed system provides guarantees its failure model cannot
support. Add session-visible or explicit-consistency APIs only when their
semantics can be tested under partitions and reordering.

### Chapter 9: membership and cluster control

Introduce node discovery, liveness, and topology agreement. Distinguish
application reads from control-plane state, establish heartbeats and suspicion
timeouts, and make membership transitions observable. Test stale membership,
split-brain risk, simultaneous joins, failed removals, and converging views without
depending on real network delays.

### Chapter 10: observability

Define metrics, structured logs, traces, and health/readiness signals around cache
hits and misses, expiration, eviction, replication, quorum, queueing, latency, and
recovery. Use bounded cardinality for labels, correlate operations across nodes,
and avoid logging sensitive values. Establish testable dashboards or queries and
operational scenarios for degraded behavior.

### Chapter 11: overload and backpressure

Add admission control and bounded execution resources. Define queue capacity,
in-flight limits, deadlines, retry budgets, shedding priorities, and overload
responses. Validate that pressure is propagated instead of converted into
unbounded background work, memory growth, or retry storms. Include slow-consumer,
saturated-node, and recovery-from-overload tests.

### Chapter 12: operations, upgrades, and resilience

Bring the chapters into an operable system with configuration validation, safe
startup and shutdown, rolling upgrades, protocol/schema compatibility, backup and
restore, certificate or secret rotation patterns, incident diagnostics, and
resource monitoring. Run repeatable scenarios for node loss, disk-full recovery,
corrupt data, partitions, and rolling-version coexistence. Document recovery
objectives as testable exercise outcomes, not unsupported guarantees.

## Optional capstones

Capstones extend learning only after the core roadmap invariants are stable:

- **Protocol compatibility subset:** implement a small, documented subset of a
  familiar cache protocol for client interoperability, without claiming full
  compatibility.
- **Consistency comparison:** run the same workload under multiple read/write
  modes and explain availability, staleness, and failure tradeoffs.
- **Performance lab:** benchmark a defined workload, identify a bottleneck, change
  one mechanism, and compare correctness-preserving results.
- **Chaos lab:** repeatedly inject process, network, disk, and clock/control-plane
  failures against explicit invariants.
- **Recovery drill:** rehearse backup, restore, and node replacement with
  measured recovery time and data-integrity checks.
- **Design retrospective:** map each chapter back to the motivating distributed
  systems concept, rejected alternatives, and remaining limitations.

## Definition of done

A chapter is done only when all applicable conditions are true:

- its learning objective, scope, semantics, and non-goals are documented;
- public API and failure behavior are documented;
- normal, boundary, validation, cancellation, concurrency, and relevant failure
  cases are covered by deterministic tests;
- existing isolation and API compatibility guarantees remain intact, or an
  intentional breaking change is documented and reviewed;
- bounded resource behavior and overload implications are addressed when the
  chapter adds queues, capacity, retries, persistence, or networking;
- local and containerized build/test workflows pass with warnings treated as
  errors;
- the implementation can be explained in terms of its invariants rather than
  only its happy path;
- operationally meaningful metrics or diagnostics are added when the chapter
  introduces a distributed or recoverable subsystem; and
- a review records tradeoffs, known limitations, and the clean entry point for
  the next chapter.

## Non-goals

Unless a later chapter explicitly adds and documents a narrow subset, the roadmap
does not promise:

- Redis command, wire-protocol, cluster, or persistence compatibility;
- use as an authoritative or durable production datastore;
- unbounded cache capacity, queues, retries, replication, or recovery history;
- automatic global time synchronization or wall-clock-correct TTL across nodes;
- arbitrary network, security, or operational hardening;
- a complete consensus protocol or production membership subsystem;
- multi-region deployment, geo-routing, or cross-region transaction semantics;
- a feature-rich client ecosystem; or
- performance claims without reproducible measurements and bounded conditions.

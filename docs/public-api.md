# Public API and lifetime contracts

This guide tracks the root library contracts since the T25 API review. The [compatibility report](compatibility/root-1.0.md) maps behavior to evidence. The package READMEs contain detailed examples. [Performance and operational tuning](performance.md) records matched Go and .NET xDS fan-out behavior, container GC sizing and Kestrel backlog guidance. The [original release checklist](releases/root-1.0.md) records the first candidate’s identity and verification.

## Package boundaries and versions

Protocol owns generated messages, gRPC contracts and original PGV definitions. Validation.Annotations owns shared derived annotation definitions without an evaluator. Core references Protocol and supplies transport-independent behavior. ASP.NET Core references Core and provides hosting. Only the separate optional Validation project adds the source-built evaluator and CEL. Core-only consumption must retain that separation.

Every maintained library targets `net10.0`; the SDK is pinned in `global.json`. Older .NET targets, trimming and Native AOT have no acceptance proof. Generated protobuf full names and wire fields remain upstream identities. The three documented C# generator corrections in [BINDINGS.md](../schemas/BINDINGS.md) change colliding CLR member names only. Do not load overlapping generated binding packages.

[1.0.0-rc.4](releases/1.0.0-rc.4.md) is a release candidate for all five packages. The [publication workflow](releases/PUBLISHING.md) targets NuGet.org and GitHub Packages. Stable 1.0 remains pending.

Core uses the package ID `Knightfall.Envoy.ControlPlane`. The other four packages add `.Protocol`, `.Validation.Annotations`, `.AspNetCore` and `.Validation`. Namespaces and assembly names retain their existing `Envoy.ControlPlane` identities. Clean consumers verify the package graph and assembly identities. The [T26 report](plan/T26-VALIDATION-CONFORMANCE.md) defines the optional evaluator’s conformance scope and exceptions.

Before a final release, review source and schema updates against both the public C# API and the wire and behavior contracts. Record breaking changes in the release notes.

## Retained data and publication

| Surface | Caller contract |
|---|---|
| `ResourceEntry`, `ResourceCollection`, `Snapshot` | Retained messages and indexes stay stable. Create replacements for updates. No deep cloning or mutation isolation is promised. Duplicate resource names select the last entry. |
| `IResourceSnapshot` | Support stable resource/version reads, nullable absent groups, explicit Delta version-map construction and arbitrary application type URLs. `Snapshot` itself supports the twelve selected known families. |
| `SnapshotCache.SetSnapshotAsync` | Retain the snapshot and await eligible enqueueing. No automatic consistency/semantic validation, ACK wait or cross-type transaction. Cancellation after installation can leave the new snapshot retained. A canceled queued wait can finish before installation. |
| Snapshot versions | Caller-supplied opaque per-type strings. Delta versions derive from deterministic protobuf payloads. TTL/type-version changes alone do not change resource hashes; cross-language hash bytes are not guaranteed. |
| `EnsureConsistent` | Explicit selected EDS/RDS reference-set checks, including scoped routes and HCM references. No universal semantic validation or Envoy acceptance guarantee. |
| `GetStatusInfo` | Synchronized live node/watch/request-time status. A key without a snapshot loses its status after its last pending SotW or Delta watch ends. |
| `ClearSnapshot` | Removes the retained snapshot and indexed status. Existing watches stay open and remain caller-owned, and later publications cannot find those registrations. |
| `LinearCache` | One arbitrary type URL, caller-supplied names and optional version prefix. Keep publication input collections stable until completion and retained messages stable until replacement. Update counters follow source behavior, including no-op updates. |
| `MuxCache` | Copies the ordinal child index, uses separate SotW/Delta classifiers and shares the SotW classifier with Fetch. Classifiers support concurrent calls. Children remain caller-owned; the mux adds no cross-cache publication lock or transaction. |

SnapshotCache serializes snapshot publication and heartbeat delivery for each cache key. A later publication for the same key can wait for Delta preparation or for an earlier response to enqueue. Backpressure occurs when enough eligible watches share the ordered SotW ADS queue (12 entries) or the Delta queue (24 entries), or when an application supplies a small or slow writer. The wait can continue until the reader drains the queue, the publication is canceled, or the watch is disposed. Other node keys can publish while a writer waits or while a built-in snapshot prepares its Delta versions. Cache indexes and watch selection still use shared synchronization. This differs from the pinned Go cache's cross-node publication order. Applications that need an order across keys can await their publications in sequence. Writers shared across node keys must support concurrent calls.

`ClearSnapshot` is local cleanup for a key whose streams and watches have closed. It sends no deletion responses and leaves any configuration Envoy has accepted in place. A new request or reconnect can register a new watch. Use `SetSnapshotAsync` to publish updates, rollbacks or withdrawals to connected proxies. In-flight and queued operations for a cleared key keep their place and can still deliver or install a snapshot. Publication state is released when the last operation for that key settles. See [live updates, rollbacks and clearing](usage.md#live-updates-rollbacks-and-clearing) and [memory footprint and node lifecycle](performance.md#memory-footprint-and-node-lifecycle).

LinearCache serializes publication across its single resource index. Matching wildcard watches can share read-only version metadata. Each delivery retains its originating request and owns its mutable protobuf envelope. Both caches invoke caller-provided channel writers outside cache synchronization. Lazy responses may fail when materialized after a successful watch delivery. `TimeSpan` carries 100 ns precision.

## Channels, cancellation and disposal

`IConfigWatcher.CreateWatch` and `CreateDeltaWatch` take a caller-owned `ChannelWriter` and return one cancellation registration. Producers establish delivery order at the writer. Releasing one registration must leave a shared writer open. If delivery owns pending asynchronous work, implement `IAsyncDisposable` and settle those writes before subscription mutation. The stream awaits that interface. Custom producers implement the writer overloads; the two-argument extensions adapt them for callers that await one result.

One-shot delivery does not transfer ownership of the shared channel or snapshot. Keep requests and subscription views stable until the watch completes or is disposed. Cancel or release the current registration before mutating its subscription. A producer may deliver immediately or throw during registration. Dispose an await-one registration to cancel a pending read, then observe completion/cancellation; delivery does not imply task continuations have already run.

Core streams own their input enumeration and watch registrations. Inputs, writers and hooks must cooperate with the combined call/host cancellation token. Cleanup releases owned work and invokes close once, including after rejected open. Host adapters propagate `ApplicationStopping`; Kestrel's graceful drain follows ordinary host settings. No forced-abort callback mechanism or extra cleanup timer is added.

`RunHeartbeatsAsync` is a caller-started SotW task using the cache's `TimeProvider`. Each tick can start one refresh per node with an eligible pending watch. While a node has a refresh waiting on publication or delivery, later ticks continue refreshing other nodes. A refresh selects current watches and resources after it acquires the node's publication slot. Cancel and await the loop to settle its in-flight work and dispose its timer. Stopping it leaves the cache and pending watches usable. No cache expiry or automatic Delta scheduler follows from TTL encoding. See the [proxy limitation](plan/T23-ROOT-ENVOY.md) before selecting this path for a released Envoy.

## Options and extension points

| Setting / extension | Default or behavior |
|---|---|
| `SnapshotCache(ads: ...)` | False. Opt-in source readiness checks require requested exact names to cover retained resources. Readiness and stream ordering are independent. |
| `SotwOptions.OrderedAds` | False. Only SotW ADS uses the shared bounded ordered FIFO when enabled. It does not create an atomic application transaction. |
| SotW/Delta `MaxAdsResourceTypes` | 64 distinct type URLs per ADS stream. Set a positive limit for your catalog. Existing subscriptions can continue at the limit. |
| SotW/Delta `MaxAdsRequestBytes` | 4 MiB (4,194,304 bytes) across the latest normalized protobuf request for each type on one ADS stream. Includes inherited node data, names, version maps, nonces and unknown fields. Ordered SotW adds the original dispatch key’s UTF-8 length if a hook rewrites the type. The value must be positive. |
| Delta `MaxSubscriptionEntries`, `MaxSubscriptionCharacters` | 16,384 entries and 1,048,576 UTF-16 code units for retained explicit names, prefixes, pending wildcard resets, and client-supplied version map keys and values across a dedicated or ADS Delta stream. Both limits apply after callback changes and before cache dispatch. |
| SotW/Delta `DisableLegacyWildcard` | False. Initial empty subscriptions use the source legacy wildcard behavior by default. |
| SotW/Delta `LegacyWildcardDisabledTypes` | Empty ordinal type-URL set. Explicit wildcard subscriptions remain supported. Keep supplied option collections stable while servers use them. |
| `INodeHasher`, `TimeProvider` | Node ID routing and system clock by default; callers can replace either. Node IDs are routing data, not authorization. |
| `IResourceSnapshot`, `IConfigWatcher`, `IConfigFetcher` | Custom stable snapshots, channel producers and separate polling capability. Watch-only producers remain valid. |
| `ISotwResponse`, `IDeltaResponse` | Lazy or pass-through envelopes, originating request/context and returned-resource metadata. Follow the engine's separate SotW/Delta bookkeeping contracts. |
| `ISotwCallbacks`, `IDeltaCallbacks`, `IFetchCallbacks` | Optional asynchronous in-path hooks. Request hooks can mutate/reject, response hooks can change envelopes, close releases per-stream application state. No generic policy pipeline. |
| Protobuf `TypeRegistry` | Explicit descriptors for custom/opaque `Any` payloads in JSON/reference helpers. Hosting registry replacement must preserve required roots/wrappers. |
| `AddEnvoyControlPlane`, endpoint groups, `ILogger` | Ordinary singleton DI, gRPC/Kestrel, endpoint authorization and host logging. Application registration is retained. Supplied instances remain application-owned under normal DI rules. |

The ADS byte check runs after request hooks and normalization, before subscription changes and cache dispatch. SotW ignores stale nonces without replacing the existing charge. A successful replacement releases the previous charge for its type. Charges persist across response sends until replacement or stream close. Dedicated streams and Fetch are outside this budget. Protobuf size provides a consistent measure of request data. Managed heap usage also includes decoded objects, application state, response queues and in-flight messages. Configure transport limits and concurrent stream limits independently.

## Source-specific protocol and errors

SotW request hooks run after normalization and before stale-nonce filtering. Ordered ADS captures its dispatch type before the hook; ordinary mode uses the effective type afterward. SotW response hooks run after nonce/bookkeeping updates with the cache response's creation context, which can differ from the stream-open context.

Dedicated SotW and Delta streams accept the service type explicitly or implicitly. Both reject a different type before the request hook and check again after it returns. ADS dispatch remains multiplexed.

Delta drains queued responses before the request hook, which runs before node/type normalization. When replacing a watch, .NET also closes the old watch and drains the shared queue in order before updating the subscription and opening its replacement. This second drain extends the pinned Go behavior so replacement selection sees the returned versions of responses queued during the hook. Returned versions advance after a successful send. Its source loop does not apply SotW stale-nonce rejection or an ACK-committed ledger. NACKs in either mode do not roll back application snapshots. Fetch hooks run request, producer, materialization and response in order; the source Fetch response hook has no context/cancellation parameter. Producer failure or a missing envelope bypasses that response hook. A materialization failure invokes it with null; if the hook also fails, its exception takes precedence over the materialization failure.

| Failure | Observable contract |
|---|---|
| End-of-input / receive error | The selected source ends processing normally; cleanup can still fail. Writer, hook, materialization and protocol failures follow the separate contracts below. |
| Missing snapshot / mux key | `KeyNotFoundException`; mux delegates child errors directly. |
| Unchanged Fetch | `SkipFetchException`; HTTP gateway maps it, including ordinary wrapping, to empty 304. |
| Unsupported Fetch | `NotSupportedException` for LinearCache or a selected watch-only child. Hosting keeps streaming available. |
| Core protocol rejection | `SotwProtocolException` / `DeltaProtocolException` with protocol status. Adapters map InvalidArgument, Unavailable and ResourceExhausted to their gRPC equivalents. |
| Stream processing / callback error | Core retains the original exception, including for ordered SotW queue and drain failures. |
| Multiple processing / cleanup errors | Aggregate retains processing failure first and subsequent cleanup failures. Close is attempted once. |
| Application `RpcException` | The gRPC adapters retain the supplied status and trailers, including when a primary stream failure is aggregated with cleanup failures. |
| gRPC cancellation exception | `Cancelled` when the call or host is stopping. |
| Other gRPC handler exceptions | Fixed `Internal` detail for SotW and Delta or fixed `Unknown` detail for unary Fetch. The host logs the exception. |
| HTTP gateway | 200 protobuf JSON, empty 304 unchanged, 400 malformed JSON or unclassified read failure, 404 unknown path, 413 gateway body limit, 500 Fetch/materialization/format failure, empty 503 when host shutdown cancels a response before it starts. A host `BadHttpRequestException` keeps its HTTP status. Disconnects and shutdown after response start may end the request without an HTTP status. |

Error strings/order, JSON whitespace/property order and time precision are runtime adaptations. See the task evidence for exact tested paths. The library adds no retry policy, transport quota or authentication provider.

## Client and helpers

`SotwAdsClient` fixes one node/type, serializes operations and owns its active call. The application owns the invoker/channel and stable node. Explicit initialization sends the initial ACK; ACK advances accepted state before send, NACK retains the accepted version with the latest nonce, and reinitialization retains received state as the source does. Dispose cancels/releases the call; callers still await pending operations. Read cancellation can cancel the gRPC call. Reconnection, decoding and validation are application decisions.

Resource/reference helpers and `MessageConversions` use generated messages and stock Protobuf JSON. Conversion creates new messages, requires explicit opaque `Any` descriptors and can fail for malformed payloads or non-object Struct roots. Conventional names are compatibility labels; protobuf type URLs define extension identity. The [T20 map](plan/T20-HELPER-COMPATIBILITY.md) lists all selected symbols and necessary C# adaptations.

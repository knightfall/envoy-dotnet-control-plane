# Envoy.ControlPlane Core

NuGet package: `Knightfall.Envoy.ControlPlane` (Core). The assembly remains `Envoy.ControlPlane`.

Core provides resource entries, name/type mapping, partial snapshots, EDS/RDS reference checks, explicit per-resource Delta versions, one-shot watches, SotW/Delta SnapshotCache responses, subscription state and transport-independent stream processing with optional ordered SotW ADS. It references the authoritative Protocol bindings and has no hosting or optional validation/CEL dependency. The separate ASP.NET Core package supplies ten SotW, eleven Delta and nine unary Fetch service methods. Explicit caller-owned SotW heartbeat scheduling is available.

```csharp
using Envoy.Config.Listener.V3;
using Envoy.ControlPlane.Resources;

var listener = new Listener { Name = "listener", StatPrefix = "http" };
var snapshot = new Snapshot("config/v1", new Dictionary<string, IEnumerable<ResourceEntry>>
{
    [ResourceTypeUrls.Listener] = [new(listener, TimeSpan.FromSeconds(30))],
});

snapshot.EnsureConsistent(); // Optional EDS/RDS reference-set check.
snapshot.ConstructVersionMap(); // Explicit, cached Delta hashes.
string version = snapshot.GetVersion(ResourceTypeUrls.Listener);
string hash = snapshot.GetVersionMap(ResourceTypeUrls.Listener)!["listener"];
```

## Resources and snapshots

`ResourceCollection` indexes names with the last duplicate winning. Endpoint assignments use `ClusterName`; other generated messages use their protobuf string `name` field. `INamedResource` supports application naming. The built-in snapshot supports twelve known resource families; applications can implement `IResourceSnapshot` for arbitrary type URLs and use `Google.Protobuf.Reflection.TypeRegistry` for custom Any descriptors.

Messages must remain stable while retained. Publish replacement messages and snapshots when configuration changes. The library does not clone messages or guarantee mutation isolation. `GetResources` creates a fresh outer name index; `GetResourcesAndTtl` exposes the retained index through a read-only interface. Keep both retained messages and collection contents stable.

Type versions are caller-supplied opaque strings, compared for equality. An absent group returns a null resource index and empty version; an explicitly empty group retains its supplied version. The collection-based constructor supports independent versions per family. `GetVersionMap` returns null until `ConstructVersionMap` is called. Hashes use SHA256 over deterministic protobuf bytes; literal equality with Go hashes is not guaranteed across protobuf runtimes. TTLs and opaque type versions do not affect resource hashes.

Construction neither validates protobuf rules nor checks consistency. `EnsureConsistent` checks exact EDS/RDS resource-name sets, including listener default/standalone chains and scoped-route references. It does not establish Envoy runtime acceptance. Optional TTLs preserve absent versus zero values; .NET `TimeSpan` has 100 ns precision.

Behavior derives from the pinned upstream resource/cache implementation recorded in `upstream-baseline.json`. The package includes the upstream Apache-2.0 license. Repository evidence and source links are in `docs/plan/T05-RESOURCES-AND-SNAPSHOTS.md`.

## Watches and channels

`IConfigWatcher.CreateWatch` registers one SotW response with a caller-owned `ChannelWriter<ISotwResponse>` and returns an `IDisposable` cancellation registration. Producers establish order by writing directly to that destination; both stream modes consume channels directly. Await buffer space outside cache synchronization. Releasing one registration must leave the shared writer open. Implement `IAsyncDisposable` when delivery owns pending asynchronous writes: disposal must settle them before the stream changes subscription state. The stream discovers and awaits that interface. Delta uses the same contract through `CreateDeltaWatch(request, subscription, writer)`. Its two-argument extension is an await-one adapter. Custom producers must implement the writer overload.

A consumer owns its watch lifetime:

```csharp
using var watch = watcher.CreateWatch(request, subscription);
var response = await watch.Completion.WaitAsync(cancellationToken);
var discoveryResponse = response.GetDiscoveryResponse();
```

The two-argument extension shown above is an await-one convenience adapter over an individual channel. Disposing it cancels a pending read; disposing after delivery preserves the first result. Await completion or cancellation rather than assuming that task continuations have run when a producer returns. `Watch<T>` remains a standalone one-shot primitive. A custom watcher can throw during creation; response materialization can fail after delivery. `ISubscription` retains stable exact names, prefixes, wildcard state and returned versions. Response interfaces retain the originating request, version, returned metadata and `ResponseContext` cancellation/caller state.

## SnapshotCache

`SnapshotCache` stores snapshots by node ID by default. Applications can provide an `INodeHasher` and a standard `TimeProvider` for their clock. `await cache.SetSnapshotAsync(nodeId, snapshot)` retains the replacement and waits for eligible responses to enter their queues. It releases cache synchronization while waiting for space. It does not run validation or consistency checks or wait for a proxy ACK.

Snapshot publications and heartbeat refreshes for the same cache key run in sequence. Preparing Delta state, filling a shared response queue in ordered SotW ADS or Delta, or waiting on a slow application writer can delay later operations for that key. Other keys can still publish. Canceling a queued publication before it begins leaves the retained snapshot unchanged. Cancellation after installation can leave the new snapshot in place with eligible undelivered watches available for retry or disposal.

A watch stays pending when there is no snapshot or the subscription is up to date. An available update can enter the queue before `CreateWatch` returns.

`GetSnapshot` throws `KeyNotFoundException` when absent. `GetStatusInfo` returns a synchronized live view of the first retained node, watch counts and request times. For a key without a snapshot, the cache evicts the status when both pending watch counts reach zero. A caller holding the old view can still read it. Publication alone does not create status. An immediate or untracked registration for a published key still records status and request time.

Use `SetSnapshotAsync` to update, roll back or withdraw resources for a connected proxy. Give affected SotW types fresh opaque versions, including when restoring earlier payloads. Delta selects changes by per-resource content hash and reports previously tracked names that the replacement omits. See the [live snapshot guidance](https://github.com/knightfall/envoy-dotnet-control-plane/blob/main/docs/usage.md#live-updates-rollbacks-and-clearing) for version and removal examples.

Use `ClearSnapshot` for cache cleanup after the streams and watches for the key have closed. It removes the indexed snapshot and status while leaving existing watches open. Later publications cannot find those registrations, and Envoy can keep serving its last accepted configuration. An active publication and its queued successors keep their order for that key even if it is cleared and reused. The cache releases the publication state when all those operations settle. Dispose watches when the consumer exits. See [Performance and operational tuning](https://github.com/knightfall/envoy-dotnet-control-plane/blob/main/docs/performance.md) for measured Delta and SotW fan-out behavior, container memory sizing and retired-node cleanup guidance.

Normal responses retain request/version/context and serialize only when materialized. TTL entries use the standard discovery-resource wrapper. Delta cache watches have separate counts and request times. `DeltaServer` consumes these responses, and the separate ASP.NET Core package supplies Delta gRPC delivery.

The optional `new SnapshotCache(ads: true)` readiness gate preserves upstream's exact coverage rule: non-wildcard requested names must cover resources present in the snapshot. Failing that check during creation leaves an untracked pending registration. It also starts eligible publication writes in known-resource priority order. SnapshotCache follows the upstream selection path, including its prefix-only and overlapping wildcard/exact-name outcomes; repository fixtures document those limits.

## SotW streams and subscriptions

`SotwSubscription` implements the subscription contract using source-equivalent wildcard flags and exact/prefix sets. Initial empty requests retain legacy wildcard until the first explicit name, prefix or `*`; later empty requests do not reactivate it. `SotwOptions` can disable this legacy behavior globally or for ordinal type URLs, while explicit `*` remains available. `SetResourceSubscription` replaces names and cleans returned versions no longer covered by exact/prefix subscriptions. `SetReturnedResources` copies read-only response metadata into stream-owned bookkeeping, allowing a resource to be returned again after unsubscribe/re-subscribe without a snapshot version change.

Cancel or complete the current watch before changing subscription state. `MatchesResponse` checks all returned metadata names against the current exact/prefix/wildcard view, without materializing the payload; it supplies the source's obsolete-response predicate. `SotwServer` integrates this predicate into the processing loop. Subscription state is owned by the processing loop and adds no locks or generalized state-machine framework.

`SotwServer.StreamAsync` accepts an asynchronous request sequence, a serial asynchronous response writer, an implied type URL (empty for ADS) and stream `ResponseContext`. `new SotwOptions { OrderedAds = true }` selects a shared bounded FIFO only for ADS; the default uses an individual channel per watch. Cache readiness and stream ordering are independent options. Ordered replacement cancels the old registration, drains queued other-type responses and skips the superseded current type before changing its subscription. Returned-name filtering rejects late unsubscribed responses before materializing them. Queue capacity is twelve, matching the source; arbitrary type URLs use dictionary state and can exceed that count. Buffering waits rather than silently dropping responses. This does not establish an atomic cross-type transaction.

When using ADS, `SotwOptions.MaxAdsResourceTypes` and `DeltaOptions.MaxAdsResourceTypes` each default to 64 distinct type URLs during the life of a stream. This includes application-defined types. Set a positive value for catalogs that require a different limit. An additional type at the limit ends the stream with `ResourceExhausted`. Existing types can continue at capacity.

Both options classes expose `MaxAdsRequestBytes` with a positive default of 4 MiB. ADS charges the protobuf size of the latest normalized request for each type after request hooks. This includes names, type URLs, carried node data and version maps. Ordered SotW also charges the UTF-8 bytes of the original dispatch key if a hook changes the URL. Replacing the watch replaces its charge. Sending a response leaves the charge in place. A request over the aggregate limit ends the stream with `ResourceExhausted` before cache registration. Dedicated streams keep their existing behavior. Set transport and concurrency limits separately.

Dedicated and ADS Delta streams also default to 16,384 retained subscription entries and 1,048,576 UTF-16 code units across all their resource types. Configure positive limits through `DeltaOptions.MaxSubscriptionEntries` and `MaxSubscriptionCharacters`. The budgets count explicit names, prefixes, pending wildcard resets introduced by unsubscribe, and client-supplied version maps, including both names and versions. The initial version map counts until the first response for its type is sent. Later maps count while their request is watched and do not reseed versions. A single request may remove existing subscriptions and add replacements. Requests that exceed either limit end the stream with `ResourceExhausted`.

The server carries Node values, preserves callback order, replaces one-shot watches and assigns stream-wide nonces. `ISotwCallbacks` exposes optional asynchronous lifecycle hooks. Stale requests remain visible to request callbacks; NACKs do not trigger rollback. Ordered ADS captures the dispatch type before the request callback, while ordinary mode uses the effective type afterward, matching the source. Response hooks receive the cache creation context and an isolated envelope whose immutable payload bytes remain shared.

Call and host cancellation stop the owned input and release watches. Inputs, writers and hooks must cooperate with cancellation. Close runs once, including after rejected open. EOF and receive errors end normally. Protocol failures use `SotwProtocolException`. Core preserves the original exception for ordinary failures in the main response queue and during draining. When processing and cleanup both fail, the aggregate records the processing error first. See the repository T09/T10 evidence for acceptance and hosting boundaries.

`WellKnownFilterNames` retains the HCM and router aliases used by the original preview HTTP graph. `WellKnownNames` supplies the complete selected conventional-name inventory. See the conversion/helper section below. Extension identity comes from the typed-config protobuf URL. The upstream well-known-name package is deprecated. Continue using generated descriptors/`Any` for typed extensions.

## Delta streams and subscriptions

`DeltaSubscription` supplies stream-owned incremental exact/prefix/wildcard and returned-version state. Construct it once for a new type with initial resource versions; later `UpdateResourceSubscriptions` calls apply additions before removals without re-seeding. `SetReturnedResources` replaces owned metadata. Read-only collection/dictionary inputs fit generated requests and preserve caller ownership. Legacy unsubscribe-only behavior, wildcard/name removal markers and prefix metadata retention match the pinned source. `DeltaServer` owns initialization and updates. Register the endpoint separately. See `docs/plan/T13-DELTA-SUBSCRIPTIONS.md` for source traces and initialization boundaries.

`RawDeltaResponse` materializes cache responses lazily. Use `PassthroughDeltaResponse` for caller-owned envelopes and next-version metadata. The cache constructs version maps only when Delta watches require them. Changing only the system version leaves unchanged payloads suppressed. The pinned SnapshotCache Delta path does not select prefixes and its raw Delta envelope omits TTL. These limits, channel migration, cancellation behavior and fourteen actual Go comparisons are documented in `docs/plan/T14-DELTA-CACHE.md`.

`DeltaServer.StreamAsync` accepts an asynchronous Delta input and serial writer with the same transport-independent ownership pattern as SotW. Its shared channel drains before each request callback. Delta callbacks see requests before node/type normalization; first versions initialize each type once, and returned versions advance after successful sends. Old nonces and NACKs remain callback-visible and update subscriptions without SotW stale filtering. `DeltaOptions` controls legacy wildcard globally or per type. `IDeltaCallbacks` supplies serial asynchronous hooks; `DeltaProtocolException` classifies protocol failures. See `docs/plan/T14-DELTA-STREAMS.md` for ten actual pinned Go traces, exact native assertions and the separately documented adapter/network evidence.

## LinearCache

`LinearCache` manages one opaque type URL independently of nodes. Its constructor accepts an optional initial named-message index and version prefix. `UpdateResourceAsync`, `DeleteResourceAsync`, `UpdateResourcesAsync` and `SetResourcesAsync` publish asynchronous updates; keep input collections stable until each call completes and retain immutable message ownership until replacement. `GetResources()` copies only the outer index.

Both watch methods implement the existing channel-primary `IConfigWatcher` contract; the same await-one extension methods remain available. Exact/prefix/wildcard indexes avoid scanning unrelated watches and deduplicate delivery for overlapping subscriptions. SotW resource versions use update counters; Delta uses shared lazy payload hashes. Identical payload updates can therefore wake SotW while Delta stays pending. CDS/LDS return full matched SotW state; other types suppress later deletion-only replies.

Matching SotW or Delta wildcard watches on the same cache revision share read-only selections and returned versions. Each watch receives its own response envelope. Different key orders and explicit Delta resends require separate evaluation to preserve removal order and subscription behavior. See the [wildcard fan-out measurements](https://github.com/knightfall/envoy-dotnet-control-plane/blob/main/docs/performance.md#linearcache-wildcard-fan-out).

`NumResources` and the watch-count APIs expose synchronized diagnostics. `NumWatches(name)` sums matching index entries; `NumCacheWatches` counts distinct registrations. Disposal is idempotent and never closes the caller's writer. `FetchAsync` faults with `NotSupportedException`. See `docs/plan/T15-LINEAR-CACHE.md` in the repository for version-prefix/no-op behavior, exact source evidence and the intentional Go cancellation-counter difference. Mux routing and shared Fetch processing are documented below.

## MuxCache

`MuxCache` accepts an indexed set of caller-owned `IConfigWatcher` children and separate SotW/Delta classifiers. Fetch uses the SotW classifier. The routing index is copied with ordinal keys; classifiers must support concurrent callers. Watch calls pass the original request, subscription and channel writer and return the child's cancellation registration directly. Children retain their own publication coordination and lifetime.

`IConfigFetcher.FetchAsync(request, ResponseContext)` is an optional polling capability, separate from watching. The mux returns the selected child's task and preserves cancellation/state, responses and errors. Missing keys throw `KeyNotFoundException`; a watcher-only child reports unsupported Fetch. LinearCache implements the capability with its existing unsupported result and retains its token-based convenience method. SnapshotCache and the shared Fetch engine implement polling; the separate hosting package supplies gRPC and opt-in HTTP transports. See `docs/plan/T16-MUX-CACHE.md` in the repository for the source/native mapping and fixed-table API difference.

## TTL heartbeats

`SnapshotCache.RunHeartbeatsAsync(interval, ResponseContext)` runs a caller-owned `PeriodicTimer` using the cache's TimeProvider. Start one loop for the cache, cancel its context and await the task during shutdown. Each node can have one outstanding refresh. Later ticks can refresh other nodes while that operation waits for the same key's publication or for channel capacity. The timer is disposed and the cache remains usable. The loop is opt-in, and runtime Core adds no timer/hosting package dependency.

Heartbeats select pending SotW wildcard/exact TTL resources, retaining versions/returned metadata while omitting payloads and their serialization. A successful send releases the one-shot watch. Prefix-only selection and automatic Delta heartbeats are omitted at the pinned source revision; raw Delta TTL remains omitted, while prebuilt pass-through Delta envelopes retain caller fields. No cache-side expiry/deletion occurs. See `docs/plan/T17-TTL-HEARTBEATS.md` for lifecycle, interval constraints and source/native evidence. `docs/plan/T23-ROOT-ENVOY.md` records explicit caller-supplied Delta TTL refresh/expiry and the default released Envoy SotW CDS heartbeat limitation; the built-in SotW loop is not advertised as interoperable for that configuration.

## Fetch

`SnapshotCache` implements `IConfigFetcher`. `FetchAsync` hashes the request node and returns all resources for an empty name list, or literal exact names in request order, including duplicates. It ignores missing names; `*` and collection prefixes have no special selection meaning. Streaming ADS readiness and CDS/LDS full-state behavior do not alter polling. A missing node throws `KeyNotFoundException`; equal opaque versions throw `SkipFetchException`. Absent types have the empty version, so an empty requested version can also skip.

Fetch creates no watch/status entries or request timestamps. Its lazy response retains the original request/context and selected stable resources, uses normal TTL wrappers and exposes an empty returned-resource ledger. As in the source, the cache forwards cancellation context without rejecting an already-canceled immediate read. Application callbacks/producers may observe cancellation.

`FetchServer` consumes any `IConfigFetcher` and optional `IFetchCallbacks`. It calls the request hook, producer, materializer and response hook in that order. Request hooks may mutate or reject; response hooks may mutate the outgoing envelope and receive null if materialization failed. Producer failures and missing outer envelopes fail before response hooks. A materialization exception is rethrown unchanged after a successful response hook; if that hook itself throws, its exception takes precedence. The original response callback signature has no context/cancellation argument. See `docs/plan/T18-FETCH-GATEWAY.md` for source mapping and transport boundaries.

## Focused SotW ADS client

`Envoy.ControlPlane.Clients.SotwAdsClient` uses the generated ADS client with an application-owned `Grpc.Core.CallInvoker`. It fixes one node/type, opens/sends its initial request explicitly, returns opaque resource lists and lets the application ACK or NACK. It adds no transport/channel constructor, reconnection, resource decoding or validation policy.

```csharp
using var client = new Envoy.ControlPlane.Clients.SotwAdsClient(node, ResourceTypeUrls.Route);
await client.InitializeAsync(callInvoker, new Grpc.Core.CallOptions(cancellationToken: stoppingToken));
var resources = await client.FetchAsync(stoppingToken);
// After the application accepts these resources:
await client.AckAsync(stoppingToken);
// Alternatively, reject with client.NackAsync(message, stoppingToken).
```

ACK advances accepted state before its send; NACK keeps that version and uses the latest received nonce. Explicit reinitialization retains received state and ACKs it, including a previously rejected response. Open failure retains the old call; initial-send failure retains the new call. Async operations serialize, with cancelable queueing; canceling a read may cancel the gRPC call. Use `IsConnectionError` for EOF/Unavailable/Cancelled, then choose recovery in the application. Local queue cancellation is not classified as connection loss.

Dispose cancels/releases owned calls, including the old call during replacement, and rejects further use. The caller still awaits pending operations and retains ownership of the external invoker/channel and stable node/resources. `docs/plan/T19-SOTW-ADS-CLIENT.md` records exact source semantics, runtime adaptations and scripted/loopback evidence.

## Protobuf object conversion and conventional names

`MessageConversions.ToStruct(message, typeRegistry)` uses standard protobuf JSON with proto field names. `ToMessage<T>(value, typeRegistry)` and `ToMessage(value, descriptor, typeRegistry)` return new messages; they do not merge into an existing destination. Register descriptors for opaque Any payloads explicitly. Null inputs, unknown/malformed payloads and descriptors without a CLR parser fail. Duration/ListValue scalar/array roots cannot become Struct objects, matching the source helper's boundary. The existing example listener graph can round-trip with Listener, HCM and router descriptors registered.

`WellKnownNames` supplies the complete conventional-name inventory at the behavior pin. The upstream catalog is deprecated: protobuf type URLs determine extension identity. Case-only Go aliases map to canonical C# casing; the existing two `WellKnownFilterNames` fields remain aliases. `ResourceFetchPaths` exposes the eight standard HTTP discovery paths used by the hosting gateway. See `docs/plan/T20-HELPER-COMPATIBILITY.md` for the complete symbol map, adaptations and proof.

## Supply-chain verification

Find the matching package and its release evidence on [GitHub Releases](https://github.com/knightfall/envoy-dotnet-control-plane/releases). The package's `security/provenance.json` identifies verification locations; it is not itself an attestation. Follow the [package verification guide](https://github.com/knightfall/envoy-dotnet-control-plane/blob/main/docs/releases/VERIFYING.md) to verify the release artifact and compare it with a NuGet download.

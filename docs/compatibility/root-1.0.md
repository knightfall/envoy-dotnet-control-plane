# Root 1.0 compatibility report

The [1.0.0 release review](../releases/1.0.0.md) describes current API and behavior changes, including the ADS request budget and LinearCache fan-out. The historical evidence below begins with `1.0.0-rc.1`.

**Original release scope: 1.0.0-rc.1.** The root-surface reconciliation began at merged commit `4f58a9d576979564afa9b435839c9d21cb5e368a` on 27 October 2026; the T25 execution section preserves that candidate's original evidence. The source/generation inventory below reflects the published release at `000438a9c4d0bc0b58a5ec7bc55af10f5f9c0ccd`, including T26's derived metadata corrections. The [T26 report](../plan/T26-VALIDATION-CONFORMANCE.md) records optional-validator conformance for its declared scope and exceptions. All five packages were published as [1.0.0-rc.1](../releases/1.0.0-rc.1.md), preserving CLR/protobuf names. See the [release checklist](../releases/root-1.0.md) for publication evidence.

The scope is the selected v3 root library, not every service or submodule in the source repository. The [parity matrix](../plan/PARITY-MATRIX.md) and [traceability catalog](../plan/TRACEABILITY.md) define the requirements. The earlier [SotW preview manifest](../preview/compatibility.json) is historical evidence for a smaller surface.

Subsequent prereleases ([1.0.0-rc.2](../releases/1.0.0-rc.2.md), [1.0.0-rc.3](../releases/1.0.0-rc.3.md)) added stream limits, strict dedicated-RPC type enforcement, managed RE2 catalog regex matching, and per-node `SnapshotCache` publication isolation. Later work expanded live Envoy coverage through the [Testcontainers integration suite](../../tests/README.md#live-envoy-integration-tests) and recorded matched Go and .NET xDS fan-out benchmarks, GC tuning and Kestrel backlog guidance in [Performance and operational tuning](../performance.md). Historical `1.0.0-rc.1` T25 candidate evidence below is preserved unchanged.

## Source, generation and runtime axes

The immutable [source lock](../../schemas/upstream.lock.json) records canonical remote repositories, archive checksums, notices and excluded build-only patches. Its source commits are:

| Input | Commit |
|---|---|
| Go behavior reference | `67c5345367582741334e34ffc66a561b0ce32946` |
| Envoy schemas | `82a4424f760b6ba3ffc9f2911389d061656f35c8` |
| Rate-limit schemas | `0d9cfd0b3934c6c66bd97544592f3f539e7138cc` |
| CNCF xDS schemas | `ee656c7534f5d7dc23d44dd611689568f72017a6` |
| PGV annotation schemas | `92b9a7df69ca9f71bfc492f7a90adf4d36eab569` |
| Protobuf schemas | `35cd01f9fe9afbeea38cc7b979a3b6bfcde82c03` |
| Google APIs | `2193a2bfcecb92b92aad7a4d81baa428cafd7dfd` |
| OpenTelemetry schemas | `c0a98a1847d3124ac5f9ecd02d0e2d2732bbb590` |
| Prometheus model | `eb136e513d419e0c31ad750922f0a6f7675c2dee` |
| CEL schemas | `7f3c4c513b42d471d0be9439bf5bde38f45f8404` |

The release used Buf **1.75.0**, official `protocolbuffers/csharp:v35.1` revision 1 and `grpc/csharp:v1.84.0` revision 1 for owned binding generation, with managed mode disabled. Its SDK was **10.0.400**, targets were **net10.0**, comparison Go was **1.26.4**, Google.Protobuf was **3.35.1** and gRPC packages were **2.84.0**. Roslynator 5.0.1 checked authored code with warnings as errors. For the current checkout, [global.json](../../global.json), the [validation source lock](../../schemas/validation/sources.lock.json), [CPM](../../Directory.Packages.props), project lock files and source/tool locks govern the versions used for reproduction.

| Fingerprint | SHA-256 |
|---|---|
| Selected catalog | `6af96cd168d1808563d66bcb316fadf853a22e55647616aa37c972ff91afe713` |
| Original descriptor set | `c34501434b0580470167d4a257269e25d921dbd5c6ba4968255642cf1e3d10a4` |
| Original generated set, 540 C# files | `75f703a5ccf75567169bfdc5d7e4645c9648d6bb8218f7e075825be12f2c929c` |
| Derived descriptor set | `7d725cc4b71d1a5b9025fd48cc20690d0280acbbf5544fd13537345f605be06e` |
| Derived generated set, 540 C# files | `42727efcd5b2e21267af63639ca0e2227c6a188f40454e218b306f2f42b4d6df` |
| Shared derived annotation source | `769ac71289df8ae63979e4713cc89923b3fd1ccc115107a670f783e89383c0f0` |

The [binding report](../../schemas/BINDINGS.md) documents the three fingerprinted generated C# naming corrections. Protobuf full names, fields, original PGV options and well-known-type ownership remain unchanged. The selected standard catalog has a compiled/packaged consumer proof; broader catalogs are not inferred from discovery-envelope dependencies or opaque `Any` references.

## Implemented transport inventory

All methods below have generated-client HTTP/2 evidence. There are **ten SotW, eleven Delta and nine Fetch methods**, across twelve mapped services. ADS dispatch remains generic by type URL; a missing dedicated method does not prevent a type from travelling through ADS.

| Service | SotW | Delta | Unary Fetch |
|---|---|---|---|
| AggregatedDiscoveryService | StreamAggregatedResources | DeltaAggregatedResources | None |
| ClusterDiscoveryService | StreamClusters | DeltaClusters | FetchClusters |
| EndpointDiscoveryService | StreamEndpoints | DeltaEndpoints | FetchEndpoints |
| ListenerDiscoveryService | StreamListeners | DeltaListeners | FetchListeners |
| RouteDiscoveryService | StreamRoutes | DeltaRoutes | FetchRoutes |
| ScopedRoutesDiscoveryService | StreamScopedRoutes | DeltaScopedRoutes | FetchScopedRoutes |
| SecretDiscoveryService | StreamSecrets | DeltaSecrets | FetchSecrets |
| RuntimeDiscoveryService | StreamRuntime | DeltaRuntime | FetchRuntime |
| ExtensionConfigDiscoveryService | StreamExtensionConfigs | DeltaExtensionConfigs | FetchExtensionConfigs |
| VirtualHostDiscoveryService | None | DeltaVirtualHosts | None |
| LocalityEndpointDiscoveryService | None | DeltaLocalityEndpoints | None |
| RateLimitConfigDiscoveryService | StreamRlsConfigs | No dedicated RPC | FetchRlsConfigs |

The first eleven services use their generated `envoy.service.*.v3` names; rate-limit uses `ratelimit.service.ratelimit.v3`. [T14 transport evidence](../plan/T14-DELTA-GRPC.md) and [T18 Fetch/gateway evidence](../plan/T18-FETCH-GATEWAY.md) identify actual call assertions. Generated contracts for unrelated Envoy services do not provide server implementations here.

The opt-in HTTP gateway maps `/v3/discovery:endpoints`, `clusters`, `listeners`, `routes`, `scoped-routes`, `secrets`, `runtime` and `extension_configs`. It overrides the body's type URL with route selection, uses protobuf JSON/explicit Any descriptors, and preserves 200/304/400/404/500 semantics. No ADS/VHDS/LEDS/rate-limit HTTP route is claimed. Host routing, UTF-8/JSON parsing, connection/body errors and authorization remain documented adaptations.

## Requirements and root feature coverage

| Requirements / matrix surface | Status and concrete evidence |
|---|---|
| R01–R02: provenance, generated provider, preserved metadata | Implemented. [T01](../../schemas/PROVENANCE.md), [T02](../../schemas/BINDINGS.md), [T03](../../schemas/VALIDATION.md), source/tool locks and fresh Protocol/annotation ownership checks. Full evaluator conformance is separate. |
| R03–R04: resources, snapshots, catalog, custom descriptors | Implemented. [T05](../plan/T05-RESOURCES-AND-SNAPSHOTS.md), original/derived binding tests and [T20 helpers](../plan/T20-HELPER-COMPATIBILITY.md). Stable caller-owned messages, partial snapshots and explicit consistency/hash construction. |
| R05–R06: SnapshotCache, custom watcher/snapshot/fetch | Implemented. [T06](../plan/T06-WATCHES.md), [T07](../plan/T07-SNAPSHOT-CACHE.md), [T16](../plan/T16-MUX-CACHE.md), [T18](../plan/T18-FETCH-GATEWAY.md). Channel-primary one-shot registration and separate polling capability. |
| R07–R11: SotW subscription, ADS/options, callbacks, status | Implemented. [T08](../plan/T08-SOTW-SUBSCRIPTIONS.md), [T09](../plan/T09-SOTW-STREAM-ENGINE.md), [T10](../plan/T10-ORDERED-ADS.md) and [T22](../plan/T22-ROOT-LIFECYCLE.md). Readiness/order independent; default unordered and legacy wildcard enabled. |
| R12–R13: Delta subscription/cache/stream/removals | Implemented. [T13](../plan/T13-DELTA-SUBSCRIPTIONS.md), [T14 cache](../plan/T14-DELTA-CACHE.md), [streams](../plan/T14-DELTA-STREAMS.md), [transport](../plan/T14-DELTA-GRPC.md) and [T23](../plan/T23-ROOT-ENVOY.md). Source bookkeeping, without a SotW nonce filter or ACK ledger. |
| R14–R15: LinearCache and MuxCache | Implemented. [T15](../plan/T15-LINEAR-CACHE.md), [T16](../plan/T16-MUX-CACHE.md), 31 and twelve actual Go cases. Linear Fetch remains unsupported; mux retains child ownership. |
| R16: TTL envelopes, SotW timer, lifecycle | Implemented with explicit limits. [T17](../plan/T17-TTL-HEARTBEATS.md), thirteen Go cases and native timer disposal. Raw Delta omits TTL like the source; custom Delta envelopes can carry it. Caller owns the SotW loop. The released default SotW CDS heartbeat limitation remains below. |
| R17–R18: Fetch/gateway/JSON | Implemented. [T18](../plan/T18-FETCH-GATEWAY.md), fourteen cache Fetch, nine shared-engine and thirty gateway Go cases plus HTTP/2 and native Any/authorization checks. |
| R19: focused SotW ADS client | Implemented. [T19](../plan/T19-SOTW-ADS-CLIENT.md), twelve actual Go traces, native lifecycle/channel-ownership and Kestrel calls. Reconnect/decoding remain application-owned. |
| R20: reference/type/name/Struct/well-known helpers, logging | Implemented. [T20](../plan/T20-HELPER-COMPATIBILITY.md), complete symbol map, seventeen conversion Go cases, compiled example graph and `ILogger` hosting. |
| R21–R22: hosting, source comparison, resilience/proxy | Implemented in the advertised matrix. [T21](../plan/T21-ROOT-DIFFERENTIAL.md), [T22](../plan/T22-ROOT-LIFECYCLE.md), [T23](../plan/T23-ROOT-ENVOY.md). Source/native/HTTP2/proxy proof remains distinct. |
| R23: bounded validator feasibility | Implemented as T03 research: 33 Go PGV cases, preserved metadata and source-built candidate. This is not GV. |
| R24: optional semantic validator | Optional evaluator published with [T26 declared-scope conformance](../plan/T26-VALIDATION-CONFORMANCE.md), explicit differences and exclusions; it is separate from Core and hosting. |
| R25: packaging/CI/updates/docs | T24 implemented; [T25 checklist](../releases/root-1.0.md) records the selected package identity and verified candidate packages; exact final-head CI/review is recorded in the implementing PR. |
| R26: standalone matcher / broader contrib and legacy catalogs | Deferred T27/T28; explicit scope decision required. No v2 runtime or whole-repository parity claim. |

## Released Envoy matrix and operational limits

The [image lock](../../tests/resources/envoy-images.lock.json) pins Envoy **1.40.1**, source `86af01fdec40c31d025c495a4aa303c4126b2fd0`, independently of the newer schema source. T23 PR #69 verified **35 checks per architecture**: twenty SotW ordinary/ordered ADS checks, nine Delta ADS checks and six explicit Delta TTL checks.

| Linux architecture | Actual Envoy image digest |
|---|---|
| amd64 | `sha256:7b088327f38b3d5d2dac1855b2722ab398dbfe32d38929b4a9599d740d746d8b` |
| arm64 | `sha256:a62e7a0d52fb00f708bffeb9be373af0b1858bcede67575edcfe4a1bbffe5384` |

The image lock also pins architecture-specific SDK images. The live graph covers CDS/EDS/LDS/RDS traffic, endpoint/route updates, SotW deliberate NACK/repair, Delta removal/re-add, reconnect initial versions and config-dump/admin convergence. Other service families have generated-client transport and applicable source proof, without a claim that every proxy workload was run. TLS/authentication deployment, additional proxy versions, older targets and an automatic performance SLA are not established by this probe. The low-level gRPC/Kestrel transport baseline remains manual; matched xDS fan-out benchmarks and container memory observations are recorded separately in [Performance and operational tuning](../performance.md).

**Known released-proxy behaviors:** Envoy 1.40.1's default SotW CDS mux treats the source-equivalent payload-free heartbeat as empty CDS state and removes the cluster. Do not advertise the built-in SotW scheduler as interoperable for that configuration. V33 uses a test-only caller-supplied Delta watcher through existing pass-through contracts: refresh prevents expiry, stopping refresh produces expiry/503/admin removal, and changed payload repairs it while the original cache snapshot remains retained. That proof adds no automatic Delta scheduling feature. See [T23's observations and retained reports](../plan/T23-ROOT-ENVOY.md). Separately, the live Envoy integration suite verified that Envoy 1.40.1 ACKs Delta EDS tombstones (`RemovedResources`) while retaining its last accepted assignment; publish a `ClusterLoadAssignment` with the same `ClusterName` and empty `Endpoints` to clear upstream endpoints ([tests/README.md](../../tests/README.md#live-envoy-integration-tests)).

## Necessary C# adaptations and retained source limits

The current .NET streams bind dedicated RPCs to the service's type. The pinned Go handlers supply the implicit type when the request omits it and accept an explicit different type. .NET returns `InvalidArgument` for a mismatch before or after the request hook. ADS accepts custom type URLs within the configured per-stream limit.

The current SnapshotCache releases unpublished node status after the last pending SotW or Delta watch ends. The pinned Go cache retains that idle status. In .NET, a publication that arrives after eviction installs the snapshot and the next watch creates a fresh status view. Ordered SotW also preserves exceptions in Core for both queue and drain sends. The gRPC adapter reports unexpected SotW failures with a fixed detail and logs the original cause.

[The API contract](../public-api.md) records ownership, cancellation and errors for every selected extension surface. Channels establish publication order; an await-one adapter serves individual readers. Asynchronous watch disposal settles owned writes before subscription changes. Cancellation tokens, standard timers/clock injection, serial asynchronous writers, ordinary DI/authorization and `ILogger` replace Go-specific mechanics while keeping tested outcomes.

Resource retention is stable-by-convention. Type versions are opaque, protobuf serialization is not universally canonical across runtimes, and Delta payload hashes need not have identical bytes in Go and .NET. TimeSpan precision is 100 ns. Application-provided descriptor registries own opaque `Any` resolution. Struct conversion returns new messages, and exception/cleanup aggregation follows documented .NET behavior. The client disposes replaced calls without taking ownership of its invoker/channel.

SnapshotCache exact-name ADS readiness and prefix selection stay source-matched. Ordered ADS does not imply a transaction. The SotW timer scans SotW watches only; raw Delta TTL omission and Linear Fetch's unsupported result remain observable. No stronger quota, fairness, rollback, persistence or retry policy is introduced. The [T21 dispositions](../plan/T21-ROOT-DIFFERENTIAL.md) map these limits to source/native cases.

SnapshotCache coordinates snapshot publication and SotW heartbeat refreshes per cache key. The pinned Go cache serializes these operations cache-wide. The .NET cache preserves same-key sequencing and the resource-type order within an ADS publication. Independent keys can progress while another key prepares a built-in Delta snapshot or waits for a full destination. A slow node's refresh can remain outstanding across ticks while other nodes are refreshed. The Kestrel measurements for issue #98 reproduced cross-node delay after #132 under real HTTP/2 backpressure and cold Delta preparation. [Go publication](https://github.com/envoyproxy/go-control-plane/blob/67c5345367582741334e34ffc66a561b0ce32946/pkg/cache/v3/simple.go#L264-L285) · [Issue #98](https://github.com/knightfall/envoy-dotnet-control-plane/issues/98)

On an established Delta stream, SnapshotCache and LinearCache resend explicitly named resources even when their versions match those already returned. This follows the Envoy subscription contract and deliberately diverges from pinned Go. Plain ACKs still wait for changes, and the first request for each resource type uses `initial_resource_versions` to suppress unchanged resources on reconnect. [Envoy subscription contract](https://www.envoyproxy.io/docs/envoy/latest/api-docs/xds_protocol#subscribing-to-resources) · [Issue #99](https://github.com/knightfall/envoy-dotnet-control-plane/issues/99)

## Original annotations and optional evaluator boundary

The original catalog contains **523 files**, **1,244 field-rule entries**, **127 oneof-option entries**, **59 distinct rule paths** and **94 Any fields**. The derived catalog adds the annotation definition while retaining original options. [rules.summary.json](../../schemas/validation/rules.summary.json), the descriptor inventories and [validation source lock](../../schemas/validation/sources.lock.json) are authoritative.

T03 pins source-built `telus-labs/protovalidate-net` at `88e9c909e82c569bba7d6d722dd5c6b76ba9e965`, migration metadata at `04cd1e0187b7e570f3bb0f86a31daf1f2ad7237e`, and CEL 0.3.3 only in the separate evaluator. The historical T03 33-case PGV corpus SHA-256 was `d65996c87fbedc83bad927ec17b268f6d039e6318e6c4764f5e318016e2b1f52`. [The feasibility report](../../schemas/VALIDATION.md) records the bounded source adaptations and oneof migration correction. Published ProtoValidate/Celly packages are not runtime dependencies of this source implementation; historical provider research remains retained.

These counts are inventory, not conformance coverage. The [T26 report](../plan/T26-VALIDATION-CONFORMANCE.md) records declared-scope rule and combination conformance, Any/unsupported/evaluator-fault distinctions, per-update acceptance and exclusions. T24 originally reported validation as unproven; T26 added acceptance evidence bound to its descriptors, sources, fixtures, tests and verification configuration. Missing or stale coverage stays unproven for later inputs. Cache publication invokes no evaluator, and root-only consumers contain no evaluator/CEL dependencies. A green root gate cannot approve GV by omitting unknown rules.

## Verification evidence and gate model

The T24 baseline in PR #70 merged after all eighteen exact-head checks and automatic Codex review cleared. Its local repository verification observed **484 solution tests**, sixteen actual Go comparison modes / **260 cases**, fifteen injected semantic mismatches plus two nonce negatives, five package/symbol pairs, fresh Protocol/Validation/Core/Hosting suites of **14/18/264/109** and both executable package-graph consumers. These results belong to the earlier immutable revision and are not relabeled as T25 execution. T22 additionally records 192 repeated transport streams / 768 responses with explicit cleanup assertions. T23's two architecture runs are recorded separately above.

To regenerate and verify the current source from the repository root, replace `<source-cache>` with a writable path outside the checkout:

```sh
dotnet run --project tools/Envoy.ControlPlane.Tools -- bindings generate --cache <source-cache>
dotnet run --project tools/Envoy.ControlPlane.Tools -- repository verify
dotnet run --project tools/Envoy.ControlPlane.Tools -- envoy verify
```

Retain the generated fingerprints, packages, consumer locks and reports. Linux/macOS/Windows CI establishes its own native/package results; the proxy workflow establishes Linux amd64/arm64 results. Exact-head automatic Codex PR review is the review gate. The [release checklist](../releases/root-1.0.md) records the candidate's observed results and the subsequent publication. The applicable root gates G0–G5 and the separately scoped optional-validation gate GV were satisfied for the published `1.0.0-rc.1` source commit, `000438a9c4d0bc0b58a5ec7bc55af10f5f9c0ccd`, with each result tied to its recorded candidate or release artifact as applicable. The runtime/package CI evidence for candidate commit `eebfe5783cae67c840f29c86a1a347f83962402e` remains identified as candidate evidence; the release record separately identifies the published commit and its package attestations and consumer verification. Later source, schema, tool, generator, fixture or dependency changes need fresh fingerprints and the applicable evidence against those exact inputs. Prior results do not establish a changed input set.

## T25 candidate execution

Local macOS arm64 verification of the candidate working tree passed after the owner selected `Knightfall.Envoy.ControlPlane.*`. At that time the four root packages used `1.0.0-rc.1`; the separate experimental evaluator used `0.1.0-t03`. Package contents verify exact NuGet IDs/versions while retaining the original Envoy.ControlPlane assembly filenames, XML documentation, symbols and notices. Clean executable consumers load those original assembly identities from the newly named packages and enforce exact dependency/shared-framework ownership. External locked dependencies are unchanged.

`repository verify` passed **484 solution tests / 0 failed / 0 skipped**, all sixteen Go modes / 260 root cases, fifteen semantic corruptions plus both nonce negatives, five package/symbol pairs, fresh suites **14/18/264/109**, both executable graphs and original/derived fingerprint/reproducibility checks. Compiler and Roslynator reported zero warnings/errors; packing retained the three existing notices for non-packable executable projects. The bounded 33 PGV cases also matched, without establishing GV. Reports are under Protocol's `obj/upstream/results/`.

This local run tested uncommitted candidate changes; its reproducibility snapshot deliberately reports the prior commit and `workingTreeDirty: true`. It is supporting evidence, not an exact-commit release pass. [PR #72](https://github.com/knightfall/envoy-dotnet-control-plane/pull/72) subsequently recorded the committed candidate's checks and review. No package, tag or release had been published at the time of this local run; later publication is recorded in [issue #74](https://github.com/knightfall/envoy-dotnet-control-plane/issues/74).

### Committed candidate platform evidence

Runtime/package commit **`eebfe5783cae67c840f29c86a1a347f83962402e`** passed [Upstream verification run 40457401805](https://github.com/knightfall/envoy-dotnet-control-plane/actions/runs/40457401805) on Linux, macOS and Windows. Each complete verification ran the current native suites, sixteen root Go modes / 260 cases and retained negative checks, packed all five package/symbol pairs, ran fresh **14/18/264/109** test consumers and both executable graphs, and emitted reproducibility reports. Linux uses the maintained per-project coverage path; macOS/Windows report the combined 484-test native run. No failure/skip is substituted for an executed pass.

The same commit passed [released-Envoy run 40457401905](https://github.com/knightfall/envoy-dotnet-control-plane/actions/runs/40457401905): **35 V31–V33 checks on each of Linux amd64 and arm64**, using the image digests recorded above. [CodeQL run 40457395364](https://github.com/knightfall/envoy-dotnet-control-plane/actions/runs/40457395364) also passed. These are observed results for the named commit, rather than a claim that a subsequent documentation commit has already run. PR #72 records the final head's CI/automatic review and immutable merge result. Later authorized publication is recorded in [issue #74](https://github.com/knightfall/envoy-dotnet-control-plane/issues/74).

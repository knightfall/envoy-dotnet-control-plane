# Repository verification and test evidence

The six maintained test projects cover tooling/provenance, Protocol, optional Validation, Core, ASP.NET Core and Docker-based integration. The [command guide](../tools/README.md) describes current entry points; the [root compatibility report](../docs/compatibility/root-1.0.md) and [T26 report](../docs/plan/T26-VALIDATION-CONFORMANCE.md) define the acceptance scope. Task sections at the end preserve incremental test counts and implementation-time boundaries. Their counts are historical evidence, not today's test inventory.

## Start here

Use the SDK in [global.json](../global.json) and the Go version in the [validation source lock](../schemas/validation/sources.lock.json). Choose a writable source cache outside the checkout. Initial dependency restore and binding generation require network access. Generate bindings, then run the complete Docker-free verification:

```sh
dotnet run --project tools/Envoy.ControlPlane.Tools -- bindings generate --cache <external-source-cache>
dotnet run --project tools/Envoy.ControlPlane.Tools -- repository verify
```

This builds and tests the solution, compares the declared Go corpora, packs the libraries and tests fresh package consumers. It builds the integration project but does not execute its Docker tests. The [live integration section](#live-envoy-integration-tests) describes the separate Docker requirements and command; [released Envoy verification](../tools/README.md#released-envoy-interoperability) covers the separate proxy probe. The [command guide](../tools/README.md#complete-repository-verification) describes artifacts and optional coverage.

The [T02 binding proof](../schemas/BINDINGS.md) documents the generated Protocol project, exact test mapping, provider limitations and clean NuGet consumer. Its [test project](Envoy.ControlPlane.Protocol.Tests/Envoy.ControlPlane.Protocol.Tests.csproj) references Protocol; `bindings verify` runs the same test source in a temporary package-only consumer as well. Both use the existing xUnit/Microsoft Testing Platform conventions. Neither binding test execution contacts an external service; Buf remote generation and package restore are preparation steps requiring network access.

```sh
dotnet run --project tools/Envoy.ControlPlane.Tools -- bindings verify --cache <external-source-cache>
```

All six maintained suites are registered in [Envoy.ControlPlane.slnx](../Envoy.ControlPlane.slnx). After generation, `repository verify` builds the solution and runs the five Docker-free suites. Running `dotnet test --solution Envoy.ControlPlane.slnx --configuration Release` also executes the Docker integration suite. All project dependency versions come from [Directory.Packages.props](../Directory.Packages.props), with project dependency graphs recorded in lock files.

The binding suite is organized by behavior: `CatalogTests`, `AnnotationTests`, `SerializationTests`, `ServiceContractTests` and `GeneratorCompatibilityTests`. Shared inspection helpers and RPC fixture data live in `Envoy.ControlPlane.Protocol.Tests/Support/`. A shared xUnit collection retains sequential execution. The clean package consumer copies all handwritten test/support sources, so this organization does not reduce the package proof to a subset of checks.

The [validation suite](Envoy.ControlPlane.Validation.Tests/) covers the declared conformance scope, conditional oneofs, descriptor identity, diagnostics, evaluator faults and dependency isolation. `validation verify` invokes the independent Go oracle and runs the full suite again from a fresh NuGet consumer, including JSON fixtures and linked helpers. The earlier published-provider probes under `tests/validation/` remain historical research and are not used by the maintained CI entry points; its pinned `GoOracle` remains active. The [T03 proof](../schemas/VALIDATION.md) records the original bounded result.

## Upstream CLI suite

The [test project](Envoy.ControlPlane.Upstream.Tests/Envoy.ControlPlane.Upstream.Tests.csproj) references the main [CLI project](../tools/Envoy.ControlPlane.Tools/Envoy.ControlPlane.Tools.csproj) and exercises its `upstream` commands through subprocesses. MSBuild builds and copies the referenced executable and dependencies. The fixture invokes that actual binary, rather than compiling a copy or maintaining a separate script-build target. The offline CI job runs its project command; the complete repository job also discovers it through the solution.

[BindingIntegrityTests.cs](Envoy.ControlPlane.Upstream.Tests/BindingIntegrityTests.cs) also exercises the binding tool's checksum helper through the referenced production assembly. Four platform-representation cases verify the same independently calculated fingerprint with Windows/Unix separators and CRLF/LF contents, including paths whose native sort order differs. A content-change case verifies that source changes still produce a distinct, exact fingerprint. These tests run in the existing offline CI matrix.

## Framework and execution

- The SDK in [global.json](../global.json), targeting **net10.0**.
- xUnit.net v3 APIs through `xunit.v3.mtp-v2`; its version is centrally pinned and the resolved Microsoft Testing Platform version is recorded in the project lock.
- Native MTP command mode selected in [global.json](../global.json).
- Roslynator.Analyzers and warnings as errors in both the CLI and test project; its version is centrally pinned.
- Direct and transitive test dependencies pinned in [packages.lock.json](Envoy.ControlPlane.Upstream.Tests/packages.lock.json).

Run from the repository root:

```sh
dotnet restore tests/Envoy.ControlPlane.Upstream.Tests/Envoy.ControlPlane.Upstream.Tests.csproj --locked-mode
dotnet test --project tests/Envoy.ControlPlane.Upstream.Tests/Envoy.ControlPlane.Upstream.Tests.csproj --configuration Release --no-restore --results-directory artifacts/test-results --report-xunit-trx --report-xunit-trx-filename upstream.trx
```

The test command builds the test project and CLI with their analyzers before running the suite. `--no-build` can be used after that build when rerunning unchanged binaries. The `--project` form and report arguments are native MTP syntax; no VSTest bridge separator is used. The framework's MTP integration is described in [xUnit's documentation](https://xunit.net/docs/getting-started/v3/microsoft-testing-platform).

## Offline fixture contract

[UpstreamFixture.cs](Envoy.ControlPlane.Upstream.Tests/UpstreamFixture.cs) creates a fresh temporary repository and sibling cache per test. The fixture has four synthetic source archives, a three-input import closure and a six-file inventory, including legacy/contrib exclusions. Its expected catalog is declared explicitly and is never generated by the CLI under test. Test fixture revisions, licenses and schemas are synthetic data, with no claim of upstream compatibility.

Every CLI invocation uses `--offline`. Restoring the test/framework packages requires network access on the first build; the test executions require no network or upstream downloads. Tests leave the checked-in schema lock, catalog and sibling Go checkout untouched. Subprocesses have a bounded timeout and are terminated on timeout; a timeout fails the test.

Every rejection case asserts exit code **1**, a specific diagnostic, empty success output, and an unchanged fingerprint of its fixture files. Artifact diagnostics also identify the affected archive. The valid case asserts exit code **0**, successful verification output, exact closure/inventory counts, and unchanged inputs.

## Requirement coverage

Test methods are in [UpstreamCliTests.cs](Envoy.ControlPlane.Upstream.Tests/UpstreamCliTests.cs).

| Requirement | Test |
|---|---|
| Valid inputs, transitive non-v3 import, legacy/contrib exclusions and read-only audit | `Sync_ValidOfflineFixture_VerifiesClosureAndPreservesInputs` |
| Missing required source | `Sync_MissingRequiredSource_IdentifiesSource` |
| Duplicate source owner entry | `Sync_DuplicateSource_IdentifiesDuplicate` |
| Altered pin versus baseline | `Sync_AlteredSourcePin_RejectsBaselineMismatch` |
| Floating source revision | `Sync_FloatingSourceRevision_RejectsNonCommitInput` |
| Altered archive checksum | `Sync_AlteredArchiveChecksum_RejectsCachedArchive` |
| Altered license checksum | `Sync_AlteredLicenseChecksum_RejectsNotice` |
| Missing license entry | `Sync_MissingLicenseEntry_RejectsIncompleteNoticeInventory` |
| Removed or changed catalog entry, even with matching lock fingerprint | `Sync_ModifiedCatalogWithMatchingFingerprint_RejectsSemanticDrift` — two theory cases |
| Altered catalog fingerprint | `Sync_AlteredCatalogFingerprint_RejectsLockDrift` |
| Unresolved import | `Sync_UnresolvedImport_IdentifiesImportPath` |
| Missing transitive schema source | `Sync_MissingTransitiveSource_IdentifiesUnownedImport` |
| Missing registry source evidence | `Sync_MissingRegistryEvidence_RejectsManifestGap` |
| Missing registry patch | `Sync_MissingRegistryPatch_RejectsPatchGap` |
| Altered module replacement | `Sync_AlteredModuleReplacement_RejectsModuleDrift` |
| Missing cached archive in offline mode | `Sync_MissingOfflineArchive_ReportsMissingArtifact` |
| Verified export selection and repeatability | `Export_ValidFixture_WritesOnlySelectedVerifiedInputs` |
| Export rejects catalog drift before creating output | `Export_DriftedCatalog_RejectsBeforeWritingInputs` |

The offline matrix runs 19 provenance/export cases and five binding-fingerprint cases. Platform execution results belong to the current PR checks and their uploaded TRX reports.

## CI and full-source evidence

[Upstream verification](../.github/workflows/upstream-verification.yml) runs the same project command for pull requests, pushes to `main`, and manual runs. Its Linux/macOS/Windows matrix restores in locked mode, builds with Roslynator, runs the offline suite and uploads TRX results. Action references and transitive dependencies are resolved through the machine-generated [Actions lock](../.github/workflows/actions.lock); the separate [workflow security job](../.github/workflows/workflow-security.yml) verifies those resolutions. Platform execution results belong to the PR checks; [T01 provenance](../schemas/PROVENANCE.md) records the historical macOS arm64 local result.

The Linux complete-repository job uses `repository verify --coverage` to collect the five maintained suites with pinned Coverlet.MTP and merge portable HTML/Cobertura/Markdown output with pinned ReportGenerator. Download the `code-coverage` artifact and open `report/index.html`; the build summary contains aggregate coverage. Generated bindings and test assemblies are excluded; the source-built evaluator is included. Collection does not run the performance baseline or impose an arbitrary percentage gate. See [the command map](../tools/README.md) for scope and local usage.

Coverage uses an explicit shared Coverlet configuration: its default test-assembly exclusions would otherwise omit product assemblies. The merged report must contain measured lines from Core, hosting and the optional validator. Coverage from earlier tooling-only reports cannot be compared with this corrected scope.

[Test results](../.github/workflows/test-report.yml) uses [Dorny test-reporter](../.github/workflows/actions.lock) to publish TRX counts and failures after Upstream verification completes. The pinned action retries a transient 404 when completing a newly created check run. Offline and repository/package-consumer executions have separate reports for Linux/macOS/Windows. Package-consumer cases are deliberate repeat executions. The reporter has `checks: write` and reads only uploaded result artifacts, while build jobs retain read-only permissions. It runs without checking out or executing PR code and supports fork PR results through `workflow_run`. GitHub activates a new `workflow_run` workflow only after it reaches the default branch, so its first published check required post-merge verification. Failed builds/tests remain governed by the original jobs, including when no report was produced. [Upstream retry fix](https://github.com/dorny/test-reporter/pull/867)

The separate [full-source provenance audit](../schemas/PROVENANCE.md) verifies all 523 real pinned schemas and compares rate-limit descriptors using the pinned protoc executable. It was rerun successfully after these tests were added. Fixture tests do not substitute for that evidence. The full protoc inspection remains macOS arm64 only until other compiler artifacts are explicitly pinned; no runtime-library or Envoy interoperability claim is made here.

## Live Envoy integration tests

The [integration suite](Envoy.ControlPlane.Integration.Tests/Envoy.ControlPlane.Integration.Tests.csproj) runs Kestrel in the test process and an Envoy proxy with one or more backends on a shared Docker network. The proxy reaches Kestrel through Docker's `host-gateway` mapping, and EDS uses the backend container's IPv4 address. All containers use the [pinned Envoy image](resources/envoy-images.lock.json).

The SotW tests cover three-version ordered and unordered ADS rollouts across HTTP, TCP, SRDS, RTDS, and ECDS. They verify applied admin state, RDS NACK retention and repair, the four split xDS streams, stream-open rejection and retry, CDS-only repair with a stable EDS version, partial EDS, and Kestrel restart with continued traffic. [SotW integration cases](Envoy.ControlPlane.Integration.Tests/Sotw/)

The Delta tests cover ADS and split streams, isolated route changes, silence after version-only publications, CDS tombstones and reconnect version hashes. They also exercise on-demand VHDS lookup and removal, EDS and RDS unsubscribe and re-subscribe frames with tombstones queued during watch replacement, and caller-supplied TTL heartbeats through expiry and explicit repair. [Delta integration cases](Envoy.ControlPlane.Integration.Tests/Delta/)

The split-Delta replay is one test with three successive publications to the same Kestrel host and Envoy process. The graph comes from the pinned Go reference. Each phase checks ACKed resource names across the split streams, Envoy's active clusters, routes and listener targets, and backend identity through two HTTP listeners and one TCP listener. The test changes only the listener bind addresses to `0.0.0.0` and the EDS socket addresses to the two backend container IPv4 addresses. The bootstrap provides `xds_cluster` for discovery and an empty `als_cluster` for the upstream access log reference. [Fixture provenance and regeneration](resources/UPSTREAM-TESTS.md#split-delta-snapshot-replay)

After binding generation and locked restore, run the focused replay with:

```sh
dotnet test --project tests/Envoy.ControlPlane.Integration.Tests --configuration Release --no-restore \
  --filter-class Envoy.ControlPlane.Integration.Tests.Delta.SplitDeltaReplayTests --report-xunit-trx
```

The live test loads the checked-in fixture. The interop workflow and Docker-free `repository verify` both verify the fixture against deterministic output from pinned Go.

The REST tests verify all four xDS polling paths, protobuf JSON with nested `Any` payloads, `304 Not Modified` convergence, live resource changes and cancellation of an active Envoy poll when Kestrel stops. The MuxCache tests exercise EDS mutations through LinearCache in ADS and split SotW and Delta, and verify CDS removal and Fetch delegation. Envoy 1.40.1 ACKs Delta EDS tombstones and retains its last accepted assignment. Publishing an empty EDS assignment clears the upstream endpoints. [REST cases](Envoy.ControlPlane.Integration.Tests/Rest/) · [MuxCache cases](Envoy.ControlPlane.Integration.Tests/Mux/)

The security tests exercise TLS on the SotW and Delta ADS channels, ASP.NET Core bearer authorization, authenticated node claims, and mTLS client certificate validation. A downstream HTTPS listener receives its certificate through ADS SDS and rotates it while Envoy continues routing traffic. The tests generate their trust roots, certificates, private keys and credentials at runtime. The Envoy 1.40.1 native gRPC bootstrap sets `x-forwarded-proto: https` in its initial metadata so Envoy emits the HTTPS scheme required by Kestrel's HTTP/2 transport check. [Security integration cases](Envoy.ControlPlane.Integration.Tests/Security/)

The fleet tests verify separate snapshots and stream teardown for two concurrent proxies, then a shared rollout using a custom cluster-based node hasher. The validation test uses the optional evaluator with preloaded descriptors and lazy compilation disabled. It verifies a valid graph, an application-rejected invalid candidate, Envoy's NACK for that same candidate when published directly, and a validated repair. [Fleet and validation cases](Envoy.ControlPlane.Integration.Tests/Fleet/)

Use a local Docker engine running Linux containers on amd64 or arm64, including Docker Desktop on macOS, with `host-gateway` support and access to pull the pinned Envoy image and Testcontainers' resource reaper. After binding generation, run from the repository root:

```sh
dotnet restore tests/Envoy.ControlPlane.Integration.Tests --locked-mode
dotnet test --project tests/Envoy.ControlPlane.Integration.Tests --configuration Release --no-restore --report-xunit-trx
```

The proxy records stdout, stderr and the admin config dump in xUnit output when startup or a test fails. The [Envoy workflow](../.github/workflows/envoy-interop.yml) runs the integration suite on Linux amd64 and arm64 and uploads its TRX alongside the separate `envoy verify` evidence. Projects marked `RequiresDocker` stay in the solution build and run in this dedicated workflow. Ordinary `repository verify` and its Coverlet mode execute only the Docker-free suites.

## Containerized example and NuGet smoke tests

The [black-box smoke tests](Envoy.ControlPlane.Integration.Tests/Smoke/) run the published example and a standalone package consumer inside the pinned .NET SDK image. Envoy reaches each process by its Docker DNS alias on a shared network. Both cases update the mounted `appsettings.json` and verify live traffic switches backends. The example accepts `BackendAddress` and `ListenerAddress` with loopback defaults. Docker must be able to mount the test process's temporary settings directory.

Run the full integration command above or select the two smoke cases after binding generation and locked restore:

```sh
dotnet test --project tests/Envoy.ControlPlane.Integration.Tests --configuration Release --no-restore \
  --filter-class Envoy.ControlPlane.Integration.Tests.Smoke.ContainerizedSmokeTests --report-xunit-trx
```

Locally the fixture publishes the example and packs the current checkout into a fresh temporary directory. CI does the same before the suite and supplies that directory through `ENVOY_SMOKE_ARTIFACTS`. The consumer starts with an empty private NuGet cache and restores from a local feed containing the fresh repository packages and the example's locked external dependencies. The test verifies the restored package archives against the freshly packed hashes.

## Optional validation conformance

[T26](../docs/plan/T26-VALIDATION-CONFORMANCE.md) records the current declared scope: 59 populated PGV paths and 86 combinations, 317 real-field boundaries, 68 whole-message Go expectations, 373 selected PGV harness cases and 2,748 stable native Protovalidate cases. The full 1,053 PGV expectations run in Go; 680 are outside the selected .NET comparison. Seven relative-clock native cases are explicit exclusions, and four NaN range cases assert the accepted .NET-reject/Go-accept difference. Field outcomes, whole-message validity, native evaluator conformance and released-proxy acceptance remain separate evidence.

The validation suite also covers structured diagnostics, unsupported metadata, compilation/execution faults, descriptor identity and missing migration. Generation and comparison verify original/derived fingerprints and bind coverage acceptance to current inputs. The same validation suite repeats against freshly packed packages. See [fixture provenance](Envoy.ControlPlane.Validation.Tests/Fixtures/README.md) and [validation commands](../tools/README.md) for locks, artifacts and invocation details.

# Historical task evidence

The following sections preserve implementation-time test counts, dependency versions and scope boundaries. Refer to the current guidance above and the linked task reports for later evidence.

## T03 Protocol and validation evidence

T03 added `ValidationInventoryTests` and its shared descriptor-inventory helper. Three cases covered the real catalog's nested/combined rules, explicit false/empty-duration presence, and skipped/Any fields. The expanded Protocol suite had 12 tests, including a regression for upstream XML documentation; the clean consumer included those same sources and copied documentation through the SDK setting.

The T03 source validation proof had 18 native MTP cases covering the 33-message corpus, conditional oneofs, full descriptor identity, structured violations, fail-fast, descriptor faults/preloading, cold/warm concurrency, immutable source inputs and dependency isolation. See the [T03 report](../schemas/VALIDATION.md) for the observed runs and the [T26 report](../docs/plan/T26-VALIDATION-CONFORMANCE.md) for the later expanded scope.

## Core and hosting package consumers

The [executable probes](consumers/README.md) restore the freshly packed Core and ASP.NET packages into separate NuGet caches. They load the candidate assembly, use transitive Protocol contracts, verify exact dependency and shared-framework boundaries, and build an ASP.NET application host without opening a listener. `repository verify` stages their `.csproj.template` files into temporary projects; the templates do not join the source-build solution or require an unpublished package during bootstrap.

## Resource and snapshot suite

[T05 evidence](../docs/plan/T05-RESOURCES-AND-SNAPSHOTS.md) maps requirements to the Core tests in `Envoy.ControlPlane.Tests`. Its 38 native MTP cases cover naming, TTL indexing, partial snapshots, stable message replacement, opaque versions, deterministic serialization, unknown fields, explicit consistency and application-owned descriptor registration. The checked-in 19-case JSON corpus declares expected outcomes independently of the implementation.

`repository verify` runs all 92 solution cases, passes the corpus wire payloads to the [pinned Go snapshot oracle](resources/README.md), and runs all 38 Core cases again against the newly packed NuGet package in a fresh cache. These checks do not exercise network streams or a live Envoy proxy. T05 has no timing-based race tests; [T06](../docs/plan/T06-WATCHES.md) adds ten watch/contract cases with explicit gates and bounded failure timeouts. Core now has 48 cases and the solution has 102; the fresh package consumer runs all 48. Actual cache registration/publication and stream cleanup remain later integration evidence.

## SotW SnapshotCache verification

[T07 evidence](../docs/plan/T07-SNAPSHOT-CACHE.md) maps 21 new native cases to publication, selection, node hashing/status, clear/cancel, custom snapshot errors, lazy materialization and TTL wrappers. Core now has 69 native cases and the solution has 123. The new checked-in `cache-cases.json` declares 22 event traces; one corpus test asserts every expected observation and exports original wire messages for Go. The shared pinned oracle also runs those traces through the real upstream SnapshotCache. `repository verify` checks trace membership and compares response names, versions, returned metadata, registration counts and clear/cancel results. All 69 Core cases also run against the freshly packed package.

Concurrency tests use explicit gates and bounded failure waits. They observe a publication attempted during lookup and a blocked consumer while another node progresses; they add no sleep loop or timing-based success rule. T07 is a SotW cache proof. Delta delivery, heartbeat timers, stream state and actual network/backpressure integration remain later tasks.

## SotW subscription transitions

[T08 evidence](../docs/plan/T08-SOTW-SUBSCRIPTIONS.md) adds 12 native cases, bringing Core to 81 and the solution to 135. Its checked-in 14-trace corpus verifies every wildcard, exact-name, prefix and returned-version observation against declared expectations, then exports the traces to the actual pinned Go subscription/options implementation. Native tests additionally exercise the response-name predicate, read-only metadata ownership and real SnapshotCache unsubscribe/re-subscribe with no version change. The package-only Core consumer runs the complete expanded suite. These are processing-loop-owned state tests; no race or timing framework is added, and stream-loop suppression remains T09/T10 evidence.

## gRPC/Kestrel transport probe

[Transport validation](../docs/plan/GRPC-KESTREL-VALIDATION.md) compares real loopback HTTP/2 calls using the existing generated ADS/EDS contracts against grpc-go. The non-packable `Envoy.ControlPlane.TransportProbe` is a server executable, separate from the maintained MTP suites. Its CLI check names and assertions are listed in the report. Linux executes 46 functional checks and 90 measured trials; macOS executes 30 checks and 60 trials. These counts do not change the solution's unit-test count.

The maintained commands are `transport verify` and `transport benchmark` through the repository CLI. Go source is under `resources/GoOracle/transport/` and uses the existing module lock. The dedicated Linux performance-baseline workflow is manual-only after acceptance; it does not run on pull requests or pushes. Existing solution verification still builds the host and runs actual xDS HTTP/2 functional tests on configured platforms. Released-Envoy acceptance remains a separate workflow, and full xDS fan-out benchmark results are recorded in [Performance and operational tuning](../docs/performance.md).

`TransportSummaryTests.AllocationRegression_ExcludesEveryGroupForAffectedRuntimeAndRetainsOtherRuntime` verifies that a regressing allocation checkpoint excludes the entire affected runtime series while preserving valid Go results and raw null/checkpoint data. This adds one offline reporting case: 25 offline CLI tests and 136 solution cases in total.

## SotW stream engine

[T09 evidence](../docs/plan/T09-SOTW-STREAM-ENGINE.md) maps 37 native cases to request/callback order, nonce/watch lifetime, filtering/ownership, NACK cache reentry, serial writes and failure cleanup. `SotwRequestTests`, `SotwResponseTests` and `SotwLifecycleTests` use explicit channels/gates and bounded failure waits. `SotwStreamCorpusTests.SourceTraces_MatchDeclaredCallbacksWatchesAndSends` now verifies sixteen declared traces and exports their observations for the real pinned Go handler. [T10 evidence](../docs/plan/T10-ORDERED-ADS.md) adds 26 cases in `SotwOrderedAdsTests`, `SnapshotCacheChannelTests` and `SotwLifecycleTests`, covering independent readiness/order, producer FIFO, replacement draining, late unsubscribe filtering, custom types and asynchronous backpressure/disposal. Core has 144 cases and the solution has 199. The fresh package consumer includes all Core sources and fixtures.

The repository CLI runs the Go stream comparison as part of `repository verify` and saves evidence under `obj/upstream/results/streams/`. The tests use the transport-independent loop; discovery adapters and actual xDS HTTP/2/Envoy acceptance remain later tasks.

## ASP.NET Core hosting

[T11 evidence](../docs/plan/T11-ASP-NET-HOST.md) maps 23 tests in `Envoy.ControlPlane.AspNetCore.Tests` to nine real HTTP/2 generated clients, ACK/update/NACK, registered options, advertised/deferred endpoint inventory, status mapping, ordinary host authentication/authorization, call cancellation and host shutdown. The solution includes this project and the runnable example, bringing discovery to 222 cases. `repository verify` runs all 23 hosting tests again in a fresh package-only consumer and checks the updated hosting package graph. Tests use ephemeral Kestrel listeners; they do not substitute direct adapter calls for transport evidence.

## Preview resource helpers

[T20 preview evidence](../docs/plan/T20-PREVIEW-HELPERS.md) maps three Core cases and two HTTP/2 ADS cases to the sample graph, stable replacements, helper/Any outcomes and both stream ordering modes. Core has 147 cases, Hosting has 25 and the solution has 227. The eight declared helper cases and the exported sample graph run through the actual pinned Go helpers in `repository verify`; the existing snapshot decoder is shared rather than duplicated. Focused source links make the exact sample graph available in both fresh package test consumers. Released-Envoy proof remains separate.

## Preview differential harness

[T21 preview evidence](../docs/plan/T21-PREVIEW-DIFFERENTIAL.md) maps V05–V15 to existing native tests and pinned Go scenarios. The cache corpus now has 23 traces, including actual retained-response re-observation after replacement; the stream corpus has 22, including rejected open/request and missing ADS type in both modes. Go writes its actual stream observations. The CLI compares reports using a per-stream nonce bijection and rejects an injected stale association on every verification run. Caller versions, errors, event order and disposal counts remain exact. Seventeen `SotwTraceComparerTests` cases run in the offline matrix, bringing tooling to 42 and solution discovery to 244 cases. Core (147) and Hosting (25) remain fully exercised by clean package consumers.

## Preview lifecycle verification

[T22 preview evidence](../docs/plan/T22-PREVIEW-LIFECYCLE.md) maps existing deterministic race/failure tests and eight added cases to V14/V15/V28–V30. Core (149) verifies cancellation while a writer is blocked in both modes; Hosting (31) adds active callback cancellation observed before any host stop deadline and seeded HTTP/2 repetitions (128 streams, 512 checked responses across both modes). Exact watch, callback, close and task-completion assertions accompany diagnostic process-memory samples. The repository verifier retains both JSON reports under `obj/upstream/results/lifecycle/`, included in existing CI artifacts. The complete solution has 252 cases and all Core/Hosting tests run again as fresh package consumers. These bounded runs do not assert a memory budget, throughput SLA or full proxy acceptance.

## Released Envoy integration

[T23 evidence](../docs/plan/T23-PREVIEW-ENVOY.md) documents the separate `Envoy.ControlPlane.EnvoyProbe` and `envoy verify` command. Ordinary unit/package verification builds this executable without requiring Docker. The external command runs an exact official Envoy binary with the actual hosting/Core code in a pinned Linux SDK container, checks ten named V31 outcomes per mode and records traffic, typed admin state, NACK associations and same-process reconnect. The local Linux arm64 result passes 20/20; the dedicated Linux amd64 workflow supplies separate exact-head evidence. Six `EnvoyResultsTests` cases run in the offline matrix and reject incomplete/failed reports, bringing tooling to 48 and the solution to 258. No extra runtime/library dependency or schema changes are introduced.

## Preview package and update evidence

[T24 readiness](../docs/plan/T24-PREVIEW-READINESS.md) maps eleven added offline cases and two actual-catalog cases to notice bytes and source/schema/rule reporting. Tooling has 59 cases, Protocol has 14 and solution discovery has 271. Tests check exact old/new rules and pins, added/removed constraints, unproven validation status, incomplete reports, the actual diff CLI without generated bindings and original/derived metadata separation. `repository verify` retains the full reproducibility snapshot and every test-consumer lock beside CI reports; it also verifies actual redistributed notices against locked hashes. Existing fresh-package suites and executable consumers continue to prove package ownership and target/framework boundaries. No optional-validation parity claim is added.

## Delta subscription state

[T13 evidence](../docs/plan/T13-DELTA-SUBSCRIPTIONS.md) maps V16 to twelve expected state traces and two focused ownership/initialization tests. Core has 152 cases and the solution has 274. The existing Go oracle invokes actual pinned Delta subscription APIs and compares every state; no subscription algorithm is copied into comparison glue. The full fresh Core package consumer includes the new fixture/support sources and tests. Server request dispatch, Delta cache/watch responses and network behavior remain T14.

## Delta cache foundation

[T14 foundation](../docs/plan/T14-DELTA-CACHE.md) adds thirteen cases (Core 165, solution 287), including fourteen independently declared cache outcomes compared with actual pinned Go payloads, versions, removals, status and lazy maps. Existing custom-producer and SotW lifecycle assertions remain. The full fresh Core consumer runs the same 165 cases. Stream callback/nonce behavior, first-request dispatch and Delta HTTP/2 remain the next T14 increment.

## Delta stream processing

[T14 stream evidence](../docs/plan/T14-DELTA-STREAMS.md) maps sixteen added cases (Core 181, solution 303) to shared-channel draining, original-request callback order, per-type initial versions, nonce/NACK updates, post-send returned versions, asynchronous watch disposal and cleanup. `DeltaStreamCorpusTests.SourceTraces_MatchDeclaredDeltaCallbacksWatchesAndSends` exports ten independently declared traces; `GoOracle/delta_streams.go` invokes the actual pinned Delta server and compares exact events and disposal counts. `repository verify` runs this comparison and the full 181-case fresh Core consumer. Delta gRPC methods, real HTTP/2 and released-Envoy Delta proof remain separate.

## Delta gRPC transport

[T14 Delta gRPC evidence](../docs/plan/T14-DELTA-GRPC.md) maps twenty-two added cases to all eleven generated Delta RPCs, real HTTP/2 payload/version/nonce delivery, reconnect suppression/update/removal/NACK, registered legacy options, normal host authorization, Core/application status translation, call cancellation and host stopping. The endpoint inventory now pins 28 declarations across eleven services: nine SotW, eleven Delta and eight deferred Fetch methods. Existing SotW assertions remain; the obsolete Delta-Unimplemented assertion is replaced by transport evidence, while Fetch-Unimplemented is retained. Hosting has **53** cases and solution discovery **325**. The complete hosting suite runs again as a fresh package consumer. Released-Envoy Delta remains a separate V32/T23 gate.

## LinearCache verification

[T15 evidence](../docs/plan/T15-LINEAR-CACHE.md) maps eleven native cases to caller-named ownership, lazy shared serialization/hashes, mixed modes/indexes, CDS/LDS full state, unsupported Fetch, serialization failures and gated channel cancellation/disposal. Core has **192 tests** and the full solution **336**. The entire Core suite runs again against the freshly packed package. Thirty-one declared source cases also run through the actual pinned Go LinearCache in `repository verify`; reports compare every response and watch/resource count, normalizing only unspecified resource order. These cache/package checks do not claim network or released-proxy acceptance.

## MuxCache verification

[T16 evidence](../docs/plan/T16-MUX-CACHE.md) maps nineteen native cases to separate classifiers, original-input/registration/task delegation, fixed index and child ownership, missing/child errors, optional Fetch and mixed Snapshot/Linear progress/cancellation. Core has **211 tests** and the solution **355**. The full Core suite also runs against the freshly packed package. Twelve shared cases compare actual pinned Go MuxCache outcomes, including both real children in both modes, selected-watch cancellation, three missing-route paths and custom/Linear Fetch. Counts are observed before fixture cleanup; response maps/versions/payloads compare exactly, with only unspecified resource order normalized. These remain cache/package checks, separate from transport and proxy proof.

## TTL and heartbeat verification

[T17 evidence](../docs/plan/T17-TTL-HEARTBEATS.md) maps nine native cases to explicit enablement, repeated payload-free refreshes, source prefix/non-TTL limits, blocked-write shutdown/disposal, interval validation, lazy serialization, stable versions and independent Delta watches. Core has **220 tests** and the solution **364**; all Core cases run again against the fresh package. Fake-time tests use centrally pinned, test-private Microsoft.Extensions.TimeProvider.Testing 10.11.0. Thirteen cases also call the actual Go heartbeat cache with a positive sentinel and source-lock scan barrier, comparing TTL wire fields, payload/version/metadata and pending counts without sleep-based absence claims. These do not establish live proxy refresh/expiry (V33).

## Fetch and HTTP gateway

`SnapshotFetchTests` and `FetchServerTests` cover cache polling and the shared callback/materialization engine. `FetchEndpointTests` exercises nine generated unary clients, rate-limit SotW and the watch-only/authorization/cancellation boundaries over Kestrel HTTP/2. `HttpGatewayTests` covers eight HTTP routes, JSON/Any, statuses, path cleaning and ordinary endpoint conventions. Fourteen cache and twenty-three HTTP inputs export actual observations to `fetch-corpus.json` / `gateway-corpus.json`; `repository verify` compares them with actual pinned Go APIs. [T18 evidence](../docs/plan/T18-FETCH-GATEWAY.md) maps each requirement to exact tests and distinguishes bounded source/network proof from full proxy acceptance. Fresh package consumers include these tests and all support sources.

## Focused ADS client

`SotwAdsClientTests` verifies initialization/options, receive/ACK/NACK and source failure/reinit state; `SotwAdsClientLifecycleTests` verifies three bounded channel-gated ownership cases; `SotwAdsClientIntegrationTests` uses the existing Kestrel host for real HTTP/2 updates and errors. Twelve independently declared traces export `ads-client-corpus.json`; the repository CLI compares them with actual pinned Go ADSClient calls. [T19 evidence](../docs/plan/T19-SOTW-ADS-CLIENT.md) maps V26 to exact tests and documents the idiomatic .NET serialization/disposal boundaries.

## Full helper inventory and conversions

`MessageConversionsTests` directly covers return-new protobuf/Struct conversion, proto names, defaults/presence/enum/uint64, registered HCM/router Any in the existing example, nulls/unknown/malformed inputs and descriptor/WKT boundaries. Its corpus exports 17 independently expected cases and 74 symbol values to `conversion-corpus.json`; `repository verify` calls actual Go helpers/constants and compares semantic results. Existing ResourceCatalog/ResourceReferences/ResourceSerialization/preview tests remain the evidence for their unchanged behavior. [T20 compatibility](../docs/plan/T20-HELPER-COMPATIBILITY.md) contains every source mapping and scoped .NET adaptation.

## Root differential gate

Repository verification executes V05–V27 through 16 actual Go modes / 260 cases plus full helper symbols. DiscoveryTraceComparer retains stream-wide nonce associations in both protocols, with dedicated positive/negative tests. Nine shared Fetch traces compare hook/error/correlation behavior and gateway traces cover every route. Fifteen Go corruptions plus both stream-association negatives must fail. Root artifacts retain exact IDs, pins, diagnostics and .NET dispositions. [T21 root mapping](../docs/plan/T21-ROOT-DIFFERENTIAL.md) distinguishes T22/T23/T26 gates.

## Root lifecycle verification

[T22 root lifecycle](../docs/plan/T22-ROOT-LIFECYCLE.md) maps the remaining V14/V15/V28–V30 requirements to Delta cleanup, Delta/Fetch active-hook host shutdown, explicit heartbeat timer disposal and existing Linear/Mux/source progress tests. Seven new cases bring the solution to 474 (Core 264, Hosting 109). The finite Delta ADS run adds 64 streams/256 responses/384 requests and sixteen zero-watch memory samples; all three lifecycle reports are retained by repository verify. Process-memory samples are diagnostic, not an SLA or proof of unrestricted soak stability. Fresh package consumers run the same lifecycle suites. Released-proxy Delta/TTL remains T23.

## Root released-Envoy verification

[T23 root evidence](../docs/plan/T23-ROOT-ENVOY.md) extends envoy verify to 35 checks: retained twenty SotW checks, nine actual Delta/ADS checks and six explicit Delta TTL checks. CI runs the same immutable Envoy 1.40.1/SDK images on Linux amd64 and arm64. Delta verifies four-family traffic/admin state, removal/re-addition and reconnect initial versions. The TTL producer is test-only and uses existing passthrough envelopes; it adds no automatic Delta scheduler. The default proxy's SotW CDS heartbeat incompatibility is recorded as a limitation. Eight additional offline report-verifier cases bring solution discovery to 482, with actual proxy/CI results reported separately.

## Root update-report verification

[T24 root readiness](../docs/plan/T24-ROOT-READINESS.md) adds two focused cases for exact authored-input/corpus/workflow fingerprints and conservative full-root verification selection. It covers build-output exclusion, normalized path/LF identity, real source changes, all sixteen current Go/.NET groups, explicit commands and the distinction between selection and passing evidence. Existing rule deltas/original metadata, package graph and notice tests remain authoritative. At the T24 run, solution discovery was 484 (tooling/provenance 79), and the update report did not establish validation acceptance. The later [T26 report](../docs/plan/T26-VALIDATION-CONFORMANCE.md) records declared-scope conformance and its limits.

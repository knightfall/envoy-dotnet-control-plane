# .NET Envoy control plane

A .NET 10 library for building an [Envoy](https://www.envoyproxy.io/) xDS management server. Publish configuration from your application and serve it to Envoy over gRPC using State of the World (SotW) or Delta discovery.

[![Upstream verification](https://github.com/knightfall/envoy-dotnet-control-plane/actions/workflows/upstream-verification.yml/badge.svg?branch=main)](https://github.com/knightfall/envoy-dotnet-control-plane/actions/workflows/upstream-verification.yml)
[![Released Envoy interoperability](https://github.com/knightfall/envoy-dotnet-control-plane/actions/workflows/envoy-interop.yml/badge.svg?branch=main)](https://github.com/knightfall/envoy-dotnet-control-plane/actions/workflows/envoy-interop.yml)
[![NuGet](https://img.shields.io/nuget/vpre/Knightfall.Envoy.ControlPlane?label=NuGet)](https://www.nuget.org/packages/Knightfall.Envoy.ControlPlane)
[![GitHub release](https://img.shields.io/github/v/release/knightfall/envoy-dotnet-control-plane?include_prereleases)](https://github.com/knightfall/envoy-dotnet-control-plane/releases)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/knightfall/envoy-dotnet-control-plane/badge)](https://scorecard.dev/viewer/?uri=github.com/knightfall/envoy-dotnet-control-plane)
[![License](https://img.shields.io/github/license/knightfall/envoy-dotnet-control-plane)](LICENSE)

## Why this project exists

If your ASP.NET Core service already decides which backend serves each tenant, it can also publish those decisions to Envoy. When a tenant moves to a new backend, your C# code can read the updated mapping, build a new route configuration and publish it over xDS. You can keep that logic in the same service without running Kubernetes or maintaining a separate Go or Java control plane.

We check selected xDS behaviors against the upstream Go implementation and test interoperability with live Envoy instances. In [matched Named Delta trials](docs/performance.md#matched-go-and-net-fan-out-results) with 1,000 plaintext loopback streams, a .NET source build after `1.0.0-rc.3` recorded 64% lower median batch p99 latency for endpoint updates and used 39% less server CPU time per update than `go-control-plane`. The .NET process used about twice as much resident memory after the updates and had higher p99 reconnect latency.

## Status and requirements

All five packages target **.NET 10** (`net10.0`). The library implements a selected v3 root-library surface of Envoy's Go control plane (`envoyproxy/go-control-plane`). See the [compatibility report](docs/compatibility/root-1.0.md) for tested scope and limitations, the [1.0.0-rc.3 release notes](docs/releases/1.0.0-rc.3.md) for package changes, and [GitHub Releases](https://github.com/knightfall/envoy-dotnet-control-plane/releases) for published artifacts.

The library provides xDS infrastructure, not a complete control plane application. Your application builds and publishes resources and owns configuration sources, persistence, rollout decisions, transport security, and authentication.

## Installation

For an ASP.NET Core management server, add the hosting package to a .NET 10 project:

```sh
dotnet add package Knightfall.Envoy.ControlPlane.AspNetCore --version 1.0.0-rc.3
```

The hosting package brings in Core and Protocol transitively. Reference `Knightfall.Envoy.ControlPlane` directly for transport-independent caches and protocol engines, and add `Knightfall.Envoy.ControlPlane.Validation` only when the application needs explicit semantic validation. See [Packages](#packages) and the [usage guide](docs/usage.md) for details.

## Quick start

Create a .NET 10 ASP.NET Core web application, add the hosting package above, and replace `Program.cs` with the following. It publishes a cluster for node `node` and maps the gRPC discovery services:

```csharp
using Envoy.Config.Cluster.V3;
using Envoy.Config.Core.V3;
using Envoy.ControlPlane.AspNetCore;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.ListenLocalhost(18000,
    endpoint => endpoint.Protocols = HttpProtocols.Http2));
var cache = new SnapshotCache();
var cluster = new Cluster
{
    Name = "service",
    Type = Cluster.Types.DiscoveryType.Eds,
    ConnectTimeout = Duration.FromTimeSpan(TimeSpan.FromSeconds(1)),
    EdsClusterConfig = new Cluster.Types.EdsClusterConfig
    {
        EdsConfig = new ConfigSource
        {
            Ads = new AggregatedConfigSource(),
            ResourceApiVersion = ApiVersion.V3,
        },
        ServiceName = "service",
    },
};
var snapshot = new Snapshot("v1", new Dictionary<string, IEnumerable<IMessage?>>
{
    [ResourceTypeUrls.Cluster] = [cluster],
});
await cache.SetSnapshotAsync("node", snapshot);
builder.Services.AddSingleton<IConfigWatcher>(cache);
builder.Services.AddEnvoyControlPlane();
var application = builder.Build();
application.MapEnvoyControlPlane();
await application.RunAsync();
```

Run with `dotnet run`. It listens for xDS requests on `localhost:18000`; a client using node ID `node` can request the `service` cluster. This is a **partial snapshot** (the cluster expects endpoint discovery). The [maintained example](examples/Envoy.ControlPlane.Example/README.md) adds endpoints, routes, a listener, and a live update source.

The quick start uses cleartext HTTP/2 on loopback for local development. Before deploying, review [Production gotchas and compatibility](#production-gotchas-and-compatibility) and the [hosting guide](src/Envoy.ControlPlane.AspNetCore/README.md).

## Features

- **Caches:** `SnapshotCache` (per-node snapshots with per-key publication isolation), `LinearCache` (single resource type), and `MuxCache` (routes requests to child caches).
- **Discovery protocols:** State of the World (SotW) and Delta discovery across separate services and aggregated discovery service (ADS), with lifecycle callbacks and cancellation.
- **Hosting and Fetch:** ASP.NET Core / Kestrel gRPC adapters (30 gRPC methods across 12 services), unary Fetch, and an opt-in HTTP/JSON discovery gateway (8 routes).
- **Bindings, helpers, and client:** Generated Protocol messages and contracts for the pinned standard catalog, resource/conversion helpers, and a focused SotW ADS client (`SotwAdsClient`).
- **TTL and optional validation:** TTL response envelopes, caller-owned SotW heartbeat scheduling, and a separate explicit semantic validator with zero Core/hosting dependency.

## Packages

| NuGet package | Responsibility |
|---|---|
| [Knightfall.Envoy.ControlPlane.Protocol](https://www.nuget.org/packages/Knightfall.Envoy.ControlPlane.Protocol) | Authoritative generated messages, descriptors, original PGV definitions, and gRPC contracts |
| [Knightfall.Envoy.ControlPlane.Validation.Annotations](https://www.nuget.org/packages/Knightfall.Envoy.ControlPlane.Validation.Annotations) | Shared derived Protovalidate annotation definitions; no evaluator |
| [Knightfall.Envoy.ControlPlane](https://www.nuget.org/packages/Knightfall.Envoy.ControlPlane) | Caches, snapshots, protocol engines, Fetch, ADS client, and helpers |
| [Knightfall.Envoy.ControlPlane.AspNetCore](https://www.nuget.org/packages/Knightfall.Envoy.ControlPlane.AspNetCore) | Kestrel/gRPC adapters, DI registration, endpoint mapping, and optional HTTP gateway |
| [Knightfall.Envoy.ControlPlane.Validation](https://www.nuget.org/packages/Knightfall.Envoy.ControlPlane.Validation) | Explicit optional evaluator with a separate dependency graph and declared validation scope |

Package IDs use the `Knightfall.Envoy.ControlPlane` prefix; assembly names retain their `Envoy.ControlPlane.*` names, generated C# namespaces follow upstream protobuf `csharp_namespace` options or protoc defaults (while Core and hosting use `Envoy.ControlPlane.*`), and protobuf full names retain their original upstream identities. See the [usage guide](docs/usage.md) for package references and examples.

## Performance at a glance

Matched Linux x64 comparison against pinned `envoyproxy/go-control-plane` (`67c5345`, Go 1.26.10) vs a post-`1.0.0-rc.3` .NET 10 source build (`2f6e641`, SDK 10.0.400, runtime 10.0.15, Server GC—not the published `1.0.0-rc.3` package). Workload: 1,000 loopback plaintext ADS streams, 100 named EDS resources, 1 changed endpoint every 250 ms, 4 logical CPUs for the server, 4 for the Go driver, listener backlog 4,096. Each cell reports the median of three interleaved trials and `[min–max]` range (984,000 validated ACKs across 12 trials):

| Metric | Named Delta Go | Named Delta .NET | Named SotW Go | Named SotW .NET |
|---|---|---|---|---|
| Batch update p99 (ms) | 38.88 [32.80–39.20] | **13.93** [13.86–15.34] | 192.72 [130.74–196.98] | **130.42** [127.26–176.70] |
| Pooled update p99 (ms) | 46.43 [43.10–49.13] | **27.85** [21.48–33.25] | 194.90 [192.39–200.13] | 201.07 [194.10–215.45] |
| Server CPU per update (ms) | 101.46 [87.71–101.88] | **61.46** [58.12–63.96] | 508.33 [413.54–523.75] | **225.83** [208.12–237.08] |
| RSS after measured updates (MiB) | **115.12** [113.17–118.88] | 227.03 [225.19–230.73] | **127.37** [126.10–132.15] | 303.01 [302.64–303.11] |

- **Lower latency and CPU, higher RSS:** On Named Delta, .NET achieved 2.8x lower batch p99 and 39% lower server CPU than Go, while using ~2x Go's process RSS. Prefer **Delta xDS** for large or frequently changing resource sets.
- **512 MiB container sizing:** Keep **Server GC** (and test `DOTNET_GCConserveMemory=5`, which held peak cgroup memory at 354–368 MiB with 0.17%–0.57% GC pause time). Avoid Workstation GC for high-fan-out SotW (8.13% wall time paused).
- **Tested scope:** These figures cover single-machine plaintext loopback ADS with a shared EDS snapshot. Measure mTLS, multi-family churn, slow consumers and extended soaks before sizing a deployment.

For node-independent collections, see the [LinearCache wildcard benchmarks](docs/performance.md#linearcache-wildcard-fan-out). They cover in-process delivery and ACKs, plus 100 loopback gRPC connections with plaintext and mTLS.

See **[Performance and operational tuning](docs/performance.md)** for full tables, soak metrics, GC pause comparisons, Kestrel backlog diagnostics, and caveats.

## Production gotchas and compatibility

Review these operational and protocol boundaries before deploying:

- **Kestrel listen backlog on reconnect bursts:** Kestrel defaults to `Backlog = 512`, which overflowed during 1,000-client reconnect bursts (205 listen drops / SYN retransmits). Configure `builder.WebHost.UseSockets(o => o.Backlog = 4096)` and check Linux `net.core.somaxconn`. See [Reconnect bursts and listen backlog](docs/performance.md#reconnect-bursts-and-listen-backlog).
- **Container memory limits and GC:** Set an explicit container memory limit so .NET derives a bounded GC heap budget (for example, 384 MiB under a 512 MiB cgroup). If you also set `DOTNET_GCHeapHardLimit`, note that it caps committed memory for the GC heap and GC bookkeeping—not total process memory—so leave headroom inside the container memory limit for thread stacks, native allocations, and other non-GC process memory. Uncapped Server GC defers full collections and can hold substantial heap growth and fragmentation. See [Container memory and GC tuning](docs/performance.md#container-memory-and-gc-tuning).
- **Retired-node cleanup:** Call `SnapshotCache.ClearSnapshot(nodeId)` only after a node's streams, watches, and pending publications finish. Clearing removes local cache state only—it sends no deletions to Envoy. See [Live updates, rollbacks and clearing](docs/usage.md#live-updates-rollbacks-and-clearing).
- **Security and authentication:** `Node.Id` is a cache routing key, not an authenticated identity. Configure TLS and ASP.NET Core authorization on `MapEnvoyControlPlane()` and `MapEnvoyControlPlaneHttpGateway()`. Inspect the authenticated user via `ServerCallContext.GetHttpContext().User` in the stream-open callback for streaming RPCs (retaining per-stream auth state keyed by protocol/engine and stream ID until close, since SotW and Delta assign stream IDs independently; SotW response callbacks receive the cache publication context and Delta response callbacks receive no context) and in the Fetch request callback for gRPC unary Fetch, or via `HttpContext.User` from `ResponseContext.State` in the Fetch request callback for the HTTP gateway. See [Security and authorization](src/Envoy.ControlPlane.AspNetCore/README.md#security-and-authorization).
- **Immutable snapshots and explicit checks:** Retained protobuf messages and snapshot indexes must stay stable; publish replacement objects for updates. `SetSnapshotAsync` runs neither `EnsureConsistent()` nor optional schema validation, and returning does not mean Envoy ACKed or applied the config.
- **Envoy 1.40.1 protocol behaviors:**
  - Default SotW CDS treats payload-free heartbeats as empty CDS state and removes clusters; use explicit caller-supplied Delta TTL envelopes if TTL refresh is required ([T23 report](docs/plan/T23-ROOT-ENVOY.md)).
  - Envoy 1.40.1 ACKs Delta EDS tombstones while retaining its last accepted assignment; publish a `ClusterLoadAssignment` with the same `ClusterName` and empty `Endpoints` to clear upstream endpoints.
- **Intentional .NET adaptations and stream limits.** `SnapshotCache` isolates publications per cache key. Established Delta streams resend explicitly requested names per the Envoy spec. Dedicated RPCs reject mismatched type URLs with `InvalidArgument`. ADS defaults to 64 distinct type URLs per stream. Current source builds also limit the latest normalized requests to 4 MiB in aggregate. Delta limits subscription state to 16,384 entries and 1,048,576 UTF-16 code units. See [stream options](docs/public-api.md#options-and-extension-points).
- **Catalog and runtime boundaries:** Targets `net10.0` (trimming and Native AOT are unproven). Broader contrib/legacy catalogs and the standalone xDS matcher remain deferred. Semantic validation is explicit and optional with declared rule coverage and exceptions ([T26 report](docs/plan/T26-VALIDATION-CONFORMANCE.md)).

The [compatibility report](docs/compatibility/root-1.0.md) and [public API contracts](docs/public-api.md) are authoritative for the full surface and evidence.

## Run the example

Use the SDK specified in [global.json](global.json). A fresh checkout must generate bindings before building the example. Choose a writable source cache outside the checkout and replace `<source-cache>` with its path:

```sh
dotnet run --project tools/Envoy.ControlPlane.Tools -- bindings generate --cache <source-cache>
dotnet run --project examples/Envoy.ControlPlane.Example
```

Generation retrieves immutable sources and pinned Buf and official C# plugins; initial generation and dependency restore need network access. Built-package consumers do not need Go or Buf.

The example listens on loopback port `18000` and publishes a listener, route, cluster, and endpoint graph for node `node` (describing Envoy port `10000` forwarding to `127.0.0.1:8080`). Changing `BackendPort` or `ListenerPort` in `appsettings.json` publishes a replacement snapshot. See [example instructions](examples/Envoy.ControlPlane.Example/README.md).

## Build and verification

After generating bindings as shown above, run the maintained verification entry points from the checkout root:

```sh
dotnet run --project tools/Envoy.ControlPlane.Tools -- repository verify
dotnet run --project tools/Envoy.ControlPlane.Tools -- envoy verify
```

- `repository verify` builds, tests, and packs the solution, runs the pinned Go differential corpora, verifies the split-Delta replay fixture, and executes clean package consumers.
- `envoy verify` requires a Linux or macOS client connected to a Linux amd64 or arm64 Docker engine (native Windows clients are rejected before contacting Docker) and runs the 35-check released Envoy 1.40.1 graph probe (SotW, Delta, removal/reconnect, and explicit Delta TTL).
- To run the Docker-based Testcontainers live Envoy integration suite (SotW, Delta, split-Delta replay, REST polling, MuxCache, TLS/mTLS/SDS rotation, fleet isolation, validation, and containerized package smoke tests):

```sh
dotnet restore tests/Envoy.ControlPlane.Integration.Tests --locked-mode
dotnet test --project tests/Envoy.ControlPlane.Integration.Tests --configuration Release --no-restore
```

CI verifies Linux, macOS, and Windows for builds, Go comparisons, and package consumers; the Envoy workflow runs both `envoy verify` and the Testcontainers suite on Linux amd64 and arm64. The separate low-level gRPC transport micro-probe (`transport benchmark`) runs by manual dispatch only.

## Documentation

### Guides and references

- **[Performance and operational tuning](docs/performance.md):** Matched Go vs .NET benchmarks, uncapped and capped soaks, 512 MiB GC tuning, Kestrel reconnect backlog, and operational caveats.
- **[Usage and migration](docs/usage.md):** Package consumption, hosting, live updates/rollbacks, custom resource families, production gotchas, and migration.
- **[ASP.NET Core hosting guide](src/Envoy.ControlPlane.AspNetCore/README.md):** DI, authentication/authorization, Kestrel/GC tuning, gRPC status mapping, and optional HTTP gateway.
- **[Core library guide](src/Envoy.ControlPlane/README.md):** Snapshots, watches, `SnapshotCache`, `LinearCache`, `MuxCache`, SotW/Delta engines, TTL heartbeats, Fetch, and `SotwAdsClient`.
- **[Public API and lifetime contracts](docs/public-api.md):** Extension surfaces, options, concurrency/backpressure, and error semantics.
- **[Compatibility report](docs/compatibility/root-1.0.md)** and **[Validation conformance](docs/plan/T26-VALIDATION-CONFORMANCE.md):** Tested scope, proxy pins, adaptations, and exceptions.

### Verification, contributing, and releases

- **[Test guide](tests/README.md)** and **[Tool commands](tools/README.md):** Verification suites, live Envoy integration tests, coverage, and upstream update commands.
- **[Contributing](CONTRIBUTING.md)** and **[Repository guidance](AGENTS.md):** Setup, coding conventions, PR workflow, and [security reporting](SECURITY.md).
- **[Verifying a published package](docs/releases/VERIFYING.md)** and **[Publishing process](docs/releases/PUBLISHING.md):** Supply-chain verification, SBOMs, and release controls.

### Historical design and planning

- **[Architecture](docs/architecture/ARCHITECTURE.md)**, **[Decision register](docs/architecture/DECISIONS.md)**, and **[Implementation plan](docs/plan/IMPLEMENTATION-PLAN.md):** Planning-stage design, tradeoffs, and task definitions retained for context (plans describe intent, not proof of implementation).

## License

Apache License 2.0. See [LICENSE](LICENSE).

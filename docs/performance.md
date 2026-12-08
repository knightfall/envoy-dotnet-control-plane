# Performance and operational tuning

This guide records measured xDS fan-out performance against pinned `envoyproxy/go-control-plane` (`67c5345367582741334e34ffc66a561b0ce32946`), container memory and GC behavior, Kestrel listen-backlog sizing for reconnect bursts, and practical operational tuning for .NET 10 deployments. Candidate .NET measurements used post-`1.0.0-rc.3` source builds (`2f6e641` for the matched Go/.NET trials and `6200fce` for the candidate soaks), not the published `1.0.0-rc.3` NuGet packages. Baseline soaks, listen-backlog trials, and 100-client warmup attribution runs used the archived PR #153 build (`0549daa`, whose Git tree matches merged `ee34c2a`), and the historical transport micro-probe used `6bcdf28`.

## Key takeaways

- **Prefer Delta xDS for large or frequently changing resource sets.** In the matched 1,000-client named EDS trials (`2f6e641`), .NET Named Delta delivered a **13.93 ms** median batch update p99 (2.8x lower than Go's 38.88 ms) and **61.46 ms** server CPU per update (39% lower than Go's 101.46 ms). In the separate 4-minute .NET soak runs (`6200fce`), steady post-reconnect allocation was **2.36 MiB/round** for Named Delta versus **13.93 MiB/round** for Named SotW.
- **Expect higher RSS than Go, and size containers explicitly.** RSS sampled after the measured updates on .NET in the matched trials was **227 MiB** (Named Delta) and **303 MiB** (Named SotW) versus Go's **115 MiB** and **127 MiB** for 1,000 streams (an end-of-window sample per trial, not a continuous peak). Uncapped Server GC defers full collections and can hold substantial heap growth and fragmentation.
- **Keep Server GC and test `DOTNET_GCConserveMemory=5`.** Under a 512 MiB cgroup limit (swap disabled), Workstation GC spent **8.13%** of wall time paused on 1,000-client SotW (63 Gen2 collections). Default Server GC spent **1.07%**, and Server GC with `DOTNET_GCConserveMemory=5` spent **0.57%** (0.17% on Delta) while keeping peak cgroup usage at **354–368 MiB**.
- **Raise Kestrel's socket listen backlog for large reconnect bursts.** Kestrel defaults to `Backlog = 512`. In 1,000-client reconnect trials, backlog 512 reproduced 205 kernel listen overflows and SYN retransmits (1,095 ms p99); raising `Backlog` to 4,096 (with matching `net.core.somaxconn`) recorded zero overflows across all trials.
- **Retire idle nodes explicitly.** After a node's streams, watches, and pending publications finish, call `SnapshotCache.ClearSnapshot(nodeId)` to release its cached snapshot and status.

## Matched Go and .NET fan-out results

### Workload and environment

- **Workload:** 1,000 loopback plaintext ADS streams across **1,000 distinct node keys (one stream per node key)**, 100 named `ClusterLoadAssignment` (EDS) resources, four endpoints per resource, and one changed endpoint per publication at 250 ms intervals. For each fleet update, the server built one snapshot, started the ACK timer, and published that same snapshot sequentially to all 1,000 node keys (a single publication to one shared node key with 1,000 watches exercises a different path). The same Go driver validated generation and resource contents before sending every ACK, and the observer measured from publication start through receipt of the matching ACK on the server.
- **Trial protocol:** Fresh server per trial, 32 warmup updates, 1 second idle, 48 measured updates, followed by a full 1,000-client reconnect after publishing a new generation. Runs alternated Go/.NET, .NET/Go, Go/.NET for each protocol (12 trials total; 984,000 validated ACKs across initial, warmup, measured, and reconnect phases). Benchmark harness sources, raw arrays, and binary hashes are recorded in the [PR #154](https://github.com/knightfall/envoy-dotnet-control-plane/pull/154) evidence set outside this repository tree.
- **Host and runtimes:** Linux x64 (kernel `7.0.0-44-generic`, AMD Ryzen 7 8700G). Server pinned to logical CPUs 0–3, driver to CPUs 4–7 (maximum four processors each). Both listening sockets had an effective kernel backlog (`ss` `Send-Q`) of 4,096, within the host `net.core.somaxconn` ceiling of 4,096 for every trial.
  - Go: `go-control-plane` `67c5345367582741334e34ffc66a561b0ce32946`, built with Go `1.26.10`.
  - .NET: source `2f6e641f3a58709a8c5c7d3811f9af8f8f876c7e`, Release SDK `10.0.400`, runtime `10.0.15`, Server GC.

### Measured comparison

Each cell shows the median of three paired trials and the observed `[min–max]` range. Pooled p99 aggregates 48,000 individual measured ACKs per trial; batch p99 is the median of the 48 within-generation p99s. CPU is whole-server user + system CPU across the full 48-round measured window (including 250 ms cadence gaps) divided by 48. RSS reflects the whole server process (managed heap, runtime, and transport buffers).

| Metric | Named Delta Go | Named Delta .NET | Named SotW Go | Named SotW .NET |
|---|---|---|---|---|
| Pooled update p99 (ms) | 46.43 [43.10–49.13] | 27.85 [21.48–33.25] | 194.90 [192.39–200.13] | 201.07 [194.10–215.45] |
| Batch update p99 (ms) | 38.88 [32.80–39.20] | 13.93 [13.86–15.34] | 192.72 [130.74–196.98] | 130.42 [127.26–176.70] |
| Pooled update p50 (ms) | 20.12 [17.84–20.79] | 10.92 [10.80–11.32] | 114.90 [83.98–119.73] | 95.16 [92.90–99.11] |
| Server CPU per update (ms) | 101.46 [87.71–101.88] | 61.46 [58.12–63.96] | 508.33 [413.54–523.75] | 225.83 [208.12–237.08] |
| RSS after warmup (MiB) | 119.20 [117.73–124.67] | 224.85 [223.56–225.35] | 129.62 [125.70–131.22] | 274.57 [257.16–286.12] |
| RSS after measured updates (MiB) | 115.12 [113.17–118.88] | 227.03 [225.19–230.73] | 127.37 [126.10–132.15] | 303.01 [302.64–303.11] |
| Initial connection p99 (ms) | 351.66 [242.54–364.57] | 325.20 [306.94–365.67] | 322.53 [245.47–384.50] | 369.31 [332.95–371.26] |
| Reconnect p99 (ms) | 95.52 [86.33–137.05] | 141.12 [128.75–205.25] | 273.49 [266.98–273.49] | 288.13 [181.38–303.58] |

Measured rounds exceeding the 250 ms publication cadence:

- **Named Delta:** Go `0/144`, .NET `0/144`.
- **Named SotW:** Go `0/144`, .NET `1/144`.

## Soak runs and reconnect fan-out

To test sustained memory behavior across repeated fleet reconnects, single-run soaks published one shared 100-resource EDS snapshot sequentially to 1,000 distinct node keys (one stream each) at 250 ms intervals, reconnecting all clients every 120 rounds, followed by connected/disconnected GC checkpoints, node churn, and independent snapshots. Uncapped soaks ran for 960 rounds (~4 minutes); 512 MiB cgroup-capped soaks ran for 360 rounds (~91 seconds). Unlike the matched trials above, soak CPU counts server process ticks only during each active publish-and-ACK window (excluding cadence gaps). Baselines are the archived same-host runs (`0549daa`, identical Git tree to merged PR #153 `ee34c2a`), not interleaved with the candidate (`6200fce`).

Prior to PR #154 (`ee34c2a`), clients that reconnected with `DeltaDiscoveryRequest.InitialResourceVersions` (`initial_resource_versions`) in a different key enumeration order from the snapshot's canonical order fell off the shared Delta version-map fast path and copied per-stream version state on every subsequent update. Commit `6200fce` (followed by `2f6e641` on PR #154, built from source after `1.0.0-rc.3` and not included in the published `1.0.0-rc.3` packages) preserves shared canonical version maps across shuffled `initial_resource_versions` reconnects while keeping client removal wire order, shares matching exact subscription name lists, and indexes full SotW payload bytes.

### Uncapped four-minute soak

960 update rounds (~242 seconds), reconnect every 120 rounds:

| Protocol | Revision | Allocation before to after reconnect (MiB/round) | Batch p99 before to after (ms) | CPU (ms/update) | Live heap diff (KiB/stream) | Peak sampled steady RSS (MiB) | Late rounds |
|---|---|---|---|---:|---:|---:|---:|
| Named Delta | `0549daa` / `ee34c2a` (PR #153) | 2.70 -> 6.13 | 11.74 -> 16.11 | 67.31 | 71.64 | 803.44 | 0 |
| Named Delta | `6200fce` (PR #154) | 2.34 -> 2.36 | 11.23 -> 11.03 | 46.02 | 40.43 | 401.33 | 0 |
| Named SotW | `0549daa` / `ee34c2a` (PR #153) | 14.34 -> 14.34 | 106.94 -> 109.14 | 177.40 | 56.44 | 683.88 | 1 |
| Named SotW | `6200fce` (PR #154) | 13.93 -> 13.93 | 109.45 -> 112.60 | 173.80 | 45.87 | 528.30 | 2 |

### Capped 512 MiB 90-second soak with Server GC

360 update rounds (~91 seconds), OS-enforced 512 MiB cgroup limit with swap disabled (384 MiB default GC heap budget), reconnect every 120 rounds:

| Protocol | Revision | Allocation before to after reconnect (MiB/round) | Batch p99 before to after (ms) | CPU (ms/update) | Live heap diff (KiB/stream) | Peak sampled steady RSS (MiB) | Late rounds |
|---|---|---|---|---:|---:|---:|---:|
| Named Delta | `0549daa` / `ee34c2a` (PR #153) | 2.70 -> 6.13 | 11.51 -> 17.18 | 67.89 | 71.65 | 415.04 | 0 |
| Named Delta | `6200fce` (PR #154) | 2.34 -> 2.36 | 11.74 -> 11.21 | 47.28 | 40.43 | 286.82 | 0 |
| Named SotW | `0549daa` / `ee34c2a` (PR #153) | 14.34 -> 14.34 | 107.24 -> 109.72 | 184.25 | 56.29 | 416.72 | 0 |
| Named SotW | `6200fce` (PR #154) | 13.93 -> 13.94 | 110.86 -> 112.47 | 181.11 | 45.81 | 392.53 | 0 |

Live heap difference subtracts forced-GC disconnected managed heap from connected managed heap and divides by 1,000 clients; it includes transport and runtime state. Three additional alternating paired SotW latency trials showed high trial-to-trial variance (one slower, two faster), so PR #154 reduces SotW memory and live heap per stream without claiming a consistent SotW latency improvement.

## Container memory and GC tuning

Under a 512 MiB OS-enforced cgroup limit with swap disabled (360 rounds, 1,000 clients, candidate `6200fce`), Server GC and Workstation GC behaved very differently under high-fan-out SotW allocation load:

| Protocol | GC configuration | Median batch p99 (ms) | CPU (ms/update) | Peak cgroup (MiB) | Cumulative GC pause (ms) | Wall time paused (%) | Gen2 collections | Late rounds |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| Delta | Server (default) | 11.32 | 47.28 | 362.30 | 243.76 | 0.269 | 3 | 0 |
| Delta | Workstation | 11.48 | 47.50 | 338.94 | 956.51 | 1.053 | 4 | 0 |
| Delta | Server + `ConserveMemory=5` | 11.24 | 47.31 | 353.80 | 150.39 | 0.166 | 3 | 0 |
| SotW | Server (default) | 111.89 | 181.11 | 394.09 | 975.22 | 1.074 | 3 | 0 |
| SotW | Workstation | 116.16 | 178.81 | 334.24 | 7,399.45 | 8.134 | 63 | 0 |
| SotW | Server + `ConserveMemory=5` | 110.23 | 171.14 | 367.88 | 516.14 | 0.568 | 3 | 0 |

Peak cgroup memory spans all soak phases including independent snapshots; pause time spans warm idle through the final update.

In a separate traced replay of the 512 MiB Workstation GC SotW workload, 723 suspensions occurred over 91.51 seconds alongside 723 small-object-heap GC starts (30 Gen0, 633 Gen1, 60 Gen2), with a median suspension of 20.25 ms, p95 of 44.96 ms, p99 of 48.51 ms, and max of 62.28 ms, overlapping every measured round before its p99 ACK. That traced repeat recorded 16.45 seconds of cumulative pause time (17.98% of elapsed time) and 2 late rounds, compared with 7.40 seconds (8.13%) over 90.97 seconds and 0 late rounds in the untraced matrix run despite similar allocations and collection counts (723 vs 724). Because a single traced repeat cannot separate instrumentation overhead from run-to-run variance, individual suspension durations describe the traced replay only.

### Practical GC and container sizing guidance

1. **Start with Server GC** (the ASP.NET Core default) and leave GC mode under application control.
2. **Set explicit container memory limits.** Inside a cgroup memory limit, .NET automatically derives a default GC heap budget (384 MiB under the 512 MiB limit tested above). Without a container limit, Server GC defers full collections while host RAM is plentiful: in the archived uncapped extended Delta soak, full GC count remained unchanged at 6 from rounds 240 through 860, increased to 7 by round 880 with a last-GC heap size of 467.92 MiB including 385.43 MiB of fragmentation, and reported a last-GC heap size of 83.85 MiB by round 900 (with full GC count still 7).
3. **Distinguish container limits from `DOTNET_GCHeapHardLimit`.** `DOTNET_GCHeapHardLimit` caps committed memory for the GC heap and GC bookkeeping, not total process memory. If you override it explicitly inside a container, leave room in the container memory limit for thread stacks, native allocations, and other non-GC process memory. See [.NET GC heap hard limit](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector#heap-hard-limit).
4. **Test `DOTNET_GCConserveMemory=5` against your ACK SLOs.** In the 512 MiB trials above, it lowered peak cgroup memory from 394 to 368 MiB (SotW) and 362 to 354 MiB (Delta) while also reducing cumulative pause time.
5. **Expect pooled I/O memory to remain after disconnects.** Kestrel retains pooled buffers across bursts (measured at 7.39 MiB after Delta disconnect and 18.49 MiB after SotW disconnect in the archived 512 MiB runs), so RSS does not return immediately to process-startup baseline when proxies disconnect.

## Reconnect bursts and listen backlog

When hundreds or thousands of Envoy proxies reconnect simultaneously (for example after a control-plane restart or rolling deployment), the TCP accept queue can overflow before xDS stream handling even begins. Kestrel's socket transport defaults to a listen backlog of **512**.

Controlled trials on the archived PR #153 build (`0549daa`, matching `ee34c2a`) with 1,000 wildcard SotW clients alternating Kestrel's backlog confirmed this root cause:

| Trial | Listen backlog | Reconnect p99 (ms) | `TcpExtListenOverflows` | `TcpExtListenDrops` | SYN retransmits | TCP timeouts |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 4096 | 154.13 | 0 | 0 | 0 | 0 |
| 1 | 512 | 1,094.99 | 205 | 205 | 205 | 205 |
| 2 | 4096 | 165.91 | 0 | 0 | 0 | 0 |
| 2 | 512 | 156.16 | 0 | 0 | 0 | 0 |
| 3 | 4096 | 421.08 | 0 | 0 | 0 | 0 |
| 3 | 512 | 155.32 | 0 | 0 | 0 | 0 |

### How to diagnose and configure

On Linux, watch `TcpExtListenOverflows` and `TcpExtListenDrops` (for example with `nstat -az TcpExtListenOverflows TcpExtListenDrops`) during reconnect bursts. Size Kestrel's backlog and the host's `net.core.somaxconn` sysctl for the maximum concurrent reconnect burst expected in your deployment:

```csharp
builder.WebHost.UseSockets(options =>
{
    options.Backlog = 4096;
});
```

Call `UseSockets` before `builder.Build()`. See [SocketTransportOptions.Backlog](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.server.kestrel.transport.sockets.sockettransportoptions.backlog?view=aspnetcore-10.0).

## Cold start and JIT warmup

On 100-client Named Delta runs using the archived PR #153 build (`0549daa`, matching `ee34c2a`), short warmups showed elevated CPU and early GC-correlated tail spikes:

- With only **3 warmup rounds**, 2 of 3 trials peaked at **12.94–13.79 ms** worst-round p99 (overlapping 10.38–11.81 ms GC pauses); the third trial peaked at **3.63 ms** with no GC pause in its ACK window.
- Increasing warmup to **32 rounds** lowered median server CPU per update across three trials from **51.88 ms** to **13.13 ms**, and cumulative JIT compilation time per measured round fell from **43.52 ms** to **5.89 ms**.

Expect higher CPU and occasional tail latency during initial process startup while tiered JIT promotes hot paths. Always warm up before benchmarking steady-state latency, and consider readiness warmup if strict low latency is required immediately after pod start.

## Memory footprint and node lifecycle

- **Why Delta allocates far less than SotW.** On each update of a 100-resource EDS snapshot in the 4-minute soak runs, Delta sent only changed resources and shared canonical version maps across streams (~2.36 MiB/round post-reconnect across 1,000 clients). SotW reuses cached resource payload bytes across streams via `SnapshotSotwPayloads`, but still constructs and serializes a fresh `DiscoveryResponse` envelope containing the full subscribed resource set (with per-stream nonces and `Any` wrappers) for each stream, and retains each watch's originating `DiscoveryRequest` resource-name list for `ISotwCallbacks.OnStreamResponseAsync` parity (~13.93 MiB/round and ~5.4 KiB/stream extra live heap over Delta).
- **Clear retired node keys.** `SnapshotCache` holds each node's latest snapshot and status until cleared. When a node is retired, allow its streams, watches, and in-flight publications to finish, then call `cache.ClearSnapshot(nodeId)`. Do not call `ClearSnapshot` on an active proxy expecting Envoy to delete resources; it sends no xDS deletion responses. See [Live updates, rollbacks and clearing](usage.md#live-updates-rollbacks-and-clearing).
- **Per-node publication ordering and progress.** Unlike pinned Go's cache-wide publication lock, `SnapshotCache` serializes snapshot publications and heartbeat refreshes per cache key and releases cache synchronization while waiting for channel capacity, so independent keys can publish while another key waits on a slow writer. Keys can still serialize briefly under the cache's shared selection lock, or wait when two keys concurrently trigger lazy Delta version-map preparation on the same unprepared `Snapshot` instance (and custom `IResourceSnapshot` or subscription implementations can introduce their own synchronization).
- **Kestrel HTTP/2 defaults.** Kestrel's default `MaxStreamsPerConnection` is 100 streams per TCP connection (not a limit of 100 Envoys—each Envoy typically opens one or a few ADS/xDS streams on its own connection). See [gRPC and Kestrel transport validation](plan/GRPC-KESTREL-VALIDATION.md#defaults-and-configuration-differences) for the full comparison of grpc-go and Kestrel defaults (4 MiB receive limit, 32 KiB header limits, keepalive settings, and receive windows).

## Scope and caveats

Qualify every benchmark result by its tested scope:

- **Single-machine loopback plaintext ADS.** The matched Go vs .NET trials ran on one Linux x64 host over loopback without TLS, mTLS, authentication middleware, or WAN latency. Three paired trials provide an observed range for this workload, not a deployment capacity guarantee or SLA.
- **Shared EDS snapshot shape.** Both the matched trials and soak runs published one shared 100-resource EDS snapshot (one changed endpoint per round) sequentially to 1,000 distinct node keys with one stream each.
- **Workloads not yet benchmarked at fleet scale:**
  - **TLS and mTLS xDS fan-out** (note: the earlier transport-only micro-probe in [GRPC-KESTREL-VALIDATION.md](plan/GRPC-KESTREL-VALIDATION.md) at `6bcdf28` measured synthetic 1- and 16-stream payloads without xDS cache overhead and observed plaintext throughput ranging from 5.5% below to 14.5% above `grpc-go`, alongside 14.1–26.0% lower TLS 1.2 and 15.2–27.1% lower TLS 1.3 throughput).
  - **Multi-family ADS** (LDS + RDS + CDS + EDS) with resource removals, partial subscriptions, and high churn across independent per-node snapshots.
  - **Slow-consumer backpressure** at fleet scale and **multi-hour continuous memory soaks**.
- **Runtime and AOT boundaries.** All measurements used .NET 10 JIT (`net10.0`) on Kestrel. Trimming and Native AOT are not verified or supported for these packages.
- **Manual transport micro-probe.** The repository's `transport verify` and `transport benchmark` CLI commands ([GRPC-KESTREL-VALIDATION.md](plan/GRPC-KESTREL-VALIDATION.md)) measure raw Kestrel/gRPC framing independently of the xDS caches and engines; their GitHub workflow runs by manual dispatch only.

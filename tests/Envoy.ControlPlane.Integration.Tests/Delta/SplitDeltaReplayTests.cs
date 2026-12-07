using System.Text.Json;
using Envoy.Config.Listener.V3;
using Envoy.ControlPlane.Integration.Tests.Harness;
using Envoy.ControlPlane.Resources;
using Envoy.Extensions.Filters.Network.HttpConnectionManager.V3;
using Envoy.Extensions.Filters.Network.TcpProxy.V3;
using Envoy.Service.Discovery.V3;
using Xunit;
using static Envoy.ControlPlane.Integration.Tests.Delta.DeltaAssertions;
using static Envoy.ControlPlane.Integration.Tests.Delta.SplitDeltaReplaySnapshot;
using static Envoy.ControlPlane.Integration.Tests.Harness.LiveEnvoyScenario;

namespace Envoy.ControlPlane.Integration.Tests.Delta;

public sealed class SplitDeltaReplayTests(ITestOutputHelper output)
{
    [Fact]
    public Task Split_ReplaysPinnedGoSnapshotsThroughEveryListener()
    {
        var revisions = Load();
        return RunAsync(async scenario =>
        {
            await using var backendA = scenario.Backend("A");
            await using var backendB = scenario.Backend("B");
            await Task.WhenAll(backendA.StartAsync(scenario.Token), backendB.StartAsync(scenario.Token));

            var wire = scenario.Host.Observations.Delta;
            var snapshots = new[]
            {
                revisions[0].Bind(backendA.Address, backendB.Address),
                revisions[1].Bind(backendB.Address, backendA.Address),
                revisions[2].Bind(backendA.Address, backendB.Address),
            };
            await scenario.PublishAsync(snapshots[0]);

            // The upstream HTTP listeners reference ALS. The empty cluster preserves
            // that bootstrap dependency without starting an access log collector.
            const string accessLogCluster = """
                  - name: als_cluster
                    type: STATIC
                    connect_timeout: 1s
                    typed_extension_protocol_options:
                      envoy.extensions.upstreams.http.v3.HttpProtocolOptions:
                        "@type": type.googleapis.com/envoy.extensions.upstreams.http.v3.HttpProtocolOptions
                        explicit_http_config: { http2_protocol_options: {} }
                """;
            string bootstrap = EnvoyProxyContainer.RenderSplitBootstrap(scenario.NodeId, scenario.Host.GrpcPort,
                delta: true, managementCluster: "xds_cluster", extraClusters: accessLogCluster);
            await using var proxy = scenario.Proxy(bootstrap, [FirstHttpPort, SecondHttpPort, TcpPort], listenerDrainSeconds: 1);
            await proxy.RunWithDiagnosticsAsync(output, async () =>
            {
                try
                {
                    await VerifyRevisionAsync(snapshots[0], "A", "B");
                    await scenario.PublishAsync(snapshots[1]);
                    await VerifyRevisionAsync(snapshots[1], "B", "A");
                    await scenario.PublishAsync(snapshots[2]);
                    await VerifyRevisionAsync(snapshots[2], "A", "B");

                    Assert.Equal(LiveDiscoveryResources.BasicTypes.Order(StringComparer.Ordinal),
                        wire.Opened.Select(stream => stream.TypeUrl).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                    Assert.All(wire.Responses, sent => Assert.Contains(wire.Opened,
                        opened => opened.StreamId == sent.StreamId && opened.TypeUrl == sent.Response.TypeUrl));
                    await StopAndVerifyAsync(scenario, proxy);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    WriteWireDiagnostics(wire);
                    throw;
                }
            }, scenario.Token);

            async Task VerifyRevisionAsync(Snapshot snapshot, string firstBackend, string secondBackend)
            {
                string version = snapshot.GetVersion(ResourceTypeUrls.Cluster);
                output.WriteLine($"Checking {version} on HTTP ports {FirstHttpPort}, {SecondHttpPort}, and TCP port {TcpPort}.");
                await scenario.UntilAsync(() =>
                {
                    AssertNoNacks(wire);
                    var delivered = wire.Responses.Where(sent => sent.Response.SystemVersionInfo == version && Acked(scenario, sent))
                        .SelectMany(sent => sent.Response.Resources.Where(resource => resource.Resource_ is not null)
                            .Select(resource => (sent.Response.TypeUrl, resource.Name)))
                        .ToHashSet();
                    return LiveDiscoveryResources.BasicTypes.All(type =>
                        snapshot.GetResourcesAndTtl(type)!.Keys.All(name => delivered.Contains((type, name))));
                }, $"ACKs delivering every split-Delta resource for {version}");

                await scenario.UntilAsync(async token =>
                {
                    AssertNoNacks(wire);
                    var dump = await proxy.GetConfigDumpAsync(token);
                    return IsActive(dump, snapshot);
                }, $"active clusters, routes and listeners for {version}");

                await scenario.ExpectTrafficAsync(proxy, FirstHttpPort, firstBackend + ":" + RequestPath, path: RequestPath);
                await scenario.ExpectTrafficAsync(proxy, SecondHttpPort, secondBackend + ":" + RequestPath, path: RequestPath);
                await scenario.ExpectTrafficAsync(proxy, TcpPort, firstBackend + ":" + RequestPath, path: RequestPath);
                AssertNoNacks(wire);
            }
        }, ads: false, nodeId: "upstream-split-delta");
    }

    private static bool IsActive(EnvoyConfigDump dump, Snapshot snapshot)
    {
        var clusters = AdminEntries(dump, "ClustersConfigDump", "dynamic_active_clusters")
            .Select(entry => entry.GetProperty("cluster").GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        var routes = AdminEntries(dump, "RoutesConfigDump", "dynamic_route_configs")
            .Select(entry => entry.GetProperty("route_config").GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        // Envoy can retain the initial version_info during an in-place listener update.
        // Read the routing target configured on each active filter chain.
        var listeners = AdminEntries(dump, "ListenersConfigDump", "dynamic_listeners")
            .Where(entry => entry.TryGetProperty("active_state", out _))
            .ToDictionary(entry => entry.GetProperty("name").GetString()!,
                entry => entry.GetProperty("active_state").GetProperty("listener"), StringComparer.Ordinal);

        return clusters.SetEquals(snapshot.GetResources(ResourceTypeUrls.Cluster)!.Keys)
            && routes.IsSupersetOf(snapshot.GetResources(ResourceTypeUrls.Route)!.Keys)
            && snapshot.GetResources(ResourceTypeUrls.Listener)!.All(pair =>
                listeners.TryGetValue(pair.Key, out var listener) && HasActiveTarget(listener, (Listener)pair.Value!));
    }

    private static bool HasActiveTarget(JsonElement listener, Listener expected)
    {
        var filter = Assert.Single(Assert.Single(expected.FilterChains).Filters).TypedConfig;
        var actual = listener.GetProperty("filter_chains")[0].GetProperty("filters")[0].GetProperty("typed_config");
        if (actual.GetProperty("@type").GetString() != filter.TypeUrl)
        {
            return false;
        }
        return filter.Is(HttpConnectionManager.Descriptor)
            ? actual.GetProperty("rds").GetProperty("route_config_name").GetString() == filter.Unpack<HttpConnectionManager>().Rds.RouteConfigName
            : actual.GetProperty("cluster").GetString() == filter.Unpack<TcpProxy>().Cluster;
    }

    private static void AssertNoNacks(StreamObservations<DeltaDiscoveryRequest, DeltaDiscoveryResponse> wire)
    {
        foreach (var (stream, request) in wire.Requests)
        {
            Assert.True(request.ErrorDetail is null,
                $"Unexpected Delta NACK on stream {stream}, {request.TypeUrl}, nonce {request.ResponseNonce}: {request.ErrorDetail}");
        }
    }

    private void WriteWireDiagnostics(StreamObservations<DeltaDiscoveryRequest, DeltaDiscoveryResponse> wire)
    {
        foreach (var (stream, request) in wire.Requests)
        {
            output.WriteLine($"Stream {stream} request {request.TypeUrl} nonce={request.ResponseNonce} " +
                $"subscribe=[{string.Join(", ", request.ResourceNamesSubscribe)}] " +
                $"unsubscribe=[{string.Join(", ", request.ResourceNamesUnsubscribe)}] error={request.ErrorDetail}");
        }
        foreach (var (stream, response) in wire.Responses)
        {
            output.WriteLine($"Stream {stream} response {response.TypeUrl} version={response.SystemVersionInfo} nonce={response.Nonce} " +
                $"resources=[{string.Join(", ", response.Resources.Select(resource => resource.Name))}] " +
                $"removed=[{string.Join(", ", response.RemovedResources)}]");
        }
    }
}

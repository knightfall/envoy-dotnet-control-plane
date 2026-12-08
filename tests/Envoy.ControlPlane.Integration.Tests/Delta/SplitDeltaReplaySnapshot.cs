using System.Net;
using System.Text.Json;
using Envoy.Config.Cluster.V3;
using Envoy.Config.Endpoint.V3;
using Envoy.Config.Listener.V3;
using Envoy.Config.Route.V3;
using Envoy.ControlPlane.Integration.Tests.Harness;
using Envoy.ControlPlane.Resources;
using Google.Protobuf;
using Xunit;

namespace Envoy.ControlPlane.Integration.Tests.Delta;

internal sealed record SplitDeltaReplaySnapshot(string Version, Dictionary<string, Dictionary<string, byte[]>> Resources)
{
    internal const int FirstHttpPort = 9000;
    internal const int SecondHttpPort = 9001;
    internal const int TcpPort = 9002;

    internal static IReadOnlyList<SplitDeltaReplaySnapshot> Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "split-delta-replay.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var revisions = document.RootElement.GetProperty("snapshots")
            .Deserialize<SplitDeltaReplaySnapshot[]>(JsonSerializerOptions.Web);
        Assert.NotNull(revisions);
        Assert.Equal(["v1", "v2", "v3"], revisions.Select(revision => revision.Version));
        return revisions;
    }

    internal Snapshot Bind(IPAddress firstBackend, IPAddress secondBackend)
    {
        Assert.Equal(4, Resources.Count);
        var clusters = Read(ResourceTypeUrls.Cluster, 2, Cluster.Parser, cluster => cluster.Name);
        var endpoints = Read(ResourceTypeUrls.Endpoint, 2, ClusterLoadAssignment.Parser, endpoint => endpoint.ClusterName);
        var listeners = Read(ResourceTypeUrls.Listener, 3, Listener.Parser, listener => listener.Name);
        var routes = Read(ResourceTypeUrls.Route, 2, RouteConfiguration.Parser, route => route.Name);
        Assert.Equal(clusters.Select(cluster => cluster.Name), endpoints.Select(endpoint => endpoint.ClusterName));
        Assert.Equal([(uint)FirstHttpPort, (uint)SecondHttpPort, (uint)TcpPort],
            listeners.Select(listener => listener.Address.SocketAddress.PortValue));

        BindEndpoint(endpoints[0], firstBackend);
        BindEndpoint(endpoints[1], secondBackend);
        foreach (var listener in listeners)
        {
            Assert.Equal("127.0.0.1", listener.Address.SocketAddress.Address);
            listener.Address.SocketAddress.Address = "0.0.0.0";
        }

        var snapshot = new Snapshot(Version, new Dictionary<string, IEnumerable<IMessage?>>
        {
            [ResourceTypeUrls.Cluster] = clusters,
            [ResourceTypeUrls.Endpoint] = endpoints,
            [ResourceTypeUrls.Listener] = listeners,
            [ResourceTypeUrls.Route] = routes,
        });
        snapshot.EnsureConsistent();
        return snapshot;
    }

    private List<T> Read<T>(string typeUrl, int count, MessageParser<T> parser, Func<T, string> nameOf) where T : IMessage<T>
    {
        Assert.True(Resources.TryGetValue(typeUrl, out var entries) && entries.Count == count,
            $"{Version}: expected {count} resources for {typeUrl}.");
        var messages = new List<T>(count);
        foreach (var (name, payload) in entries.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            T resource;
            try
            {
                resource = parser.ParseFrom(payload);
            }
            catch (InvalidProtocolBufferException error)
            {
                throw new InvalidDataException($"{Version}: invalid protobuf for {typeUrl} {name}.", error);
            }
            Assert.Equal(name, nameOf(resource));
            messages.Add(resource);
        }
        return messages;
    }

    private static void BindEndpoint(ClusterLoadAssignment endpoint, IPAddress backend)
    {
        var socket = Assert.Single(Assert.Single(endpoint.Endpoints).LbEndpoints).Endpoint.Address.SocketAddress;
        Assert.Equal("127.0.0.1", socket.Address);
        Assert.Equal((uint)EnvoyBackendContainer.Port, socket.PortValue);
        socket.Address = backend.ToString();
    }
}

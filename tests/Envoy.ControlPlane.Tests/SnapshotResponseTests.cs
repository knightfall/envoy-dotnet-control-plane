using Envoy.Config.Listener.V3;
using Envoy.Config.Route.V3;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.ControlPlane.Tests.Support;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Xunit;
using static Envoy.ControlPlane.Tests.Support.SnapshotCacheFixtures;
using DiscoveryResource = Envoy.Service.Discovery.V3.Resource;

namespace Envoy.ControlPlane.Tests;

public sealed class SnapshotResponseTests
{
    [Fact]
    public async Task Materialization_IsLazyAndCachedWithRequestAndVersionRetained()
    {
        var cache = new SnapshotCache();
        var message = new CountingResource("listener");
        var request = Request(ResourceTypeUrls.Listener);
        using var watch = cache.CreateWatch(request, Subscription(wildcard: true));
        await cache.SetSnapshotAsync("node", ResourceFixtures.Snapshot("opaque", (ResourceTypeUrls.Listener, [message])));
        var response = await watch.Completion;
        Assert.Equal(0, message.Writes);
        Assert.Same(request, response.Request);
        var discovery = response.GetDiscoveryResponse();
        Assert.Equal(1, message.Writes);
        Assert.Equal("opaque", discovery.VersionInfo);
        Assert.Equal(ResourceTypeUrls.Listener, discovery.TypeUrl);
        Assert.Equal("", discovery.Nonce);
        var payload = Assert.Single(discovery.Resources);
        Assert.Equal(ResourceTypeUrls.Listener, payload.TypeUrl);
        Assert.Equal("listener", StringValue.Parser.ParseFrom(payload.Value).Value);
        Assert.Same(discovery, response.GetDiscoveryResponse());
        Assert.Equal(1, message.Writes);
    }

    [Fact]
    public async Task SnapshotWatches_ShareOnlySelectedPayloadBytesAcrossResponses()
    {
        var cache = new SnapshotCache();
        var observed = new ObservedResource(new RouteConfiguration { Name = "chosen" }, static () => { });
        var unrequested = new ThrowingResource(new InvalidOperationException("unrequested resource"));
        var snapshot = ResourceFixtures.Snapshot("v1", (ResourceTypeUrls.Route, [observed, unrequested]));
        await cache.SetSnapshotAsync("first", snapshot);
        await cache.SetSnapshotAsync("second", snapshot);
        using var first = cache.CreateWatch(Request(ResourceTypeUrls.Route, nodeId: "first"), Subscription(["chosen"]));
        using var second = cache.CreateWatch(Request(ResourceTypeUrls.Route, nodeId: "second"), Subscription(["chosen"]));
        var firstResponse = await first.Completion;
        var secondResponse = await second.Completion;
        Assert.Equal(0, observed.Attempts);

        var token = TestContext.Current.CancellationToken;
        var responses = await Task.WhenAll(Task.Run(firstResponse.GetDiscoveryResponse, token),
            Task.Run(secondResponse.GetDiscoveryResponse, token));

        var firstPayload = Assert.Single(responses[0].Resources);
        var secondPayload = Assert.Single(responses[1].Resources);
        Assert.NotSame(responses[0], responses[1]);
        Assert.NotSame(firstPayload, secondPayload);
        Assert.Same(firstPayload.Value, secondPayload.Value);
        Assert.Equal("chosen", secondPayload.Unpack<RouteConfiguration>().Name);
        Assert.Equal(1, observed.Attempts);
        Assert.Equal(0, unrequested.Attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullSelectionAndSparseSelection_ShareSerializationInEitherOrder(bool fullFirst)
    {
        var first = new ObservedResource(new RouteConfiguration { Name = "first" }, static () => { });
        var last = new ObservedResource(new RouteConfiguration { Name = "last" }, static () => { });
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("node", ResourceFixtures.Snapshot("v1", (ResourceTypeUrls.Route, [first, last])));
        using var full = cache.CreateWatch(Request(ResourceTypeUrls.Route), new SotwSubscription(["first", "last"]));
        using var sparse = cache.CreateWatch(Request(ResourceTypeUrls.Route), new SotwSubscription(["last"]));
        var fullResponse = await full.Completion;
        var sparseResponse = await sparse.Completion;
        Assert.Equal(0, first.Attempts);
        Assert.Equal(0, last.Attempts);

        (fullFirst ? fullResponse : sparseResponse).GetDiscoveryResponse();
        Assert.Equal(fullFirst ? 1 : 0, first.Attempts);
        Assert.Equal(1, last.Attempts);
        var selected = Assert.Single(sparseResponse.GetDiscoveryResponse().Resources);
        var shared = fullResponse.GetDiscoveryResponse().Resources[1];
        Assert.Same(shared.Value, selected.Value);
        Assert.NotSame(shared, selected);
        Assert.Equal(1, first.Attempts);
        Assert.Equal(1, last.Attempts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(30)]
    public async Task NormalResponse_PreservesTtlPresenceAndUnknownPayloadFields(int? ttlSeconds)
    {
        var original = new Listener { Name = "listener" };
        byte[] wire = [.. original.ToByteArray(), 0xa0, 0x1f, 0x07];
        var message = Listener.Parser.ParseFrom(wire);
        var snapshot = new Snapshot("v1", new Dictionary<string, IEnumerable<ResourceEntry>>
        {
            [ResourceTypeUrls.Listener] = [new(message, ttlSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null)],
        });
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("node", snapshot);
        using var watch = cache.CreateWatch(Request(ResourceTypeUrls.Listener), Subscription(wildcard: true));
        var response = await watch.Completion;
        var payload = Assert.Single(response.GetDiscoveryResponse().Resources);
        if (ttlSeconds is { } expected)
        {
            var wrapper = payload.Unpack<DiscoveryResource>();
            Assert.Equal("listener", wrapper.Name);
            Assert.Equal(TimeSpan.FromSeconds(expected), wrapper.Ttl.ToTimeSpan());
            Assert.NotNull(wrapper.Resource_);
            payload = wrapper.Resource_;
        }
        Assert.Equal(ResourceTypeUrls.Listener, payload.TypeUrl);
        Assert.Equal(wire, payload.Value.ToByteArray());
        Assert.Equal("v1", response.ReturnedResources["listener"]);
    }

    [Fact]
    public async Task ReplacementPublication_DoesNotChangePreviouslyDeliveredResources()
    {
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("node", ResourceFixtures.Snapshot("v1", (ResourceTypeUrls.Listener, [new Listener { Name = "listener", StatPrefix = "old" }])));
        using var first = cache.CreateWatch(Request(ResourceTypeUrls.Listener), Subscription(wildcard: true));
        var retained = await first.Completion;
        await cache.SetSnapshotAsync("node", ResourceFixtures.Snapshot("v2", (ResourceTypeUrls.Listener, [new Listener { Name = "listener", StatPrefix = "new" }])));
        using var second = cache.CreateWatch(Request(ResourceTypeUrls.Listener), Subscription(wildcard: true));
        var replacement = await second.Completion;
        Assert.Equal("old", Assert.Single(retained.GetDiscoveryResponse().Resources).Unpack<Listener>().StatPrefix);
        Assert.Equal("new", Assert.Single(replacement.GetDiscoveryResponse().Resources).Unpack<Listener>().StatPrefix);
        Assert.Equal("v1", retained.ResponseVersion);
        Assert.Equal("v2", replacement.ResponseVersion);
    }

    [Fact]
    public async Task SerializationFailure_StaysLazyAndVisibleAfterWatchDelivery()
    {
        var failure = new InvalidOperationException("cannot serialize resource");
        var resource = new ThrowingResource(failure);
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("node", ResourceFixtures.Snapshot("v1", (ResourceTypeUrls.Listener, [resource])));
        using var watch = cache.CreateWatch(Request(ResourceTypeUrls.Listener), Subscription(wildcard: true));
        var response = await watch.Completion;
        Assert.Equal(0, resource.Attempts);
        Assert.Equal(0, cache.GetStatusInfo("node")!.NumWatches);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(response.GetDiscoveryResponse));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(response.GetDiscoveryResponse));
        Assert.Equal(1, resource.Attempts);
        Assert.Equal("v1", response.ResponseVersion);

        using var retryWatch = cache.CreateWatch(Request(ResourceTypeUrls.Listener), Subscription(wildcard: true));
        var retry = await retryWatch.Completion;
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(retry.GetDiscoveryResponse));
        Assert.Equal(2, resource.Attempts);
    }

}

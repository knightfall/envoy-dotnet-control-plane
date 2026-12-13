using Envoy.Config.Route.V3;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.ControlPlane.Tests.Support;
using Google.Protobuf;
using Xunit;
using static Envoy.ControlPlane.Tests.Support.StreamFixtures;

namespace Envoy.ControlPlane.Tests;

public sealed class LinearCacheFanoutTests
{
    private const string Type = ResourceTypeUrls.Route;

    [Fact]
    public async Task WildcardPublication_SharesOnlyReadOnlyVersionsWithinEachMode()
    {
        var cache = new LinearCache(Type);
        using var first = cache.CreateWatch(SnapshotCacheFixtures.Request(Type, "0"), new SotwSubscription());
        using var second = cache.CreateWatch(SnapshotCacheFixtures.Request(Type, "0"), new SotwSubscription());
        using var delta = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type, "one"), new DeltaSubscription());
        using var other = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type, "two"), new DeltaSubscription());
        Assert.Equal(4, cache.NumWildcardWatches);
        await cache.UpdateResourceAsync("a", new RouteConfiguration { Name = "a" }, TestContext.Current.CancellationToken);
        var sotwResponses = await Wait(Task.WhenAll(first.Completion, second.Completion));
        var deltaResponses = await Wait(Task.WhenAll(delta.Completion, other.Completion));
        Assert.Equal(0, cache.NumCacheWatches);
        var counters = sotwResponses[0].ReturnedResources;
        var hashes = deltaResponses[0].ReturnedResources;
        Assert.Same(counters, sotwResponses[1].ReturnedResources);
        Assert.Same(hashes, deltaResponses[1].ReturnedResources);
        Assert.Equal("1", counters["a"]);
        Assert.NotEqual(counters["a"], hashes["a"]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)hashes).Remove("a"));
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)counters).Remove("a"));
        Assert.Equal("one", deltaResponses[0].Request.ResponseNonce);
        Assert.Equal("two", deltaResponses[1].Request.ResponseNonce);

        await cache.DeleteResourceAsync("a", TestContext.Current.CancellationToken);
        sotwResponses[0].GetDiscoveryResponse().Resources.Clear();
        deltaResponses[0].GetDeltaDiscoveryResponse().Resources.Clear();
        Assert.Equal("a", Assert.Single(sotwResponses[1].GetDiscoveryResponse().Resources).Unpack<RouteConfiguration>().Name);
        Assert.Equal("a", Assert.Single(deltaResponses[1].GetDeltaDiscoveryResponse().Resources).Name);
    }

    [Fact]
    public async Task IdenticalPayload_AdvancesSotwWhileDeltaWaitsForNewBytes()
    {
        var cache = Routes();
        using var initial = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type), new DeltaSubscription());
        var known = (await Wait(initial.Completion)).ReturnedResources;
        var subscription = new SotwSubscription();
        subscription.SetReturnedResources(new Dictionary<string, string> { ["a"] = "0", ["b"] = "0" });
        using var sotw = cache.CreateWatch(SnapshotCacheFixtures.Request(Type, "0"), subscription);
        using var delta = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type, "ack"), new DeltaSubscription(initialResourceVersions: known));
        using var peer = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type, "peer"), new DeltaSubscription(initialResourceVersions: known));
        await cache.UpdateResourceAsync("a", new RouteConfiguration { Name = "a" }, TestContext.Current.CancellationToken);
        Assert.Equal("1", (await Wait(sotw.Completion)).ReturnedResources["a"]);
        Assert.False(delta.Completion.IsCompleted);
        Assert.False(peer.Completion.IsCompleted);
        Assert.Equal(2, cache.NumWildcardWatches);
        await cache.UpdateResourceAsync("b", new RouteConfiguration { Name = "updated" }, TestContext.Current.CancellationToken);
        var response = await Wait(delta.Completion);
        Assert.Same(response.ReturnedResources, (await Wait(peer.Completion)).ReturnedResources);
        Assert.Equal("b", Assert.Single(response.GetDeltaDiscoveryResponse().Resources).Name);
        Assert.Equal(known["a"], response.ReturnedResources["a"]);
    }

    [Fact]
    public async Task DeltaReconnect_PreservesClientRemovalOrder()
    {
        var cache = Routes();
        using var initial = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type), new DeltaSubscription());
        var known = (await Wait(initial.Completion)).ReturnedResources;
        var reversed = known.Reverse().ToDictionary(StringComparer.Ordinal);
        using var first = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type, "one"), new DeltaSubscription(initialResourceVersions: known));
        using var second = cache.CreateDeltaWatch(DeltaStreamFixtures.Request(Type, "two"), new DeltaSubscription(initialResourceVersions: reversed));
        await cache.SetResourcesAsync(new Dictionary<string, IMessage?>(), TestContext.Current.CancellationToken);
        Assert.Equal(["a", "b"], (await Wait(first.Completion)).GetDeltaDiscoveryResponse().RemovedResources);
        Assert.Equal(["b", "a"], (await Wait(second.Completion)).GetDeltaDiscoveryResponse().RemovedResources);
    }

    [Fact]
    public async Task CanceledPublication_LeavesOlderWildcardWithDifferentChanges()
    {
        var cache = new LinearCache(Type);
        using var older = cache.CreateWatch(SnapshotCacheFixtures.Request(Type, "0"), new SotwSubscription());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.UpdateResourceAsync("a", new RouteConfiguration { Name = "a" }, cancellation.Token));
        Assert.False(older.Completion.IsCompleted);
        var subscription = new SotwSubscription();
        subscription.SetReturnedResources(new Dictionary<string, string> { ["a"] = "1" });
        using var newer = cache.CreateWatch(SnapshotCacheFixtures.Request(Type, "1"), subscription);
        await cache.UpdateResourceAsync("b", new RouteConfiguration { Name = "b" }, TestContext.Current.CancellationToken);
        var before = (await Wait(older.Completion)).GetDiscoveryResponse();
        var after = (await Wait(newer.Completion)).GetDiscoveryResponse();
        Assert.Equal(["a", "b"], before.Resources.Select(resource => resource.Unpack<RouteConfiguration>().Name));
        Assert.Equal("b", Assert.Single(after.Resources).Unpack<RouteConfiguration>().Name);
    }

    [Fact]
    public async Task DeltaStreams_SeparateWildcardResetsFromSharedInitialVersions()
    {
        var cache = Routes();
        await using var first = new DeltaHarness();
        await using var second = new DeltaHarness();
        var one = await Start(first);
        var two = await Start(second);
        var shared = one.Subscription.ReturnedResources;
        Assert.Same(shared, two.Subscription.ReturnedResources);
        Assert.Equal(2, cache.NumCacheWatches);
        first.Input.Push(DeltaStreamFixtures.Request(Type, removals: ["a"]));
        _ = await first.NextWatch();
        var reset = await first.NextResponse();
        Assert.Equal("a", Assert.Single(reset.Resources).Name);
        Assert.Same(shared, two.Subscription.ReturnedResources);
        Assert.Equal(shared["a"], reset.Resources[0].Version);
        Assert.False(second.Sent.Reader.TryRead(out _));
        await first.Finish();
        await second.Finish();

        async Task<DeltaRegistration> Start(DeltaHarness stream)
        {
            stream.Watcher.Create = cache.CreateDeltaWatch;
            stream.Start("");
            stream.Input.Push(DeltaStreamFixtures.Request(Type, additions: ["*", "a"]));
            _ = await stream.NextWatch();
            var response = await stream.NextResponse();
            stream.Input.Push(DeltaStreamFixtures.Request(Type, response.Nonce));
            return await stream.NextWatch();
        }
    }

    [Fact]
    public async Task SotwStreams_NarrowingAndNewPublicationsDoNotMutateSharedVersions()
    {
        var cache = Routes();
        using var original = cache.CreateWatch(SnapshotCacheFixtures.Request(Type), new SotwSubscription());
        var known = (await Wait(original.Completion)).ReturnedResources;
        await using var stream = new StreamHarness();
        stream.Start("", cache);
        stream.Input.Push(StreamFixtures.Request(Type));
        var initial = await stream.NextResponse();
        initial.Resources.Clear();
        var narrowed = StreamFixtures.Request(Type, initial.Nonce, "a");
        narrowed.VersionInfo = initial.VersionInfo;
        stream.Input.Push(narrowed);
        await cache.UpdateResourceAsync("a", new RouteConfiguration { Name = "new" }, TestContext.Current.CancellationToken);
        var next = await stream.NextResponse();
        Assert.Equal("new", Assert.Single(next.Resources).Unpack<RouteConfiguration>().Name);
        Assert.Equal(["a", "b"], known.Keys);
        Assert.Equal("0", known["a"]);
        using var fresh = cache.CreateWatch(SnapshotCacheFixtures.Request(Type), new SotwSubscription());
        var latest = await Wait(fresh.Completion);
        Assert.Equal("1", latest.ReturnedResources["a"]);
        Assert.Equal(2, latest.GetDiscoveryResponse().Resources.Count);
        await stream.Finish();
    }

    private static LinearCache Routes() => new(Type, new Dictionary<string, IMessage?>
    {
        ["a"] = new RouteConfiguration { Name = "a" },
        ["b"] = new RouteConfiguration { Name = "b" },
    });
}

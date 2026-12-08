using Envoy.Config.Core.V3;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.ControlPlane.Tests.Support;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Xunit;
using static Envoy.ControlPlane.Tests.Support.StreamFixtures;

namespace Envoy.ControlPlane.Tests;

public sealed class SotwResponseTests
{
    [Fact]
    public async Task ImmediateResponse_UpdatesMetadataBeforeCallbackAndRetainsAssignedNonce()
    {
        await using var stream = new StreamHarness();
        var origin = new object();
        using var publication = new CancellationTokenSource();
        TestSotwResponse? response = null;
        stream.Watcher.Create = (request, _, responses) =>
        {
            var watch = new StreamWatch(responses);
            response = Response(request, names: ["a"], context: new ResponseContext(publication.Token, origin));
            watch.Respond(response);
            return watch;
        };
        stream.Callbacks.Response = (context, _, _, outgoing, token) =>
        {
            Assert.Same(origin, context.State);
            Assert.Equal(publication.Token, context.CancellationToken);
            Assert.True(token.CanBeCanceled);
            Assert.Equal("v1", stream.Watcher.Registrations.Last().Subscription.ReturnedResources["a"]);
            Assert.Equal("1", outgoing.Nonce);
            outgoing.Nonce = "callback-nonce";
            return ValueTask.CompletedTask;
        };
        stream.Start();
        stream.Input.Push(Request(names: ["a"]));
        var first = await stream.NextWatch();
        Assert.Equal("callback-nonce", (await stream.NextResponse()).Nonce);
        stream.Watcher.Create = null;
        stream.Input.Push(Request(nonce: "1", names: ["a"]));
        await stream.NextWatch();
        Assert.Equal(1, first.Watch.Disposals);
        Assert.Equal(1, response!.Materializations);
        await stream.Finish();
        Assert.Equal(2, stream.Watcher.Registrations.Count);
        Assert.False(stream.Sent.Reader.TryRead(out _));
    }

    [Fact]
    public async Task UnsubscribedResponse_IsConsumedWithoutMaterializingOrSending()
    {
        await using var stream = new StreamHarness();
        stream.Start(typeUrl: "");
        stream.Input.Push(Request(names: ["wanted"]));
        var watch = await stream.NextWatch();
        var inspected = Signal();
        var response = Response(watch.Request, names: ["unwanted"]);
        watch.Watch.Respond(new InspectedResponse(response, inspected));
        await Wait(inspected.Task);
        stream.Input.Push(Request(type: "barrier"));
        await stream.NextWatch();
        Assert.Equal(0, response.Materializations);
        Assert.Empty(watch.Subscription.ReturnedResources);
        Assert.False(stream.Sent.Reader.TryRead(out _));
        await stream.Finish();
    }

    [Fact]
    public async Task SharedResponse_ClonesEnvelopeAndPreservesPayloadAndUnknownFieldsAcrossStreams()
    {
        var body = Envoy.Service.Discovery.V3.DiscoveryResponse.Parser.ParseFrom([0x98, 0x06, 0x07]);
        body.VersionInfo = "shared";
        body.Resources.Add(new Any { TypeUrl = "type/payload", Value = ByteString.CopyFromUtf8("stable") });
        await using var first = new StreamHarness();
        await using var second = new StreamHarness();
        first.Callbacks.Response = (_, _, _, outgoing, _) =>
        {
            outgoing.Resources[0].TypeUrl = "callback/first";
            outgoing.ControlPlane = new Envoy.Config.Core.V3.ControlPlane { Identifier = "first" };
            return ValueTask.CompletedTask;
        };
        first.Start();
        second.Start();
        first.Input.Push(Request());
        var watchA = await first.NextWatch();
        watchA.Watch.Respond(Response(watchA.Request, body: body));
        var outgoingA = await first.NextResponse();
        second.Input.Push(Request());
        var watchB = await second.NextWatch();
        watchB.Watch.Respond(Response(watchB.Request, body: body));
        var outgoingB = await second.NextResponse();
        Assert.Equal("callback/first", outgoingA.Resources[0].TypeUrl);
        Assert.Equal("type/payload", outgoingB.Resources[0].TypeUrl);
        Assert.Null(outgoingB.ControlPlane);
        Assert.Equal("", body.Nonce);
        Assert.Equal("1", outgoingA.Nonce);
        Assert.Equal("1", outgoingB.Nonce);
        Assert.Same(body.Resources[0].Value, outgoingB.Resources[0].Value);
        outgoingB.Nonce = "";
        Assert.Equal(body.ToByteArray(), outgoingB.ToByteArray());
        await first.Finish();
        await second.Finish();
    }

    [Fact]
    public async Task SnapshotResponseMetadata_RemainsStableAfterStreamNarrowsItsSubscription()
    {
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("client", ResourceFixtures.Snapshot("v1",
            (ResourceTypeUrls.Cluster, [ResourceFixtures.EdsCluster("a"), ResourceFixtures.EdsCluster("b")])));
        await using var stream = new StreamHarness();
        stream.Start(ResourceTypeUrls.Cluster);
        var request = Request(type: "", names: ["a", "b"]);
        request.Node = new Node { Id = "client" };
        stream.Input.Push(request);
        var firstWatch = await stream.NextWatch();
        using var snapshotWatch = cache.CreateWatch(firstWatch.Request, firstWatch.Subscription);
        var response = await snapshotWatch.Completion;
        firstWatch.Watch.Respond(response);
        var delivered = await stream.NextResponse();
        Assert.Same(response.ReturnedResources, firstWatch.Subscription.ReturnedResources);

        stream.Input.Push(Request(type: "", nonce: delivered.Nonce, names: ["b"]));
        var replacement = await stream.NextWatch();
        Assert.Equal("b", Assert.Single(replacement.Subscription.ReturnedResources).Key);
        Assert.Equal("v1", response.ReturnedResources["a"]);
        Assert.Equal("v1", response.ReturnedResources["b"]);
        await stream.Finish();
    }

    [Fact]
    public async Task ExactSnapshotUpdates_PreserveRequestOrderWhenCollectionOrderOrMembershipChanges()
    {
        var cache = new SnapshotCache();
        await using var stream = new StreamHarness();
        stream.Start(ResourceTypeUrls.Cluster, cache);
        string[] subscribed = ["b", "a"];
        string previousNonce = "";
        string previousVersion = "";
        await VerifyUpdate("v1", ["b", "a"], ["b", "a"]);
        await VerifyUpdate("v2", ["b", "a"], ["b", "a"]);
        await VerifyUpdate("v3", ["a", "b"], ["b", "a"]);
        await VerifyUpdate("v4", ["a", "c"], ["a"]);
        await stream.Finish();

        async Task VerifyUpdate(string version, string[] published, string[] expected)
        {
            var resources = published.Select(name => ResourceFixtures.EdsCluster(name)).ToArray();
            await cache.SetSnapshotAsync("client", ResourceFixtures.Snapshot(version, (ResourceTypeUrls.Cluster, resources)));
            var request = Request("", previousNonce, subscribed);
            request.Node = new Node { Id = "client" };
            request.VersionInfo = previousVersion;
            stream.Input.Push(request);
            var response = await stream.NextResponse();
            Assert.Equal(version, response.VersionInfo);
            Assert.Equal(expected, response.Resources.Select(payload => payload.Unpack<Envoy.Config.Cluster.V3.Cluster>().Name));
            previousNonce = response.Nonce;
            previousVersion = version;
        }
    }

    [Fact]
    public async Task ExactSharedResponse_IsRejectedAfterSubscriptionChanges()
    {
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("client", ResourceFixtures.Snapshot("v1",
            (ResourceTypeUrls.Cluster, [ResourceFixtures.EdsCluster("a"), ResourceFixtures.EdsCluster("b")])));
        var request = Request(ResourceTypeUrls.Cluster, names: ["a", "b"]);
        request.Node = new Node { Id = "client" };
        var subscription = new SotwSubscription(["a", "b"]);
        using var watch = cache.CreateWatch(request, subscription);
        var response = await Wait(watch.Completion);
        Assert.Equal(["a", "b"], response.ReturnedResources.Keys);
        Assert.True(subscription.MatchesResponse(response));

        subscription.SetResourceSubscription(new[] { "a", "c" });
        Assert.False(subscription.MatchesResponse(response));
    }

    [Fact]
    public async Task ReplacementWatch_DiscardsQueuedResponseBeforeReusingItsChannel()
    {
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("client", Clusters("v1"));
        await using var stream = new StreamHarness();
        var replacing = Signal();
        var resume = Signal();
        stream.Callbacks.Request = async (_, request, token) =>
        {
            if (request.ResourceNames.Contains("b"))
            {
                replacing.SetResult();
                await resume.Task.WaitAsync(token);
            }
        };
        stream.Start(ResourceTypeUrls.Cluster, cache);
        var first = Request(type: "", names: ["a"]);
        first.Node = new Node { Id = "client" };
        stream.Input.Push(first);
        var initial = await stream.NextResponse();
        var ack = Request(type: "", nonce: initial.Nonce, names: ["a"]);
        ack.VersionInfo = "v1";
        stream.Input.Push(ack);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (cache.GetStatusInfo("client")!.NumWatches == 0)
        {
            await Task.Delay(1, timeout.Token);
        }
        var change = Request(type: "", names: ["b"]);
        change.VersionInfo = "v1";
        stream.Input.Push(change);
        try
        {
            await replacing.Task.WaitAsync(timeout.Token);
            await cache.SetSnapshotAsync("client", Clusters("v2"));
        }
        finally
        {
            resume.SetResult();
        }

        var replacement = await stream.NextResponse();
        Assert.Equal("v2", replacement.VersionInfo);
        Assert.Equal("b", Assert.Single(replacement.Resources).Unpack<Envoy.Config.Cluster.V3.Cluster>().Name);
        await stream.Finish();
        Assert.False(stream.Sent.Reader.TryRead(out _));

        static Snapshot Clusters(string version) => ResourceFixtures.Snapshot(version,
            (ResourceTypeUrls.Cluster, [ResourceFixtures.EdsCluster("a"), ResourceFixtures.EdsCluster("b")]));
    }

    [Fact]
    public async Task Nack_RedeliversCurrentSnapshotWithoutRollbackAndCallbacksCanPublish()
    {
        var cache = new SnapshotCache();
        var snapshot = ResourceFixtures.Snapshot("v1", (ResourceTypeUrls.Cluster, [ResourceFixtures.EdsCluster("a")]));
        await cache.SetSnapshotAsync("client", snapshot);
        await using var stream = new StreamHarness();
        int nacks = 0;
        stream.Callbacks.Request = (_, request, _) =>
        {
            if (request.ErrorDetail is not null)
            {
                Assert.Equal("rejected", request.ErrorDetail.Message);
                nacks++;
            }
            return ValueTask.CompletedTask;
        };
        stream.Callbacks.Response = async (_, _, _, _, token) =>
            await Task.Run(async () => await cache.SetSnapshotAsync("client", snapshot), token);
        stream.Start(ResourceTypeUrls.Cluster, cache);
        var first = Request(type: "", names: ["a"]);
        first.Node = new Node { Id = "client" };
        stream.Input.Push(first);
        Assert.Equal("v1", (await stream.NextResponse()).VersionInfo);
        var nack = Request(type: "", nonce: "1", names: ["a"]);
        nack.ErrorDetail = new Google.Rpc.Status { Code = 3, Message = "rejected" };
        stream.Input.Push(nack);
        var repeated = await stream.NextResponse();
        Assert.Equal("v1", repeated.VersionInfo);
        Assert.Equal("2", repeated.Nonce);
        Assert.Same(snapshot, cache.GetSnapshot("client"));
        Assert.Equal(1, nacks);
        await stream.Finish();
        Assert.Equal(0, cache.GetStatusInfo("client")!.NumWatches);
    }

}

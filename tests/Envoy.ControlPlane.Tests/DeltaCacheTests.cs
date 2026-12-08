using System.Security.Cryptography;
using System.Threading.Channels;
using Envoy.Config.Core.V3;
using Envoy.Config.Route.V3;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.ControlPlane.Tests.Support;
using Envoy.Service.Discovery.V3;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using DiscoveryResource = Envoy.Service.Discovery.V3.Resource;
using Xunit;
using static Envoy.ControlPlane.Tests.Support.SnapshotCacheFixtures;

namespace Envoy.ControlPlane.Tests;

public sealed class DeltaCacheTests
{
    [Fact]
    public async Task SourceCacheCases_MatchDeclaredOutcomesAndExportActualObservations()
    {
        var inputs = DeltaCacheCorpus.Cases();
        Assert.Equal(14, inputs.Length);
        Assert.Equal(14, inputs.Select(input => input.Id).Distinct(StringComparer.Ordinal).Count());
        var results = new List<DeltaCacheResult>();
        foreach (var input in inputs)
        {
            var result = await DeltaCacheCorpus.EvaluateAsync(input);
            Assert.Equal(input.ExpectedReady, result.Observed.Response is not null);
            Assert.Equal(input.ExpectedReady ? 0 : 1, result.Observed.Watches);
            Assert.Equal(input.Before is not null || input.After is not null, result.Observed.VersionMapBuilt);
            if (result.Observed.Response is { } response)
            {
                Assert.Equal(input.ExpectedAdded, response.Resources.Select(resource => resource.Name));
                Assert.Equal(input.ExpectedRemoved, response.Removed);
                Assert.Equal(input.ExpectedVersion, response.Version);
                Assert.Equal(ResourceTypeUrls.Route, response.TypeUrl);
                Assert.All(response.Resources, resource => Assert.False(resource.HasTtl));
            }
            results.Add(result);
        }
        DeltaCacheCorpus.WriteResults(results.ToArray());
    }

    [Fact]
    public async Task InitialResponse_ConstructsHashesLazilyAndPreservesTheEnvelope()
    {
        var cache = new SnapshotCache();
        var snapshot = Routes("system/v1", new RouteConfiguration { Name = "a" });
        await cache.SetSnapshotAsync("node", snapshot);
        Assert.Null(snapshot.GetVersionMap(ResourceTypeUrls.Route));
        var request = DeltaRequest();
        using var watch = cache.CreateDeltaWatch(request, new DeltaSubscription(["a"]));
        var response = await watch.Completion;
        var envelope = response.GetDeltaDiscoveryResponse();
        var resource = Assert.Single(envelope.Resources);
        Assert.Same(request, response.Request);
        Assert.Equal("system/v1", response.ResponseVersion);
        Assert.Equal("system/v1", envelope.SystemVersionInfo);
        Assert.Equal(ResourceTypeUrls.Route, envelope.TypeUrl);
        Assert.Equal("a", resource.Name);
        Assert.Equal("a", resource.Resource_.Unpack<RouteConfiguration>().Name);
        // Independent wire bytes for RouteConfiguration { name: "a" }.
        string hash = Convert.ToHexStringLower(SHA256.HashData(new byte[] { 10, 1, 97 }));
        Assert.Equal(hash, resource.Version);
        Assert.Equal(hash, response.ReturnedResources["a"]);
        Assert.Equal(hash, snapshot.GetVersionMap(ResourceTypeUrls.Route)!["a"]);
        Assert.Empty(envelope.Nonce);
        Assert.Empty(envelope.RemovedResources);
        Assert.Equal(0, cache.GetStatusInfo("node")!.NumDeltaWatches);
        Assert.Same(envelope, response.GetDeltaDiscoveryResponse());
    }

    [Fact]
    public async Task UnchangedVersionsRemainPending_ChangedPayloadAndRemovalRespondWithoutTypeVersionChange()
    {
        var cache = new SnapshotCache();
        var initial = Routes("same", new RouteConfiguration { Name = "a" });
        initial.ConstructVersionMap();
        var known = initial.GetVersionMap(ResourceTypeUrls.Route)!;
        var subscription = new DeltaSubscription(["a"], initialResourceVersions: known);
        await cache.SetSnapshotAsync("node", initial);
        using var watch = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        Assert.False(watch.Completion.IsCompleted);
        await cache.SetSnapshotAsync("node", Routes("same", new RouteConfiguration { Name = "a", IgnorePortInHostMatching = true }));
        var changed = await watch.Completion;
        Assert.Equal("same", changed.ResponseVersion);
        var resource = Assert.Single(changed.GetDeltaDiscoveryResponse().Resources);
        Assert.NotEqual(known["a"], resource.Version);
        Assert.True(resource.Resource_.Unpack<RouteConfiguration>().IgnorePortInHostMatching);
        Assert.Equal(known["a"], subscription.ReturnedResources["a"]);
        subscription.SetReturnedResources(changed.ReturnedResources);
        using var removedWatch = cache.CreateDeltaWatch(DeltaRequest("next"), subscription);
        Assert.False(removedWatch.Completion.IsCompleted);
        await cache.SetSnapshotAsync("node", Routes("same"));
        var removed = await removedWatch.Completion;
        Assert.Equal("a", Assert.Single(removed.GetDeltaDiscoveryResponse().RemovedResources));
        Assert.Empty(removed.GetDeltaDiscoveryResponse().Resources);
        Assert.Empty(removed.ReturnedResources);
    }

    [Fact]
    public async Task NamedSelection_PreservesResponseAndRemovalOrderWhenSnapshotOrderDiffers()
    {
        var cache = new SnapshotCache();
        var snapshot = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" });
        await cache.SetSnapshotAsync("node", snapshot);
        var subscription = new DeltaSubscription(["b", "a"]);

        using var firstWatch = cache.CreateDeltaWatch(DeltaRequest(), subscription);
        var first = await firstWatch.Completion;
        Assert.Equal(["b", "a"], first.GetDeltaDiscoveryResponse().Resources.Select(resource => resource.Name));
        subscription.SetReturnedResources(first.ReturnedResources);

        using var removalWatch = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        Assert.False(removalWatch.Completion.IsCompleted);
        await cache.SetSnapshotAsync("node", Routes("v2"));
        var removed = await removalWatch.Completion;
        Assert.Equal(["b", "a"], removed.GetDeltaDiscoveryResponse().RemovedResources);
        Assert.Empty(removed.ReturnedResources);
    }

    [Fact]
    public async Task NamedSelection_ReusesCompleteVersionMapsAcrossClients()
    {
        var cache = new SnapshotCache();
        var firstSnapshot = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" });
        await cache.SetSnapshotAsync("node", firstSnapshot);
        var subscription = new DeltaSubscription(["a", "b"]);
        using var initial = cache.CreateDeltaWatch(DeltaRequest(), subscription);
        var first = await initial.Completion;
        Assert.Same(firstSnapshot.GetVersionMap(ResourceTypeUrls.Route), first.ReturnedResources);

        await cache.SetSnapshotAsync("peer", firstSnapshot);
        var peerRequest = DeltaRequest();
        peerRequest.Node.Id = "peer";
        using var peerWatch = cache.CreateDeltaWatch(peerRequest, new DeltaSubscription(["a", "b"]));
        Assert.Same(first.ReturnedResources, (await peerWatch.Completion).ReturnedResources);
        subscription.SetReturnedResources(first.ReturnedResources);

        using var update = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        var secondSnapshot = Routes("v2", new RouteConfiguration { Name = "a", IgnorePortInHostMatching = true },
            new RouteConfiguration { Name = "b" });
        await cache.SetSnapshotAsync("node", secondSnapshot);
        var second = await update.Completion;
        Assert.Same(secondSnapshot.GetVersionMap(ResourceTypeUrls.Route), second.ReturnedResources);
        Assert.Equal("a", Assert.Single(second.GetDeltaDiscoveryResponse().Resources).Name);
        Assert.NotEqual(first.ReturnedResources["a"], second.ReturnedResources["a"]);
        Assert.Equal(first.ReturnedResources["b"], second.ReturnedResources["b"]);
    }

    [Fact]
    public async Task SharedSnapshotDiff_PreservesNamedWireOrderAndExplicitResends()
    {
        var cache = new SnapshotCache();
        var firstSnapshot = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" });
        await cache.SetSnapshotAsync("node", firstSnapshot);
        await cache.SetSnapshotAsync("peer", firstSnapshot);
        await using var full = new DeltaHarness();
        await using var reversed = new DeltaHarness();
        full.Start(ResourceTypeUrls.Route, cache: cache);
        reversed.Start(ResourceTypeUrls.Route, cache: cache);
        full.Input.Push(CreateRequest("node", ["a", "b"]));
        reversed.Input.Push(CreateRequest("peer", ["b", "a"]));
        var first = await full.NextResponse();
        var peerFirst = await reversed.NextResponse();
        Assert.Equal(["a", "b"], first.Resources.Select(resource => resource.Name));
        Assert.Equal(["b", "a"], peerFirst.Resources.Select(resource => resource.Name));

        full.Input.Push(CreateRequest("node", ["b"], first.Nonce));
        var unchangedResend = await full.NextResponse();
        Assert.Equal("v1", unchangedResend.SystemVersionInfo);
        Assert.Equal("b", Assert.Single(unchangedResend.Resources).Name);

        full.Input.Push(CreateRequest("node", [], unchangedResend.Nonce));
        reversed.Input.Push(CreateRequest("peer", [], peerFirst.Nonce));
        var second = Routes("v2", new RouteConfiguration { Name = "b", IgnorePortInHostMatching = true },
            new RouteConfiguration { Name = "a", IgnorePortInHostMatching = true });
        await cache.SetSnapshotAsync("node", second);
        await cache.SetSnapshotAsync("peer", second);
        var fullUpdate = await full.NextResponse();
        var peerUpdate = await reversed.NextResponse();
        Assert.Equal("v2", fullUpdate.SystemVersionInfo);
        Assert.Equal("v2", peerUpdate.SystemVersionInfo);
        Assert.Equal(["a", "b"], fullUpdate.Resources.Select(resource => resource.Name));
        Assert.Equal(["b", "a"], peerUpdate.Resources.Select(resource => resource.Name));

        full.Input.Push(CreateRequest("node", ["b"], fullUpdate.Nonce));
        Assert.Equal("b", Assert.Single((await full.NextResponse()).Resources).Name);
        await full.Finish();
        await reversed.Finish();

        static DeltaDiscoveryRequest CreateRequest(string nodeId, string[] names, string nonce = "")
        {
            var request = DeltaRequest(nonce);
            request.Node.Id = nodeId;
            request.ResourceNamesSubscribe.Add(names);
            return request;
        }
    }

    [Fact]
    public async Task NamedReconnect_SharesVersionsWithoutReplacingThePublicSubscriptionOrReorderingItsKeys()
    {
        var cache = new SnapshotCache();
        var first = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" });
        first.ConstructVersionMap();
        var initial = first.GetVersionMap(ResourceTypeUrls.Route)!;
        var subscription = new DeltaSubscription(["a", "b"],
            initialResourceVersions: new Dictionary<string, string> { ["b"] = initial["b"], ["a"] = initial["a"] });
        var before = subscription.ReturnedResources;
        await cache.SetSnapshotAsync("node", first);
        using var watch = cache.CreateDeltaWatch(DeltaRequest(), subscription);
        Assert.False(watch.Completion.IsCompleted);
        Assert.Same(before, subscription.ReturnedResources);

        var next = Routes("v2", new RouteConfiguration { Name = "a", IgnorePortInHostMatching = true },
            new RouteConfiguration { Name = "b" });
        await cache.SetSnapshotAsync("node", next);
        var update = await watch.Completion;
        Assert.Equal("a", Assert.Single(update.GetDeltaDiscoveryResponse().Resources).Name);
        Assert.Equal(["b", "a"], update.ReturnedResources.Keys);
        Assert.Same(next.GetVersionMap(ResourceTypeUrls.Route)!["b"], update.ReturnedResources["b"]);
        Assert.Same(before, subscription.ReturnedResources);
    }

    [Fact]
    public async Task NamedReconnect_UsesSubscriptionOrderForUpdatesAndInitialMapOrderForRemovals()
    {
        var cache = new SnapshotCache();
        var first = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" },
            new RouteConfiguration { Name = "c" });
        await cache.SetSnapshotAsync("node", first);
        first.ConstructVersionMap();
        var versions = first.GetVersionMap(ResourceTypeUrls.Route)!;
        var reconnect = DeltaRequest();
        reconnect.ResourceNamesSubscribe.Add(new[] { "a", "b", "c" });
        foreach (string name in new[] { "c", "a", "b" })
        {
            reconnect.InitialResourceVersions.Add(name, versions[name]);
        }
        await using var stream = new DeltaHarness();
        stream.Input.Push(reconnect);
        stream.Start(ResourceTypeUrls.Route, cache: cache);
        Assert.Equal(1, cache.GetStatusInfo("node")!.NumDeltaWatches);
        Assert.False(stream.Sent.Reader.TryPeek(out _));

        await cache.SetSnapshotAsync("node", Routes("v2", new RouteConfiguration { Name = "a", IgnorePortInHostMatching = true },
            new RouteConfiguration { Name = "b", IgnorePortInHostMatching = true }, new RouteConfiguration { Name = "c" }));
        var update = await stream.NextResponse();
        Assert.Equal(["a", "b"], update.Resources.Select(resource => resource.Name));

        stream.Input.Push(DeltaRequest(update.Nonce));
        await cache.SetSnapshotAsync("node", Routes("v3"));
        var removal = await stream.NextResponse();
        Assert.Equal(["c", "a", "b"], removal.RemovedResources);
        await stream.Finish();
    }

    [Fact]
    public async Task NamedReconnect_KeepsRemovalOrderWhenWildcardResetsReuseRemovedEntries()
    {
        var cache = new SnapshotCache();
        var first = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" });
        await cache.SetSnapshotAsync("node", first);
        first.ConstructVersionMap();
        var versions = first.GetVersionMap(ResourceTypeUrls.Route)!;
        var reconnect = DeltaRequest();
        reconnect.ResourceNamesSubscribe.Add(new[] { "a", "b" });
        reconnect.InitialResourceVersions.Add("obsolete1", "v0");
        reconnect.InitialResourceVersions.Add("b", versions["b"]);
        reconnect.InitialResourceVersions.Add("obsolete2", "v0");
        reconnect.InitialResourceVersions.Add("a", versions["a"]);
        reconnect.ResourceNamesUnsubscribe.Add(new[] { "obsolete1", "obsolete2" });
        await using var stream = new DeltaHarness();
        stream.Input.Push(reconnect);
        stream.Start(ResourceTypeUrls.Route, cache: cache);
        Assert.Equal(1, cache.GetStatusInfo("node")!.NumDeltaWatches);

        var wildcard = DeltaRequest();
        wildcard.ResourceNamesSubscribe.Add(new[] { "*", "missing1", "missing2" });
        wildcard.ResourceNamesUnsubscribe.Add(new[] { "missing1", "missing2" });
        stream.Input.Push(wildcard);
        var response = await stream.NextResponse();
        Assert.Equal(["missing2", "missing1"], response.RemovedResources);
        await stream.Finish();
    }

    [Fact]
    public async Task NamedSelection_ExplicitSubsetRetainsOnlySelectedVersions()
    {
        var cache = new SnapshotCache();
        var snapshot = Routes("v1", new RouteConfiguration { Name = "a" }, new RouteConfiguration { Name = "b" });
        snapshot.ConstructVersionMap();
        var initial = snapshot.GetVersionMap(ResourceTypeUrls.Route)!;
        await cache.SetSnapshotAsync("node", snapshot);
        var subscription = new DeltaSubscription(["b"], initialResourceVersions: initial);

        using var watch = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        var response = await watch.Completion;
        Assert.Empty(response.GetDeltaDiscoveryResponse().Resources);
        Assert.Equal("a", Assert.Single(response.GetDeltaDiscoveryResponse().RemovedResources));
        var retained = Assert.Single(response.ReturnedResources);
        Assert.Equal("b", retained.Key);
        Assert.Equal(initial["b"], retained.Value);
    }

    [Fact]
    public async Task NamedSelection_NormalizesCustomReturnedNamesBeforeComparing()
    {
        var cache = new SnapshotCache();
        var snapshot = Routes("v1", new RouteConfiguration { Name = "a" });
        snapshot.ConstructVersionMap();
        string version = snapshot.GetVersionMap(ResourceTypeUrls.Route)!["a"];
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["A"] = version };
        await cache.SetSnapshotAsync("node", snapshot);
        using var watch = cache.CreateDeltaWatch(DeltaRequest("accepted"), Subscription(["a"], returned: known));
        Assert.True(watch.Completion.IsCompletedSuccessfully);
        var response = await watch.Completion;
        var wire = response.GetDeltaDiscoveryResponse();
        Assert.Equal("a", Assert.Single(wire.Resources).Name);
        Assert.Equal("A", Assert.Single(wire.RemovedResources));
        Assert.Equal("a", Assert.Single(response.ReturnedResources).Key);
        Assert.Equal("A", Assert.Single(known).Key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("accepted")]
    public async Task EmptyWildcardResponse_IsOnlyForcedDuringCreationWithAnEmptyNonce(string nonce)
    {
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("node", Routes("v1"));
        using var watch = cache.CreateDeltaWatch(DeltaRequest(nonce), new DeltaSubscription());
        if (nonce.Length == 0)
        {
            var response = await watch.Completion;
            Assert.Equal("v1", response.ResponseVersion);
            Assert.Empty(response.GetDeltaDiscoveryResponse().Resources);
            Assert.Empty(response.GetDeltaDiscoveryResponse().RemovedResources);
            Assert.Empty(response.ReturnedResources);
        }
        else
        {
            Assert.False(watch.Completion.IsCompleted);
            await cache.SetSnapshotAsync("node", Routes("v2"));
            Assert.False(watch.Completion.IsCompleted);
            await cache.SetSnapshotAsync("node", Routes("v3", new RouteConfiguration { Name = "a" }));
            Assert.Equal("a", Assert.Single((await watch.Completion).GetDeltaDiscoveryResponse().Resources).Name);
        }
    }

    [Fact]
    public async Task DelayedEmptyWildcardPublication_DoesNotForceAnEmptyReply()
    {
        var cache = new SnapshotCache();
        using var watch = cache.CreateDeltaWatch(DeltaRequest(), new DeltaSubscription());
        await cache.SetSnapshotAsync("node", Routes("v1"));
        Assert.False(watch.Completion.IsCompleted);
        Assert.Equal(1, cache.GetStatusInfo("node")!.NumDeltaWatches);
    }

    [Fact]
    public async Task PrefixOnlySelection_PreservesThePinnedSnapshotCacheLimitation()
    {
        var cache = new SnapshotCache(ads: true);
        var snapshot = Routes("v1", new RouteConfiguration { Name = "collection/a" });
        await cache.SetSnapshotAsync("node", snapshot);
        var subscription = new DeltaSubscription(["collection/*"], allowLegacyWildcard: false);
        using var pending = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        Assert.False(pending.Completion.IsCompleted);
        pending.Dispose();
        subscription.SetReturnedResources(snapshot.GetVersionMap(ResourceTypeUrls.Route)!);
        using var removal = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        var response = await removal.Completion;
        Assert.Equal("collection/a", Assert.Single(response.GetDeltaDiscoveryResponse().RemovedResources));
        Assert.Empty(response.GetDeltaDiscoveryResponse().Resources);
        Assert.Empty(response.ReturnedResources);
        Assert.Contains("collection/", subscription.SubscribedPrefixes);
    }

    [Fact]
    public async Task WildcardExplicitNameRemoval_ResendsAnUnchangedResource()
    {
        var cache = new SnapshotCache();
        var snapshot = Routes("v1", new RouteConfiguration { Name = "a" });
        snapshot.ConstructVersionMap();
        await cache.SetSnapshotAsync("node", snapshot);
        var subscription = new DeltaSubscription(["*", "a"], initialResourceVersions: snapshot.GetVersionMap(ResourceTypeUrls.Route));
        subscription.UpdateResourceSubscriptions([], ["a"]);
        using var watch = cache.CreateDeltaWatch(DeltaRequest("accepted"), subscription);
        var response = await watch.Completion;
        Assert.Equal("a", Assert.Single(response.GetDeltaDiscoveryResponse().Resources).Name);
        Assert.Equal(snapshot.GetVersionMap(ResourceTypeUrls.Route)!["a"], response.ReturnedResources["a"]);
        Assert.Empty(response.GetDeltaDiscoveryResponse().RemovedResources);
        Assert.Equal("", subscription.ReturnedResources["a"]);
    }

    [Fact]
    public async Task RawDeltaEnvelope_OmitsTtlAtThePinnedBaseline()
    {
        var cache = new SnapshotCache();
        var snapshot = new Snapshot("v1", new Dictionary<string, IEnumerable<ResourceEntry>>
        {
            [ResourceTypeUrls.Route] = [new(new RouteConfiguration { Name = "a" }, TimeSpan.FromSeconds(30))],
        });
        await cache.SetSnapshotAsync("node", snapshot);
        using var watch = cache.CreateDeltaWatch(DeltaRequest(), new DeltaSubscription(["a"]));
        var resource = Assert.Single((await watch.Completion).GetDeltaDiscoveryResponse().Resources);
        Assert.Null(resource.Ttl);
        Assert.Equal(ResourceTypeUrls.Route, resource.Resource_.TypeUrl);
        Assert.Equal("a", resource.Resource_.Unpack<RouteConfiguration>().Name);
    }

    [Fact]
    public async Task CustomSnapshot_ResponseMaterializationIsLazyAndCachesItsFailure()
    {
        var failure = new InvalidOperationException("cannot serialize");
        var resource = new ThrowingResource(failure);
        var cache = new SnapshotCache();
        await cache.SetSnapshotAsync("node", new SingleResourceSnapshot("application/custom", new ResourceEntry(resource)));
        using var watch = cache.CreateDeltaWatch(new DeltaDiscoveryRequest { Node = new Node { Id = "node" }, TypeUrl = "application/custom" },
            new DeltaSubscription(["broken"]));
        var response = await watch.Completion;
        Assert.Equal(0, resource.Attempts);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(response.GetDeltaDiscoveryResponse));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(response.GetDeltaDiscoveryResponse));
        Assert.Equal(1, resource.Attempts);
    }

    [Fact]
    public void DeltaStatus_SharesNodeIdentityButTracksItsOwnClockAndCount()
    {
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-10-26T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var cache = new SnapshotCache(nodeHasher: new FixedNodeHasher("partition"), timeProvider: clock);
        var request = DeltaRequest();
        using var delta = cache.CreateDeltaWatch(request, new DeltaSubscription());
        var status = cache.GetStatusInfo("partition")!;
        Assert.Same(request.Node, status.Node);
        Assert.Equal(clock.Current, status.LastDeltaWatchRequestTime);
        Assert.Equal(default, status.LastWatchRequestTime);
        Assert.Equal(1, status.NumDeltaWatches);
        clock.Current += TimeSpan.FromMinutes(1);
        using var sotw = cache.CreateWatch(Request(ResourceTypeUrls.Route, nodeId: "other"), Subscription());
        Assert.Same(request.Node, status.Node);
        Assert.Equal(clock.Current, status.LastWatchRequestTime);
        Assert.Equal(clock.Current - TimeSpan.FromMinutes(1), status.LastDeltaWatchRequestTime);
        Assert.Equal(1, status.NumWatches);
        delta.Dispose();
        Assert.Equal(0, status.NumDeltaWatches);
        Assert.Equal(1, status.NumWatches);
    }

    [Fact]
    public async Task BlockedPublicationCancellation_RetainsAnEligibleWatchAndAllowsRetry()
    {
        var cache = new SnapshotCache();
        var channel = Channel.CreateBounded<IDeltaResponse>(1);
        var sentinel = new PassthroughDeltaResponse(DeltaRequest(), new DeltaDiscoveryResponse(), new Dictionary<string, string>());
        Assert.True(channel.Writer.TryWrite(sentinel));
        await using var registration = (IAsyncDisposable)cache.CreateDeltaWatch(DeltaRequest(), new DeltaSubscription(["a"]), channel.Writer);
        using var cancellation = new CancellationTokenSource();
        var snapshot = Routes("v1", new RouteConfiguration { Name = "a" });
        Task publication = cache.SetSnapshotAsync("node", snapshot, new ResponseContext(cancellation.Token, "publisher"));
        Assert.False(publication.IsCompleted);
        Assert.Same(snapshot, cache.GetSnapshot("node"));
        Assert.Equal(1, cache.GetStatusInfo("node")!.NumDeltaWatches);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
        Assert.Same(sentinel, await channel.Reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, cache.GetStatusInfo("node")!.NumDeltaWatches);
        await cache.SetSnapshotAsync("node", snapshot, new ResponseContext(default, "retry"));
        var response = await channel.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("retry", response.Context.State);
        Assert.Equal("a", Assert.Single(response.GetDeltaDiscoveryResponse().Resources).Name);
        Assert.Equal(0, cache.GetStatusInfo("node")!.NumDeltaWatches);
        Assert.True(channel.Writer.TryWrite(sentinel));
    }

    [Fact]
    public void PassthroughEnvelope_PreservesCallerMetadataAndPayloadWithoutInterpretation()
    {
        var request = DeltaRequest();
        var envelope = new DeltaDiscoveryResponse { TypeUrl = "application/custom", SystemVersionInfo = "opaque", Nonce = "provided" };
        envelope.Resources.Add(new DiscoveryResource
        {
            Name = "custom", Resource_ = new Any { TypeUrl = "application/custom", Value = ByteString.CopyFromUtf8("opaque bytes") }, Version = "custom/version",
        });
        envelope.RemovedResources.Add("old");
        var returned = new Dictionary<string, string> { ["custom"] = "custom/version", ["unchanged"] = "retained" };
        var context = new ResponseContext(default, new object());
        var response = new PassthroughDeltaResponse(request, envelope, returned, context);
        Assert.Same(request, response.Request);
        Assert.Same(envelope, response.GetDeltaDiscoveryResponse());
        Assert.Same(returned, response.ReturnedResources);
        Assert.Equal("opaque", response.ResponseVersion);
        Assert.Equal("retained", response.ReturnedResources["unchanged"]);
        Assert.Equal(context, response.Context);
    }

    private static DeltaDiscoveryRequest DeltaRequest(string nonce = "") => new()
    {
        TypeUrl = ResourceTypeUrls.Route, Node = new Node { Id = "node" }, ResponseNonce = nonce,
    };

    private static Snapshot Routes(string version, params RouteConfiguration[] routes) =>
        new(version, new Dictionary<string, IEnumerable<IMessage?>> { [ResourceTypeUrls.Route] = routes });
}

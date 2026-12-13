using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Streams;
using Envoy.ControlPlane.Tests.Support;
using Envoy.Service.Discovery.V3;
using Xunit;

namespace Envoy.ControlPlane.Tests;

public sealed class AdsRequestBudgetTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveLimits_AreRejected(int limit)
    {
        var cache = new SnapshotCache();
        Assert.Throws<ArgumentOutOfRangeException>(() => new SotwServer(cache, options: new SotwOptions { MaxAdsRequestBytes = limit }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeltaServer(cache, options: new DeltaOptions { MaxAdsRequestBytes = limit }));
    }

    [Fact]
    public async Task DedicatedStreams_DoNotApplyAdsByteLimits()
    {
        var cache = new SnapshotCache();
        var sotw = new SotwServer(cache, options: new SotwOptions { MaxAdsRequestBytes = 1 });
        var delta = new DeltaServer(cache, options: new DeltaOptions { MaxAdsRequestBytes = 1 });
        await sotw.StreamAsync(new[] { new DiscoveryRequest() }.ToAsyncEnumerable(), (_, _) => default, "example/type");
        await delta.StreamAsync(new[] { new DeltaDiscoveryRequest() }.ToAsyncEnumerable(), (_, _) => default, "example/type");
        Assert.Empty(cache.GetStatusKeys());
    }

    [Fact]
    public async Task StaleSotwRequest_DoesNotReplaceThePreviousChargeAfterDelivery()
    {
        await using var stream = new StreamHarness();
        var observed = new List<string>();
        stream.Callbacks.Request = (_, request, _) =>
        {
            observed.Add(request.TypeUrl);
            return ValueTask.CompletedTask;
        };
        stream.Start("", options: new SotwOptions { MaxAdsRequestBytes = 20 });
        stream.Input.Push(StreamFixtures.Request("example/one"));
        var first = await stream.NextWatch();
        first.Watch.Respond(StreamFixtures.Response(first.Request));
        _ = await stream.NextResponse();
        stream.Input.Push(StreamFixtures.Request("example/one", "stale", "oversized-stale-request"));
        stream.Input.Push(StreamFixtures.Request("example/two"));
        var failure = await Assert.ThrowsAsync<SotwProtocolException>(() => StreamFixtures.Wait(stream.Running));
        Assert.Equal(SotwProtocolError.ResourceExhausted, failure.Error);
        Assert.Equal(["example/one", "example/one", "example/two"], observed);
        Assert.Single(stream.Watcher.Registrations);
        Assert.Equal(1, first.Watch.Disposals);
    }

    [Fact]
    public async Task DistinctTypeUrls_ExceedAggregateBudgetEvenWithoutResourceNames()
    {
        var cache = new SnapshotCache();
        string[] types = ["example/one", "example/two"];
        var sotw = new SotwServer(cache, options: new SotwOptions { MaxAdsRequestBytes = 20 });
        var delta = new DeltaServer(cache, options: new DeltaOptions { MaxAdsRequestBytes = 20 });
        var requests = types.Select(type => new DiscoveryRequest { TypeUrl = type }).ToAsyncEnumerable();
        var deltas = types.Select(type => new DeltaDiscoveryRequest { TypeUrl = type }).ToAsyncEnumerable();
        var first = await Assert.ThrowsAsync<SotwProtocolException>(() => sotw.StreamAsync(requests, (_, _) => default, ""));
        Assert.Equal(SotwProtocolError.ResourceExhausted, first.Error);
        Assert.Empty(cache.GetStatusKeys());
        var second = await Assert.ThrowsAsync<DeltaProtocolException>(() => delta.StreamAsync(deltas, (_, _) => default, ""));
        Assert.Equal(DeltaProtocolError.ResourceExhausted, second.Error);
        Assert.Empty(cache.GetStatusKeys());
    }
}

using System.Threading.Channels;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.Service.Discovery.V3;

namespace Envoy.ControlPlane.Cache;

public sealed partial class SnapshotCache
{
    /// <inheritdoc/>
    public IDisposable CreateDeltaWatch(DeltaDiscoveryRequest request, ISubscription subscription, ChannelWriter<IDeltaResponse> responses) =>
        CreateDeltaWatch(request, subscription, responses, streamWriter: false);

    internal IDisposable CreateDeltaWatch(DeltaDiscoveryRequest request, ISubscription subscription,
        ChannelWriter<IDeltaResponse> responses, bool streamWriter)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(responses);
        string nodeId = nodeHasher.Hash(request.Node);
        IDeltaResponse? immediateResponse = null;
        NodeState node;
        StatusInfo? observedStatus = null;
        bool usesExtension = subscription is not DeltaSubscription || !ReferenceEquals(timeProvider, TimeProvider.System);
        while (true)
        {
            Snapshot toPrepare;
            node = nodes.GetOrAdd(nodeId, static id => new NodeState(id));
            using (EnterSelection(node, usesExtension))
            {
                if (node.Retired)
                {
                    continue;
                }

                var info = node.Status;
                if (info is null || !ReferenceEquals(info, observedStatus))
                {
                    var requestTime = timeProvider.GetUtcNow();
                    if (node.Retired)
                    {
                        continue;
                    }
                    info = node.Status ?? CreateStatus(node, request.Node);
                    info.LastDeltaWatch = requestTime;
                    observedStatus = info;
                }

                var snapshot = node.Snapshot;
                if (snapshot is Snapshot builtIn && !builtIn.HasDeltaResources)
                {
                    toPrepare = builtIn;
                }
                else
                {
                    if (snapshot is not null)
                    {
                        snapshot.ConstructVersionMap();
                        bool replyIfEmpty = subscription.IsWildcard && request.ResponseNonce.Length == 0;
                        immediateResponse = DeltaResponseSelection.Create(snapshot, request, subscription, replyIfEmpty, default, streamOwned: streamWriter);
                    }
                    if (immediateResponse is null)
                    {
                        long watchId = ++node.NextWatchId;
                        var registration = new DeltaWatchRegistration(this, node, watchId, responses, streamWriter);
                        (info.DeltaWatches ??= []).Add(watchId, new PendingDeltaWatch(request, subscription, registration));
                        if (subscription is not DeltaSubscription)
                        {
                            info.ExtensionWatches++;
                        }
                        return registration;
                    }
                    break;
                }
            }
            // The node's snapshot can change during serialization. Recheck it before selecting or registering.
            toPrepare.ConstructVersionMap();
        }
        var immediate = new ResponseWatchRegistration<IDeltaResponse>(node.Gate, responses, null, streamWriter);
        _ = immediate.DeliverAsync(immediateResponse, default);
        return immediate;
    }

    private void SelectDeltaDeliveries(IResourceSnapshot snapshot, StatusInfo info, ResponseContext context, ref SelectedDeliveries deliveries)
    {
        if (info.DeltaWatches is not { Count: > 0 } watches)
        {
            return;
        }
        snapshot.ConstructVersionMap();
        if (watches.Count == 1)
        {
            foreach (var entry in watches)
            {
                SelectDeltaDelivery(snapshot, entry.Value, context, ref deliveries);
                return;
            }
        }
        IEnumerable<PendingDeltaWatch> pending = watches.Values;
        if (ads)
        {
            pending = pending.OrderBy(watch => ResourceCatalog.GetResponseType(watch.Request.TypeUrl));
        }
        foreach (var watch in pending.ToArray())
        {
            SelectDeltaDelivery(snapshot, watch, context, ref deliveries);
        }
    }

    private static void SelectDeltaDelivery(IResourceSnapshot snapshot, PendingDeltaWatch watch, ResponseContext context, ref SelectedDeliveries deliveries)
    {
        if (DeltaResponseSelection.Create(snapshot, watch.Request, watch.Subscription, replyIfEmpty: false, context) is { } response)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            deliveries.Add(new SelectedDelivery(response, null, watch.Registration));
        }
    }

    private void RemoveDeltaWatch(NodeState node, long watchId)
    {
        if (node.Status is { DeltaWatches: { } watches } info && watches.Remove(watchId, out var watch))
        {
            if (watch.Subscription is not DeltaSubscription)
            {
                info.ExtensionWatches--;
            }
            RemoveIdleStatus(node, info);
        }
    }

    private sealed class DeltaWatchRegistration(SnapshotCache cache, NodeState node, long watchId, ChannelWriter<IDeltaResponse> responses, bool streamWriter)
        : ResponseWatchRegistration<IDeltaResponse>(node.Gate, responses, null, streamWriter)
    {
        protected override void Release() => cache.RemoveDeltaWatch(node, watchId);
    }

    private readonly record struct PendingDeltaWatch(DeltaDiscoveryRequest Request, ISubscription Subscription, DeltaWatchRegistration Registration);
}

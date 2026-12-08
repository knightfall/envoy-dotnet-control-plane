using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Envoy.Config.Core.V3;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.Service.Discovery.V3;

namespace Envoy.ControlPlane.Cache;

/// <summary>Stores stable snapshots and delivers one-shot SotW and Delta responses by node.</summary>
public sealed partial class SnapshotCache : IConfigWatcher, IConfigFetcher
{
    private readonly ConcurrentDictionary<string, NodeState> nodes = new(StringComparer.Ordinal);
    private readonly Lock extensionGate = new();
    private readonly Lock statusKeysGate = new();
    private readonly Dictionary<string, StatusInfo> statusIndex = new(StringComparer.Ordinal);
    private readonly bool ads;
    private readonly INodeHasher nodeHasher;
    private readonly TimeProvider timeProvider;

    /// <summary>Creates a cache with optional ADS readiness, node hashing and application clock.</summary>
    /// <param name="ads">Whether exact-name subscriptions must cover snapshot resources.</param>
    /// <param name="nodeHasher">The node-key mapper; the default uses node IDs.</param>
    /// <param name="timeProvider">The clock for status request times; the default uses system UTC time.</param>
    public SnapshotCache(bool ads = false, INodeHasher? nodeHasher = null, TimeProvider? timeProvider = null)
    {
        this.ads = ads;
        this.nodeHasher = nodeHasher ?? new IdNodeHasher();
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Publishes a stable snapshot and completes eligible watches without awaiting proxy ACK.</summary>
    /// <param name="nodeId">The cache key for the snapshot.</param>
    /// <param name="snapshot">The replacement snapshot, retained without validation or cloning.</param>
    /// <param name="context">The publication context forwarded to delivered responses.</param>
    /// <remarks>
    /// Publishes in sequence per node key. Cancellation of a queued publication prevents installation.
    /// Cancellation after it begins can leave its snapshot installed.
    /// </remarks>
    public async Task SetSnapshotAsync(string nodeId, IResourceSnapshot snapshot, ResponseContext context = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var node = await EnterPublicationAsync(nodeId, context.CancellationToken);
        try
        {
            var deliveries = new SelectedDeliveries();
            Exception? failure = null;
            try
            {
                InstallSnapshotAndSelectDeliveries(node, snapshot, context, ref deliveries);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failure = error;
            }
            await DeliverSelectedAsync(deliveries, context.CancellationToken, failure);
        }
        finally
        {
            ExitPublication(node);
        }
    }

    private static async Task DeliverSelectedAsync(SelectedDeliveries deliveries, CancellationToken cancellationToken, Exception? failure)
    {
        try
        {
            await deliveries.Start(cancellationToken);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failure ??= error;
        }
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private void InstallSnapshotAndSelectDeliveries(NodeState node, IResourceSnapshot snapshot, ResponseContext context,
        ref SelectedDeliveries deliveries)
    {
        using (EnterSelection(node, snapshot is not Snapshot))
        {
            if (snapshot is not Snapshot builtIn || builtIn.HasDeltaResources || node.Status is not { DeltaWatches.Count: > 0 })
            {
                InstallAndSelect(node, snapshot, context, ref deliveries);
                return;
            }
        }

        // Hold publication order while allowing cache readers and watch registrations during serialization.
        ExceptionDispatchInfo? preparationFailure = null;
        try
        {
            snapshot.ConstructVersionMap();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            preparationFailure = ExceptionDispatchInfo.Capture(error);
        }
        using (EnterSelection(node, snapshot is not Snapshot))
        {
            InstallAndSelect(node, snapshot, context, ref deliveries, preparationFailure);
        }
    }

    private void InstallAndSelect(NodeState node, IResourceSnapshot snapshot, ResponseContext context,
        ref SelectedDeliveries deliveries, ExceptionDispatchInfo? deltaFailure = null)
    {
        node.Snapshot = snapshot;
        var info = node.Status;
        if (info is not null)
        {
            SelectDeliveries(snapshot, info, context, ref deliveries);
        }
        // Preserve installation and any already selected SotW writes if Delta preparation fails.
        deltaFailure?.Throw();
        if (info is not null)
        {
            SelectDeltaDeliveries(snapshot, info, context, ref deliveries);
        }
    }

    private void SelectDeliveries(IResourceSnapshot snapshot, StatusInfo info, ResponseContext context, ref SelectedDeliveries deliveries)
    {
        if (info.Watches is not { Count: > 0 } watches)
        {
            return;
        }
        if (watches.Count == 1)
        {
            foreach (var entry in watches)
            {
                SelectDelivery(snapshot, entry.Value, context, ref deliveries);
                return;
            }
        }
        else
        {
            IEnumerable<PendingWatch> pending = watches.Values;
            if (ads)
            {
                pending = pending.OrderBy(watch => ResourceCatalog.GetResponseType(watch.Request.TypeUrl));
            }
            // Preserve selection order when the captured writes start outside the node lock.
            foreach (var watch in pending.ToArray())
            {
                SelectDelivery(snapshot, watch, context, ref deliveries);
            }
        }
    }

    private void SelectDelivery(IResourceSnapshot snapshot, PendingWatch watch, ResponseContext context, ref SelectedDeliveries deliveries)
    {
        if (snapshot.GetVersion(watch.Request.TypeUrl) != watch.Request.VersionInfo
            && SotwResponseSelection.Create(snapshot, watch.Request, watch.Subscription, ads, context).Response is { } response)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            deliveries.Add(new SelectedDelivery(response, watch.Registration, null));
        }
    }

    /// <summary>Returns the retained snapshot for a node.</summary>
    /// <param name="nodeId">The cache key.</param>
    /// <exception cref="KeyNotFoundException">The node has no published snapshot.</exception>
    public IResourceSnapshot GetSnapshot(string nodeId)
    {
        if (nodes.TryGetValue(nodeId, out var node))
        {
            lock (node.Gate)
            {
                if (node.Snapshot is { } snapshot)
                {
                    return snapshot;
                }
            }
        }
        throw new KeyNotFoundException("No snapshot found for node " + nodeId);
    }

    /// <summary>Removes a node's retained snapshot and indexed status.</summary>
    /// <param name="nodeId">The cache key.</param>
    /// <remarks>
    /// Use for cache cleanup after the node's streams and watches have closed.
    /// Existing watches stay open, but later publications cannot find those registrations.
    /// Clearing sends no deletion responses and leaves the proxy's accepted configuration in place.
    /// Use <see cref="SetSnapshotAsync"/> to publish a replacement for a connected proxy.
    /// </remarks>
    public void ClearSnapshot(string nodeId)
    {
        if (nodes.TryGetValue(nodeId, out var node))
        {
            lock (node.Gate)
            {
                node.Snapshot = null;
                ClearStatus(node);
                RemoveIdleNode(node);
            }
        }
    }

    /// <inheritdoc/>
    public IDisposable CreateWatch(DiscoveryRequest request, ISubscription subscription, ChannelWriter<ISotwResponse> responses) =>
        CreateWatch(request, subscription, responses, streamWriter: false);

    internal IDisposable CreateWatch(DiscoveryRequest request, ISubscription subscription, ChannelWriter<ISotwResponse> responses, bool streamWriter)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(responses);
        string nodeId = nodeHasher.Hash(request.Node);
        ISotwResponse immediateResponse;
        NodeState node;
        bool usesExtension = subscription is not SotwSubscription || !ReferenceEquals(timeProvider, TimeProvider.System);
        while (true)
        {
            node = nodes.GetOrAdd(nodeId, static id => new NodeState(id));
            using (EnterSelection(node, usesExtension))
            {
                if (node.Retired)
                {
                    continue;
                }
                var requestTime = timeProvider.GetUtcNow();
                if (node.Retired)
                {
                    continue;
                }
                var info = node.Status ?? CreateStatus(node, request.Node);
                info.LastWatch = requestTime;
                if (node.Snapshot is { } snapshot)
                {
                    var selection = SotwResponseSelection.Create(snapshot, request, subscription, ads, default);
                    if (selection.Untracked)
                    {
                        return new ResponseWatchRegistration<ISotwResponse>(node.Gate, responses, null, streamWriter);
                    }
                    if (selection.Response is { } response)
                    {
                        immediateResponse = response;
                        break;
                    }
                }
                long watchId = ++node.NextWatchId;
                var registration = new SotwWatchRegistration(this, node, watchId, responses, streamWriter);
                (info.Watches ??= []).Add(watchId, new PendingWatch(request, subscription, registration));
                if (subscription is not SotwSubscription)
                {
                    info.ExtensionWatches++;
                }
                return registration;
            }
        }
        var immediate = new ResponseWatchRegistration<ISotwResponse>(node.Gate, responses, null, streamWriter);
        _ = immediate.DeliverAsync(immediateResponse, default);
        return immediate;
    }

    /// <summary>Returns the live synchronized status view, or null when no status is indexed.</summary>
    /// <remarks>Without a published snapshot, status is indexed only while a watch is pending.</remarks>
    /// <param name="nodeId">The cache key.</param>
    public IStatusInfo? GetStatusInfo(string nodeId)
    {
        if (!nodes.TryGetValue(nodeId, out var node))
        {
            return null;
        }
        lock (node.Gate)
        {
            return node.Status;
        }
    }

    /// <summary>Returns current status keys; publication alone does not create status.</summary>
    public string[] GetStatusKeys()
    {
        lock (statusKeysGate)
        {
            return statusIndex.Keys.ToArray();
        }
    }

    private StatusInfo CreateStatus(NodeState node, Node? requestNode)
    {
        var info = new StatusInfo(node.Gate, requestNode);
        lock (statusKeysGate)
        {
            node.Status = info;
            statusIndex.Add(node.Id, info);
        }
        return info;
    }

    private void ClearStatus(NodeState node)
    {
        if (node.Status is not null)
        {
            lock (statusKeysGate)
            {
                node.Status = null;
                statusIndex.Remove(node.Id);
            }
        }
    }

    private void RemoveWatch(NodeState node, long watchId)
    {
        // IDs belong to the node and continue increasing when its status is cleared and replaced.
        if (node.Status is { Watches: { } watches } info && watches.Remove(watchId, out var watch))
        {
            if (watch.Subscription is not SotwSubscription)
            {
                info.ExtensionWatches--;
            }
            RemoveIdleStatus(node, info);
        }
    }

    private void RemoveIdleStatus(NodeState node, StatusInfo info)
    {
        if (node.Snapshot is null && info.Watches is not { Count: > 0 } && info.DeltaWatches is not { Count: > 0 })
        {
            ClearStatus(node);
            RemoveIdleNode(node);
        }
    }

    private void RemoveIdleNode(NodeState node)
    {
        if (!node.Retired && node.Snapshot is null && node.Status is null && node.PublicationUsers == 0)
        {
            node.Retired = true;
            nodes.TryRemove(new KeyValuePair<string, NodeState>(node.Id, node));
            node.Publication?.Dispose();
        }
    }

    private sealed class NodeState(string id)
    {
        internal string Id { get; } = id;
        internal Lock Gate { get; } = new();
        internal SemaphoreSlim? Publication { get; set; }
        internal int PublicationUsers { get; set; }
        internal bool Retired { get; set; }
        internal IResourceSnapshot? Snapshot { get; set; }
        internal StatusInfo? Status { get; set; }
        internal long NextWatchId { get; set; }
    }

    private sealed class SotwWatchRegistration(SnapshotCache cache, NodeState node, long watchId, ChannelWriter<ISotwResponse> responses, bool streamWriter)
        : ResponseWatchRegistration<ISotwResponse>(node.Gate, responses, null, streamWriter)
    {
        protected override void Release() => cache.RemoveWatch(node, watchId);
    }

    private readonly record struct PendingWatch(DiscoveryRequest Request, ISubscription Subscription, SotwWatchRegistration Registration);

    private sealed class StatusInfo(Lock gate, Node? node) : IStatusInfo
    {
        internal Dictionary<long, PendingWatch>? Watches { get; set; }
        internal Dictionary<long, PendingDeltaWatch>? DeltaWatches { get; set; }
        internal int ExtensionWatches { get; set; }
        internal DateTimeOffset LastWatch { get; set; }
        internal DateTimeOffset LastDeltaWatch { get; set; }
        public Node? Node
        {
            get
            {
                lock (gate)
                {
                    return node;
                }
            }
        }

        public int NumWatches
        {
            get
            {
                lock (gate)
                {
                    return Watches?.Count ?? 0;
                }
            }
        }

        public int NumDeltaWatches
        {
            get
            {
                lock (gate)
                {
                    return DeltaWatches?.Count ?? 0;
                }
            }
        }

        public DateTimeOffset LastDeltaWatchRequestTime
        {
            get
            {
                lock (gate)
                {
                    return LastDeltaWatch;
                }
            }
        }

        public DateTimeOffset LastWatchRequestTime
        {
            get
            {
                lock (gate)
                {
                    return LastWatch;
                }
            }
        }
    }
}

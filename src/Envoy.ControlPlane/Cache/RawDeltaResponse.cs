// Copyright 2018 Envoyproxy Authors. SPDX-License-Identifier: Apache-2.0
// Adapted for lazy .NET serialization from the pinned RawDeltaResponse behavior.
using Envoy.ControlPlane.Resources;
using Envoy.Service.Discovery.V3;
using Google.Protobuf.WellKnownTypes;
using DiscoveryResource = Envoy.Service.Discovery.V3.Resource;

namespace Envoy.ControlPlane.Cache;

internal sealed class RawDeltaResponse : IDeltaResponse
{
    private readonly IReadOnlyCollection<KeyValuePair<string, ResourceEntry>> resources;
    private readonly IReadOnlyList<string> removed;
    private readonly SnapshotDeltaResources? prepared;
    private Lazy<DeltaDiscoveryResponse>? materialized;

    internal RawDeltaResponse(DeltaDiscoveryRequest request, string version,
        IReadOnlyCollection<KeyValuePair<string, ResourceEntry>> resources, IReadOnlyList<string> removed,
        IReadOnlyDictionary<string, string> returned, ResponseContext context, SnapshotDeltaResources? prepared,
        bool orderedSnapshotVersions = false)
    {
        Request = request;
        ResponseVersion = version;
        ReturnedResources = returned;
        Context = context;
        this.resources = resources;
        this.removed = removed;
        this.prepared = prepared;
        OrderedSnapshotVersions = orderedSnapshotVersions;
    }

    public DeltaDiscoveryRequest Request { get; }
    public string ResponseVersion { get; }
    public IReadOnlyDictionary<string, string> ReturnedResources { get; }
    public ResponseContext Context { get; }
    internal bool OrderedSnapshotVersions { get; }
    public DeltaDiscoveryResponse GetDeltaDiscoveryResponse() =>
        (Volatile.Read(ref materialized) ?? LazyInitializer.EnsureInitialized(ref materialized,
            () => new Lazy<DeltaDiscoveryResponse>(BuildFreshResponse))).Value;

    internal DeltaDiscoveryResponse BuildFreshResponse()
    {
        var response = new DeltaDiscoveryResponse { TypeUrl = Request.TypeUrl, SystemVersionInfo = ResponseVersion };
        response.Resources.Capacity = resources.Count;
        foreach (var (name, entry) in resources)
        {
            var payload = prepared?.GetPayload(name) ?? ResourceSerialization.SerializeByteString(entry.Resource);
            response.Resources.Add(new DiscoveryResource
            {
                Name = name,
                Resource_ = new Any { TypeUrl = Request.TypeUrl, Value = payload },
                Version = prepared?.Versions[name] ?? ResourceSerialization.ComputeHash(payload.Span),
            });
        }
        response.RemovedResources.Add(removed);
        return response;
    }
}

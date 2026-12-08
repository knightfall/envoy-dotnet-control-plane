// Copyright 2018 Envoyproxy Authors. SPDX-License-Identifier: Apache-2.0
// Adapted for lazy .NET TTL response materialization from the pinned cache behavior.
using Envoy.ControlPlane.Resources;
using Envoy.Service.Discovery.V3;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using DiscoveryResource = Envoy.Service.Discovery.V3.Resource;

namespace Envoy.ControlPlane.Cache;

internal sealed class RawSotwResponse : ISotwResponse
{
    private readonly IReadOnlyList<ResourceEntry> resources;
    private readonly bool heartbeat;
    private readonly SnapshotSotwPayloads? payloads;
    private readonly ByteString?[]? indexedPayloads;
    private Lazy<DiscoveryResponse>? materialized;

    internal RawSotwResponse(DiscoveryRequest request, string version, IReadOnlyList<ResourceEntry> resources,
        IReadOnlyDictionary<string, string> returned, ResponseContext context, bool heartbeat = false,
        SnapshotSotwPayloads? payloads = null, IReadOnlySet<string>? exactSubscription = null,
        ByteString?[]? indexedPayloads = null)
    {
        Request = request;
        ResponseVersion = version;
        ReturnedResources = returned;
        Context = context;
        this.resources = resources;
        this.heartbeat = heartbeat;
        this.payloads = payloads;
        this.indexedPayloads = indexedPayloads;
        ExactSubscription = exactSubscription;
    }

    public DiscoveryRequest Request { get; }
    public string ResponseVersion { get; }
    public IReadOnlyDictionary<string, string> ReturnedResources { get; }
    public ResponseContext Context { get; }
    internal IReadOnlySet<string>? ExactSubscription { get; }
    public DiscoveryResponse GetDiscoveryResponse() =>
        (Volatile.Read(ref materialized) ?? LazyInitializer.EnsureInitialized(ref materialized,
            () => new Lazy<DiscoveryResponse>(BuildFreshResponse))).Value;

    internal DiscoveryResponse BuildFreshResponse()
    {
        var response = new DiscoveryResponse { TypeUrl = Request.TypeUrl, VersionInfo = ResponseVersion };
        response.Resources.Capacity = resources.Count;
        for (int index = 0; index < resources.Count; index++)
        {
            var entry = resources[index];
            Any payload;
            if (entry.Ttl is { } ttl)
            {
                var wrapper = new DiscoveryResource
                {
                    Name = ResourceCatalog.GetName(entry.Resource),
                    Ttl = Duration.FromTimeSpan(ttl),
                    Resource_ = heartbeat ? null : BuildPayload(entry, index),
                };
                payload = new Any
                {
                    TypeUrl = ResourceTypeUrls.Prefix + DiscoveryResource.Descriptor.FullName,
                    Value = ResourceSerialization.SerializeByteString(wrapper),
                };
            }
            else
            {
                payload = BuildPayload(entry, index);
            }
            response.Resources.Add(payload);
        }
        return response;
    }

    private Any BuildPayload(ResourceEntry entry, int index)
    {
        ByteString? bytes = indexedPayloads is null ? null : Volatile.Read(ref indexedPayloads[index]);
        if (bytes is null)
        {
            // Sparse watches and Fetch share the same lazy serialization as a full selection.
            bytes = payloads?.Get(entry) ?? ResourceSerialization.SerializeByteString(entry.Resource);
            if (indexedPayloads is not null)
            {
                Volatile.Write(ref indexedPayloads[index], bytes);
            }
        }
        return new Any { TypeUrl = Request.TypeUrl, Value = bytes };
    }
}

// Copyright 2018 Envoyproxy Authors. SPDX-License-Identifier: Apache-2.0
// Adapted for lazy .NET TTL response materialization from the pinned cache behavior.
using Envoy.ControlPlane.Resources;
using Envoy.Service.Discovery.V3;
using Google.Protobuf.WellKnownTypes;
using DiscoveryResource = Envoy.Service.Discovery.V3.Resource;

namespace Envoy.ControlPlane.Cache;

internal sealed class RawSotwResponse : ISotwResponse
{
    private readonly Lazy<DiscoveryResponse> materialized;

    internal RawSotwResponse(DiscoveryRequest request, string version, IReadOnlyList<ResourceEntry> resources,
        IReadOnlyDictionary<string, string> returned, ResponseContext context, bool heartbeat = false,
        SnapshotSotwPayloads? payloads = null)
    {
        Request = request;
        ResponseVersion = version;
        ReturnedResources = returned;
        Context = context;
        materialized = new Lazy<DiscoveryResponse>(() => Build(resources, heartbeat, payloads));
    }

    public DiscoveryRequest Request { get; }
    public string ResponseVersion { get; }
    public IReadOnlyDictionary<string, string> ReturnedResources { get; }
    public ResponseContext Context { get; }
    public DiscoveryResponse GetDiscoveryResponse() => materialized.Value;

    private DiscoveryResponse Build(IReadOnlyList<ResourceEntry> resources, bool heartbeat, SnapshotSotwPayloads? payloads)
    {
        var response = new DiscoveryResponse { TypeUrl = Request.TypeUrl, VersionInfo = ResponseVersion };
        foreach (var entry in resources)
        {
            Any payload;
            if (entry.Ttl is { } ttl)
            {
                var wrapper = new DiscoveryResource
                {
                    Name = ResourceCatalog.GetName(entry.Resource),
                    Ttl = Duration.FromTimeSpan(ttl),
                    Resource_ = heartbeat ? null : BuildPayload(entry, payloads),
                };
                payload = new Any
                {
                    TypeUrl = ResourceTypeUrls.Prefix + DiscoveryResource.Descriptor.FullName,
                    Value = ResourceSerialization.SerializeByteString(wrapper),
                };
            }
            else
            {
                payload = BuildPayload(entry, payloads);
            }
            response.Resources.Add(payload);
        }
        return response;
    }

    private Any BuildPayload(ResourceEntry entry, SnapshotSotwPayloads? payloads) => new()
    {
        TypeUrl = Request.TypeUrl,
        Value = payloads?.Get(entry) ?? ResourceSerialization.SerializeByteString(entry.Resource),
    };
}

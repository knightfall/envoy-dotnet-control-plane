using System.Collections.Frozen;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.Service.Discovery.V3;

namespace Envoy.ControlPlane.Cache;

internal static class SotwResponseSelection
{
    internal static (ISotwResponse? Response, bool Untracked) Create(IResourceSnapshot snapshot, DiscoveryRequest request,
        ISubscription subscription, bool ads, ResponseContext context)
    {
        var resources = snapshot.GetResourcesAndTtl(request.TypeUrl) ?? FrozenDictionary<string, ResourceEntry>.Empty;
        var subscribed = subscription.SubscribedResources;
        var known = subscription.ReturnedResources;
        var builtIn = snapshot as Snapshot;
        if (builtIn?.GetCollection(request.TypeUrl) is { } collection && subscription is SotwSubscription sotw)
        {
            bool wildcardOnly = sotw.IsWildcard && subscribed.Count == 0;
            if (wildcardOnly || (!sotw.IsWildcard && sotw.SubscribedPrefixes.Count == 0 && subscribed.Count == resources.Count))
            {
                var shared = collection.GetSotwSelection();
                if (collection.Version == request.VersionInfo)
                {
                    if (ReferenceEquals(known, shared.Versions) && (wildcardOnly || sotw.ReturnedNamesValidated))
                    {
                        return (null, false);
                    }
                }
                // Exact selections follow request name order. Reuse the array only when that order agrees.
                else if (wildcardOnly || shared.MatchesNamesInOrder(subscribed))
                {
                    var payloads = builtIn.GetSotwPayloads();
                    return (new RawSotwResponse(request, collection.Version, shared.Entries, shared.Versions, context,
                        payloads: payloads, exactSubscription: wildcardOnly ? null : subscribed,
                        indexedPayloads: payloads.GetFullSelection(shared.Entries)), false);
                }
            }
        }

        if (ads && !subscription.IsWildcard)
        {
            foreach (string name in resources.Keys)
            {
                if (!subscribed.Contains(name))
                {
                    return (null, true);
                }
            }
        }

        string version = snapshot.GetVersion(request.TypeUrl);
        bool fullState = ResourceCatalog.RequiresFullStateInSotw(request.TypeUrl);
        HashSet<string>? changed = null;
        List<string>? deleted = null;
        if (version == request.VersionInfo)
        {
            if (subscription.IsWildcard)
            {
                foreach (string name in resources.Keys)
                {
                    if (!known.ContainsKey(name))
                    {
                        (changed ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
                    }
                }
            }
            foreach (string name in subscribed)
            {
                if (resources.ContainsKey(name) && !known.ContainsKey(name))
                {
                    (changed ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
                }
            }
            if (changed is null && !fullState)
            {
                return (null, false);
            }
            foreach (string name in known.Keys)
            {
                if (!resources.ContainsKey(name) || (!subscription.IsWildcard && !subscribed.Contains(name)))
                {
                    (deleted ??= []).Add(name);
                }
            }
            if (changed is null && deleted is null)
            {
                return (null, false);
            }
        }

        List<ResourceEntry> selected;
        Dictionary<string, string> returned;
        if (version != request.VersionInfo || fullState)
        {
            // Wildcard and ADS select the complete resource group. Exact non-ADS requests can be sparse.
            int capacity = subscription.IsWildcard || ads ? resources.Count : 0;
            selected = new List<ResourceEntry>(capacity);
            returned = new Dictionary<string, string>(capacity, StringComparer.Ordinal);
            if (subscription.IsWildcard)
            {
                foreach (var (name, entry) in resources)
                {
                    selected.Add(entry);
                    returned[name] = version;
                }
            }
            foreach (string name in subscribed)
            {
                if (resources.TryGetValue(name, out var entry))
                {
                    selected.Add(entry);
                    returned[name] = version;
                }
            }
        }
        else
        {
            selected = new List<ResourceEntry>(changed?.Count ?? 0);
            returned = new Dictionary<string, string>(known, StringComparer.Ordinal);
            if (changed is not null)
            {
                foreach (string name in changed)
                {
                    selected.Add(resources[name]);
                    returned[name] = version;
                }
            }
            if (deleted is not null)
            {
                foreach (string name in deleted)
                {
                    returned.Remove(name);
                }
            }
        }
        return (new RawSotwResponse(request, version, selected, new SnapshotResourceVersions(returned), context,
            payloads: builtIn?.GetSotwPayloads()), false);
    }
}

// Copyright 2018 Envoyproxy Authors. SPDX-License-Identifier: Apache-2.0
// Adapted from pinned SnapshotCache createDeltaResponse; prefix selection is intentionally absent.
using System.Runtime.CompilerServices;
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;
using Envoy.Service.Discovery.V3;

namespace Envoy.ControlPlane.Cache;

internal static class DeltaResponseSelection
{
    private static readonly ConditionalWeakTable<SnapshotDeltaResources, ConditionalWeakTable<SnapshotResourceVersions, SnapshotChanges>> snapshotChanges = new();

    internal static IDeltaResponse? Create(IResourceSnapshot snapshot, DeltaDiscoveryRequest request,
        ISubscription subscription, bool replyIfEmpty, ResponseContext context, bool streamOwned = false)
    {
        var resources = snapshot.GetResourcesAndTtl(request.TypeUrl);
        var prepared = (snapshot as Snapshot)?.GetDeltaResources(request.TypeUrl);
        var known = subscription.ReturnedResources;
        var resend = subscription.DeltaResourcesToResend;
        bool hasOrdinalNames = HasOrdinalNames(known);
        if (subscription.IsWildcard && prepared is not null && hasOrdinalNames)
        {
            var changes = known is SnapshotResourceVersions previous && previous.IsDeltaSnapshot && resend is null
                ? GetSnapshotChanges(prepared, resources, previous).Changes
                : SelectWildcard(resources, prepared.Versions, known, resend);
            return changes.IsEmpty && !replyIfEmpty ? null
                : new RawDeltaResponse(request, snapshot.GetVersion(request.TypeUrl), changes.Added, changes.Removed,
                    prepared.Versions, context, prepared);
        }

        if (!subscription.IsWildcard && prepared is not null && hasOrdinalNames && subscription is DeltaSubscription named)
        {
            if (resend is null && named.OrderedSnapshotVersions is { } previous)
            {
                var shared = GetSnapshotChanges(prepared, resources, previous);
                if (shared.SameNamesInOrder)
                {
                    return shared.Changes.IsEmpty && !replyIfEmpty ? null
                        : new RawDeltaResponse(request, snapshot.GetVersion(request.TypeUrl), shared.Changes.Added,
                            shared.Changes.Removed, WithPreviousOrder(prepared.Versions, known), context, prepared, orderedSnapshotVersions: true);
                }
            }

            var changes = SelectNamed(resources, prepared.Versions, known, named.SubscribedResources, resend, out int retainedCount);
            if (changes.IsEmpty && !replyIfEmpty)
            {
                // Only the session owns this subscription exclusively. Its reconnect request can
                // already describe the complete snapshot before any response is due.
                if (streamOwned && named.CanBorrowUnchangedVersions && retainedCount == known.Count && known.Count == prepared.Versions.Count)
                {
                    var unchanged = GetNamedVersions(prepared.Versions, known, changes, retainedCount);
                    named.BorrowSnapshotVersions(unchanged, GetOrderedSnapshot(named, prepared.Versions, unchanged));
                }
                return null;
            }
            var returnedVersions = GetNamedVersions(prepared.Versions, known, changes, retainedCount);
            bool ordered = GetOrderedSnapshot(named, prepared.Versions, returnedVersions) is not null;
            return new RawDeltaResponse(request, snapshot.GetVersion(request.TypeUrl), changes.Added, changes.Removed,
                returnedVersions, context, prepared, ordered);
        }

        var versions = prepared?.Versions ?? snapshot.GetVersionMap(request.TypeUrl);
        // Normalize custom maps before comparing names; the stream's ordinal state can be read directly.
        var returned = hasOrdinalNames ? null : new Dictionary<string, string>(known, StringComparer.Ordinal);
        Dictionary<string, ResourceEntry>? changed = null;
        if (subscription.IsWildcard && resources is not null)
        {
            foreach (var (name, entry) in resources)
            {
                AddIfChanged(name, entry);
            }
        }
        foreach (string name in subscription.SubscribedResources)
        {
            if (resources?.TryGetValue(name, out var entry) == true)
            {
                AddIfChanged(name, entry);
            }
        }
        List<string>? removed = null;
        foreach (string name in (returned ?? known).Keys)
        {
            bool exists = resources?.ContainsKey(name) == true;
            if (!exists || (!subscription.IsWildcard && !subscription.SubscribedResources.Contains(name)))
            {
                (removed ??= []).Add(name);
            }
        }
        if (changed is null && removed is null && !replyIfEmpty)
        {
            return null;
        }
        var responseVersions = returned ?? new Dictionary<string, string>(known, StringComparer.Ordinal);
        if (removed is not null)
        {
            foreach (string name in removed)
            {
                responseVersions.Remove(name);
            }
        }
        IReadOnlyCollection<KeyValuePair<string, ResourceEntry>>? selected = changed;
        return new RawDeltaResponse(request, snapshot.GetVersion(request.TypeUrl), selected ?? Changes.Empty.Added,
            removed ?? Changes.Empty.Removed, new SnapshotResourceVersions(responseVersions), context, prepared);

        void AddIfChanged(string name, ResourceEntry entry)
        {
            string version = versions?.GetValueOrDefault(name) ?? "";
            if ((returned ?? known).TryGetValue(name, out string? previous) && previous == version && resend?.Contains(name) != true)
            {
                return;
            }
            (changed ??= new Dictionary<string, ResourceEntry>(StringComparer.Ordinal))[name] = entry;
            (returned ??= new Dictionary<string, string>(known, StringComparer.Ordinal))[name] = version;
        }
    }

    private static bool HasOrdinalNames(IReadOnlyDictionary<string, string> known) =>
        known is SnapshotResourceVersions or OrderedDeltaVersions || (known is Dictionary<string, string> dictionary
            && dictionary.GetType() == typeof(Dictionary<string, string>)
            && (dictionary.Comparer == StringComparer.Ordinal || dictionary.Comparer == EqualityComparer<string>.Default));

    private static Changes SelectNamed(IReadOnlyDictionary<string, ResourceEntry>? resources, SnapshotResourceVersions versions,
        IReadOnlyDictionary<string, string> known, IReadOnlySet<string> subscribed, IReadOnlySet<string>? resend, out int retainedCount)
    {
        List<KeyValuePair<string, ResourceEntry>>? changed = null;
        bool sameVersions = ReferenceEquals(versions, known);
        retainedCount = 0;
        foreach (string name in subscribed)
        {
            if (!versions.TryGetValue(name, out string? version))
            {
                continue;
            }
            if (sameVersions)
            {
                retainedCount++;
                if (resend?.Contains(name) != true)
                {
                    continue;
                }
            }
            else if (known.TryGetValue(name, out string? previous))
            {
                retainedCount++;
                if (previous == version && resend?.Contains(name) != true)
                {
                    continue;
                }
            }
            (changed ??= []).Add(new KeyValuePair<string, ResourceEntry>(name, resources![name]));
        }

        List<string>? removed = null;
        if (retainedCount != known.Count)
        {
            foreach (string name in known.Keys)
            {
                if (!subscribed.Contains(name) || !versions.ContainsKey(name))
                {
                    (removed ??= []).Add(name);
                }
            }
        }
        return new Changes(changed ?? Changes.Empty.Added, removed ?? Changes.Empty.Removed);
    }

    private static SnapshotResourceVersions? GetOrderedSnapshot(DeltaSubscription named, SnapshotResourceVersions versions,
        IReadOnlyDictionary<string, string> returned) =>
        (ReferenceEquals(returned, versions) || returned is OrderedDeltaVersions)
            && named.SubscribedResources.Count == versions.Count
            && named.SubscribedResources.SequenceEqual(versions.Keys, StringComparer.Ordinal) ? versions : null;

    private static IReadOnlyDictionary<string, string> WithPreviousOrder(SnapshotResourceVersions versions,
        IReadOnlyDictionary<string, string> known) =>
        known is OrderedDeltaVersions ordered ? ordered.WithVersions(versions) : versions;

    private static IReadOnlyDictionary<string, string> GetNamedVersions(SnapshotResourceVersions versions,
        IReadOnlyDictionary<string, string> known, Changes changes, int retainedCount)
    {
        if (known.Count == 0 && changes.Added.Count == versions.Count)
        {
            return OrderedDeltaVersions.InOrder(versions, changes.Added.Select(entry => entry.Key));
        }
        if (retainedCount == known.Count && known.Count == versions.Count)
        {
            return known is OrderedDeltaVersions ordered
                ? ordered.WithVersions(versions) : OrderedDeltaVersions.InOrder(versions, known.Keys);
        }

        var returned = new Dictionary<string, string>(known, StringComparer.Ordinal);
        foreach (var (name, _) in changes.Added)
        {
            returned[name] = versions[name];
        }
        foreach (string name in changes.Removed)
        {
            returned.Remove(name);
        }
        return new SnapshotResourceVersions(returned);
    }

    private static Changes SelectWildcard(IReadOnlyDictionary<string, ResourceEntry>? resources, SnapshotResourceVersions versions,
        IReadOnlyDictionary<string, string> known, IReadOnlySet<string>? resend)
    {
        if (ReferenceEquals(versions, known) && resend is null)
        {
            return Changes.Empty;
        }
        List<KeyValuePair<string, ResourceEntry>>? changed = null;
        int retainedCount = 0;
        foreach (var (name, version) in versions)
        {
            if (known.TryGetValue(name, out string? previous))
            {
                retainedCount++;
                if (previous == version && resend?.Contains(name) != true)
                {
                    continue;
                }
            }
            (changed ??= []).Add(new KeyValuePair<string, ResourceEntry>(name, resources![name]));
        }
        List<string>? removed = null;
        if (retainedCount != known.Count)
        {
            foreach (var (name, _) in known)
            {
                if (!versions.ContainsKey(name))
                {
                    (removed ??= []).Add(name);
                }
            }
        }
        return new Changes(changed ?? Changes.Empty.Added, removed ?? Changes.Empty.Removed);
    }

    private static SnapshotChanges GetSnapshotChanges(SnapshotDeltaResources prepared,
        IReadOnlyDictionary<string, ResourceEntry>? resources, SnapshotResourceVersions previous)
    {
        if (ReferenceEquals(prepared.Versions, previous))
        {
            return SnapshotChanges.Unchanged;
        }

        // A current snapshot may outlive the clients that still hold a previous version map.
        var byPrevious = snapshotChanges.GetValue(prepared, static _ => new());
        return byPrevious.GetOrAdd(previous, static (old, current) => new SnapshotChanges(
            SelectWildcard(current.Resources, current.Versions, old, null),
            old.Count == current.Versions.Count && old.Keys.SequenceEqual(current.Versions.Keys, StringComparer.Ordinal)),
            (Resources: resources, prepared.Versions));
    }

    private sealed record SnapshotChanges(Changes Changes, bool SameNamesInOrder)
    {
        internal static readonly SnapshotChanges Unchanged = new(Changes.Empty, true);
    }

    private readonly record struct Changes(IReadOnlyList<KeyValuePair<string, ResourceEntry>> Added, IReadOnlyList<string> Removed)
    {
        internal static readonly Changes Empty = new([], []);
        internal bool IsEmpty => Added.Count == 0 && Removed.Count == 0;
    }
}

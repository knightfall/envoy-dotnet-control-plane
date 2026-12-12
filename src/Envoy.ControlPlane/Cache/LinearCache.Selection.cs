// Copyright 2020 Envoyproxy Authors. SPDX-License-Identifier: Apache-2.0
using Envoy.ControlPlane.Resources;
using Envoy.ControlPlane.Streams;

namespace Envoy.ControlPlane.Cache;

public sealed partial class LinearCache
{
    private object? wildcardState;
    private Selection? initialSotw;
    private Selection? initialDelta;

    private Selection? SelectForWatch(ISubscription subscription, bool delta, bool replyEvenIfEmpty, out ulong? alignedVersion)
    {
        alignedVersion = null;
        if (subscription is (SotwSubscription or DeltaSubscription) && subscription.IsWildcard)
        {
            if (replyEvenIfEmpty && subscription.ReturnedResources.Count == 0)
            {
                // The selection is private to this cache revision. Envelopes remain per request.
                if (delta)
                {
                    return initialDelta ??= Select(subscription, delta, replyEvenIfEmpty);
                }
                return initialSotw ??= Select(subscription, delta, replyEvenIfEmpty);
            }
            if (!replyEvenIfEmpty && MatchesWildcardState(subscription, delta))
            {
                alignedVersion = version;
                return null;
            }
        }
        return Select(subscription, delta, replyEvenIfEmpty);
    }

    private bool MatchesWildcardState(ISubscription subscription, bool delta)
    {
        if (subscription.ReturnedResources.Count != resources.Count || (delta && subscription.DeltaResourcesToResend is not null))
        {
            return false;
        }
        if (subscription.ReturnedResources is LinearResourceVersions versions && versions.Matches(wildcardState, delta))
        {
            return true;
        }
        // A reconnect can have identical versions in a different order. Preserve
        // that order for subsequent Delta removals.
        using var known = subscription.ReturnedResources.GetEnumerator();
        foreach (var resource in resources.Values)
        {
            if (!known.MoveNext() || known.Current.Key != resource.Name || known.Current.Value != resource.GetVersion(delta))
            {
                return false;
            }
        }
        return true;
    }

    private Selection? Select(ISubscription subscription, bool delta, bool replyEvenIfEmpty)
    {
        var matched = GetSubscribedResources(subscription);
        var changed = new List<LinearResource>();
        var known = subscription.ReturnedResources;
        var resourcesToResend = delta ? subscription.DeltaResourcesToResend : null;
        foreach (var resource in matched)
        {
            if (!known.TryGetValue(resource.Name, out string? previous) || previous != resource.GetVersion(delta)
                || resourcesToResend?.Contains(resource.Name) == true)
            {
                changed.Add(resource);
            }
        }
        var removed = new List<string>();
        foreach (string name in known.Keys)
        {
            if (!resources.ContainsKey(name) || !IsSubscribed(subscription, name))
            {
                removed.Add(name);
            }
        }
        if (!replyEvenIfEmpty && changed.Count == 0 && removed.Count == 0)
        {
            return null;
        }
        bool fullState = !delta && ResourceCatalog.RequiresFullStateInSotw(typeUrl);
        if (!delta && !fullState && !replyEvenIfEmpty && changed.Count == 0)
        {
            return null;
        }
        var selected = fullState ? matched : changed;
        var returned = new Dictionary<string, string>(known, StringComparer.Ordinal);
        foreach (var resource in selected)
        {
            returned[resource.Name] = resource.GetVersion(delta);
        }
        foreach (string name in removed)
        {
            returned.Remove(name);
        }
        if (subscription is (SotwSubscription or DeltaSubscription) && subscription.IsWildcard)
        {
            // Dictionary insertions after a deletion can change enumeration order.
            object? state = null;
            if (known.Count == 0 || returned.Keys.SequenceEqual(resources.Keys, StringComparer.Ordinal))
            {
                wildcardState ??= new object();
                state = wildcardState;
            }
            return new Selection(selected, removed, new LinearResourceVersions(returned, state, delta));
        }
        return new Selection(selected, removed, returned);
    }

    private List<LinearResource> GetSubscribedResources(ISubscription subscription)
    {
        if (subscription.IsWildcard)
        {
            return resources.Values.ToList();
        }
        var matched = new List<LinearResource>();
        foreach (string name in subscription.SubscribedResources)
        {
            if (resources.TryGetValue(name, out var resource))
            {
                matched.Add(resource);
            }
        }
        if (subscription.SubscribedPrefixes.Count != 0)
        {
            foreach (var (name, resource) in resources)
            {
                if (!subscription.SubscribedResources.Contains(name) && MatchesPrefix(subscription, name))
                {
                    matched.Add(resource);
                }
            }
        }
        return matched;
    }

    private static bool IsSubscribed(ISubscription subscription, string name) =>
        subscription.IsWildcard || subscription.SubscribedResources.Contains(name) || MatchesPrefix(subscription, name);

    private static bool MatchesPrefix(ISubscription subscription, string name) =>
        subscription.SubscribedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    private sealed record Selection(List<LinearResource> Resources, List<string> Removed, IReadOnlyDictionary<string, string> Returned);
}

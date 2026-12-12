using System.Collections.Frozen;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;

namespace Envoy.ControlPlane.Streams;

/// <summary>Stream-owned SotW subscription state; cancel the current watch before changing it.</summary>
public sealed class SotwSubscription : ISubscription
{
    private bool allowLegacyWildcard;
    private IReadOnlyList<string>? previousNames;
    private IReadOnlySet<string> subscribedResources = FrozenSet<string>.Empty;
    private IReadOnlySet<string> subscribedPrefixes = FrozenSet<string>.Empty;
    private IReadOnlyDictionary<string, string> returnedResources = FrozenDictionary<string, string>.Empty;

    internal bool ReturnedNamesValidated { get; private set; }

    /// <summary>Creates the initial subscription, including legacy empty-as-wildcard behavior.</summary>
    /// <param name="subscribed">The initial full resource-name list; null is an empty request.</param>
    /// <param name="allowLegacyWildcard">Whether initial empty requests subscribe to all resources.</param>
    public SotwSubscription(IEnumerable<string>? subscribed = null, bool allowLegacyWildcard = true)
    {
        this.allowLegacyWildcard = allowLegacyWildcard;
        IsWildcard = allowLegacyWildcard;
        SetResourceSubscription(subscribed);
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, string> ReturnedResources => returnedResources;

    /// <inheritdoc/>
    public IReadOnlySet<string> SubscribedResources => subscribedResources;

    /// <inheritdoc/>
    public IReadOnlySet<string> SubscribedPrefixes => subscribedPrefixes;

    /// <inheritdoc/>
    public bool IsWildcard { get; private set; }

    /// <summary>Replaces the full subscription and removes returned metadata no longer covered.</summary>
    /// <param name="subscribed">The next full name list; null is an empty request.</param>
    public void SetResourceSubscription(IEnumerable<string>? subscribed)
    {
        if (subscribed is IReadOnlyList<string> currentNames && HasSameNames(currentNames))
        {
            if (!ReturnedNamesValidated)
            {
                PruneReturnedResources();
            }
            return;
        }

        string[] names = subscribed?.ToArray() ?? [];
        if (allowLegacyWildcard)
        {
            if (names.Length == 0)
            {
                return;
            }
            allowLegacyWildcard = false;
        }

        HashSet<string>? exact = null;
        HashSet<string>? prefixes = null;
        bool wildcard = false;
        foreach (string name in names)
        {
            if (name == "*")
            {
                wildcard = true;
            }
            else if (name.EndsWith("/*", StringComparison.Ordinal))
            {
                (prefixes ??= new HashSet<string>(StringComparer.Ordinal)).Add(name[..^1]);
            }
            else
            {
                (exact ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
            }
        }
        IsWildcard = wildcard;
        subscribedResources = (IReadOnlySet<string>?)exact ?? FrozenSet<string>.Empty;
        subscribedPrefixes = (IReadOnlySet<string>?)prefixes ?? FrozenSet<string>.Empty;
        previousNames = names;
        PruneReturnedResources();
    }

    private bool HasSameNames(IReadOnlyList<string> currentNames)
    {
        if (previousNames is not { } previous || previous.Count != currentNames.Count)
        {
            return false;
        }
        // Compare the exact sequence so reordered input follows the original selection path.
        for (int index = 0; index < previous.Count; index++)
        {
            if (previous[index] != currentNames[index])
            {
                return false;
            }
        }
        return true;
    }

    private void PruneReturnedResources()
    {
        ReturnedNamesValidated = returnedResources is SnapshotResourceVersions;
        if (IsWildcard)
        {
            return;
        }
        List<string>? removed = null;
        foreach (string name in returnedResources.Keys)
        {
            if (!subscribedResources.Contains(name) && !MatchesPrefix(subscribedPrefixes, name))
            {
                (removed ??= []).Add(name);
            }
        }
        if (removed is null)
        {
            return;
        }

        // A response can still use an internally shared map for stale-response filtering.
        var writable = returnedResources as Dictionary<string, string>
            ?? new Dictionary<string, string>(returnedResources, StringComparer.Ordinal);
        foreach (string name in removed)
        {
            writable.Remove(name);
        }
        returnedResources = writable;
        ReturnedNamesValidated = false;
    }

    /// <summary>Copies returned metadata into the stream's mutable bookkeeping.</summary>
    /// <param name="resourceVersions">Resource versions from the delivered response.</param>
    public void SetReturnedResources(IReadOnlyDictionary<string, string> resourceVersions)
    {
        returnedResources = new Dictionary<string, string>(resourceVersions, StringComparer.Ordinal);
        ReturnedNamesValidated = false;
    }

    internal void SetReturnedResourcesFromResponse(ISotwResponse response, bool namesValidated)
    {
        var versions = response.ReturnedResources;
        if (versions is LinearResourceVersions)
        {
            returnedResources = versions;
            ReturnedNamesValidated = false;
            return;
        }
        if (versions is SnapshotResourceVersions owned)
        {
            returnedResources = owned;
            ReturnedNamesValidated = namesValidated;
            if (response is RawSotwResponse raw && raw.ExactSubscription is not null
                && ReferenceEquals(raw.ExactSubscription, subscribedResources) && !IsWildcard && subscribedPrefixes.Count == 0)
            {
                // A request with duplicate names still needs its original sequence for ACK comparison.
                if (previousNames?.Count == subscribedResources.Count)
                {
                    previousNames = owned.Names;
                }
                subscribedResources = owned.Names;
            }
        }
        else
        {
            SetReturnedResources(versions);
        }
    }

    /// <summary>Checks that all returned names still match the current subscription.</summary>
    /// <param name="response">The possibly superseded SotW response.</param>
    public bool MatchesResponse(ISotwResponse response)
    {
        if (IsWildcard || (response is RawSotwResponse raw && ReferenceEquals(raw.ExactSubscription, subscribedResources)))
        {
            return true;
        }
        foreach (string name in response.ReturnedResources.Keys)
        {
            if (!subscribedResources.Contains(name) && !MatchesPrefix(subscribedPrefixes, name))
            {
                return false;
            }
        }
        return true;
    }

    private static bool MatchesPrefix(IEnumerable<string> prefixes, string name) =>
        prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));
}

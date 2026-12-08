using Google.Protobuf;

namespace Envoy.ControlPlane.Resources;

/// <summary>A versioned name index retaining the original messages and TTLs.</summary>
public sealed class ResourceCollection
{
    private Selection? selection;

    /// <summary>Creates a resource index; the last duplicate name wins.</summary>
    /// <param name="version">The opaque collection version.</param>
    /// <param name="resources">The retained messages and TTLs.</param>
    public ResourceCollection(string version, IEnumerable<ResourceEntry> resources)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(resources);
        Version = version;
        var items = new Dictionary<string, ResourceEntry>(StringComparer.Ordinal);
        foreach (var entry in resources)
        {
            items[ResourceCatalog.GetName(entry.Resource)] = entry;
        }
        Items = items;
    }

    /// <summary>Creates an index of resources without TTLs.</summary>
    /// <param name="version">The opaque collection version.</param>
    /// <param name="resources">The retained messages.</param>
    public ResourceCollection(string version, IEnumerable<IMessage?> resources)
        : this(version, resources.Select(resource => new ResourceEntry(resource)))
    {
    }

    /// <summary>Gets the caller-supplied opaque version.</summary>
    public string Version { get; }

    /// <summary>Gets the indexed entries. Messages must remain stable while retained.</summary>
    public IReadOnlyDictionary<string, ResourceEntry> Items { get; }

    internal Selection GetSotwSelection() =>
        Volatile.Read(ref selection) ?? LazyInitializer.EnsureInitialized(ref selection, BuildSotwSelection);

    private Selection BuildSotwSelection()
    {
        var entries = new ResourceEntry[Items.Count];
        var versions = new Dictionary<string, string>(Items.Count, StringComparer.Ordinal);
        int index = 0;
        foreach (var (name, entry) in Items)
        {
            entries[index++] = entry;
            versions.Add(name, Version);
        }
        return new Selection(entries, new SnapshotResourceVersions(versions));
    }

    internal sealed class Selection(ResourceEntry[] entries, SnapshotResourceVersions versions)
    {
        private SnapshotResourceNames? previousNames;

        internal ResourceEntry[] Entries { get; } = entries;
        internal SnapshotResourceVersions Versions { get; } = versions;

        internal bool MatchesNamesInOrder(IReadOnlySet<string> subscribed)
        {
            if (subscribed is not SnapshotResourceNames previous)
            {
                return subscribed.SequenceEqual(Versions.Keys, StringComparer.Ordinal);
            }
            if (ReferenceEquals(previous, Versions.Names) || ReferenceEquals(previous, Volatile.Read(ref previousNames)))
            {
                return true;
            }
            if (!previous.SequenceEqual(Versions.Keys, StringComparer.Ordinal))
            {
                return false;
            }
            // Fan-out usually compares one previous snapshot's names across the entire fleet.
            Volatile.Write(ref previousNames, previous);
            return true;
        }
    }
}

using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace Envoy.ControlPlane.Resources;

/// <summary>Shares version values while preserving the stream's order for later removals.</summary>
/// <param name="snapshot">The complete snapshot version map.</param>
/// <param name="names">Its canonical keys in the order retained by this stream.</param>
internal sealed class OrderedDeltaVersions(SnapshotResourceVersions snapshot, ReadOnlyCollection<string> names)
    : IReadOnlyDictionary<string, string>
{
    internal SnapshotResourceVersions Snapshot { get; } = snapshot;
    public int Count => names.Count;
    public IEnumerable<string> Keys => names;
    public IEnumerable<string> Values => names.Select(name => Snapshot[name]);
    public string this[string key] => Snapshot[key];
    public bool ContainsKey(string key) => Snapshot.ContainsKey(key);
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => Snapshot.TryGetValue(key, out value);

    internal OrderedDeltaVersions WithVersions(SnapshotResourceVersions versions) =>
        ReferenceEquals(versions, Snapshot) ? this : new OrderedDeltaVersions(versions, names);

    internal static IReadOnlyDictionary<string, string> InOrder(SnapshotResourceVersions versions, IEnumerable<string> keys)
    {
        if (keys.SequenceEqual(versions.Keys, StringComparer.Ordinal))
        {
            return versions;
        }
        // Keep only the order. The snapshot supplies the canonical name and version strings.
        var ordered = keys.Select(versions.Names.GetStoredName).ToArray();
        return new OrderedDeltaVersions(versions, Array.AsReadOnly(ordered));
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        foreach (string name in names)
        {
            yield return KeyValuePair.Create(name, Snapshot[name]);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

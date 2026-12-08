using System.Collections.ObjectModel;

namespace Envoy.ControlPlane.Resources;

/// <summary>The complete, immutable set of names in snapshot order, shared by matching streams.</summary>
/// <param name="names">The privately owned array of unique names in snapshot order.</param>
internal sealed class SnapshotResourceNames(string[] names)
    : ReadOnlySet<string>(new HashSet<string>(names, StringComparer.Ordinal)), IReadOnlyList<string>
{
    public string this[int index] => names[index];

    internal string GetStoredName(string name) => ((HashSet<string>)Set).TryGetValue(name, out string? stored)
        ? stored : throw new KeyNotFoundException(name);
}

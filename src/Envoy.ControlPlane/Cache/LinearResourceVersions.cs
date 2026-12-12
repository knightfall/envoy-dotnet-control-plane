using System.Collections.ObjectModel;

namespace Envoy.ControlPlane.Cache;

/// <summary>Immutable wildcard versions shared by streams until their subscriptions change.</summary>
/// <param name="versions">The private ordinal index transferred by the cache.</param>
/// <param name="state">An opaque cache revision for matching key order, without retaining the cache or payloads.</param>
/// <param name="delta">True for payload hashes, false for SotW update counters.</param>
internal sealed class LinearResourceVersions(Dictionary<string, string> versions, object? state, bool delta)
    : ReadOnlyDictionary<string, string>(versions)
{
    internal bool Matches(object? currentState, bool currentDelta) =>
        state is not null && ReferenceEquals(state, currentState) && delta == currentDelta;
}

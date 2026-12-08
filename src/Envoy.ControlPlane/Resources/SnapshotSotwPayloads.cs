using System.Runtime.CompilerServices;
using Google.Protobuf;

namespace Envoy.ControlPlane.Resources;

internal sealed class SnapshotSotwPayloads
{
    /// <summary>Weak keys let lazy responses retain selected entries without retaining the rest of the snapshot.</summary>
    private readonly ConditionalWeakTable<ResourceEntry, Payload> payloads = new();
    private readonly ConditionalWeakTable<ResourceEntry[], ByteString?[]> fullSelections = new();

    internal ByteString?[] GetFullSelection(ResourceEntry[] entries) =>
        fullSelections.GetValue(entries, static selected => new ByteString?[selected.Length]);

    internal ByteString Get(ResourceEntry entry) =>
        payloads.GetValue(entry, static _ => new Payload()).Get(entry.Resource);

    private sealed class Payload
    {
        private readonly Lock gate = new();
        private ByteString? bytes;

        internal ByteString Get(IMessage? resource)
        {
            if (Volatile.Read(ref bytes) is { } published)
            {
                return published;
            }

            lock (gate)
            {
                if (bytes is null)
                {
                    // A failing response keeps its own materialization failure. Other responses can retry.
                    Volatile.Write(ref bytes, ResourceSerialization.SerializeByteString(resource));
                }
                return bytes;
            }
        }
    }
}

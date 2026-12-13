using System.Text;
using Google.Protobuf;

namespace Envoy.ControlPlane.Streams;

/// <summary>Charges each type until replacement because delivery can leave request data in the subscription.</summary>
/// <param name="limit">Maximum combined protobuf bytes for this ADS stream.</param>
internal struct AdsRequestBudget(int limit)
{
    internal const int DefaultLimit = 4 * 1024 * 1024;
    private long retainedBytes;

    internal bool TryReplace(long previousBytes, IMessage request, out long requestBytes, string? additionalTypeUrl = null)
    {
        requestBytes = request.CalculateSize();
        if (requestBytes < 0)
        {
            return false;
        }
        if (additionalTypeUrl is not null)
        {
            requestBytes += Encoding.UTF8.GetByteCount(additionalTypeUrl);
        }

        long next = retainedBytes - previousBytes + requestBytes;
        if (next > limit)
        {
            return false;
        }
        retainedBytes = next;
        return true;
    }
}

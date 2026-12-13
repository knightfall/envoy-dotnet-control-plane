namespace Envoy.ControlPlane.Streams;

/// <summary>Delivery ordering and source-equivalent legacy wildcard settings for SotW.</summary>
public sealed class SotwOptions
{
    /// <summary>Gets the maximum number of distinct resource types accepted during the life of an ADS stream.</summary>
    public int MaxAdsResourceTypes { get; init; } = 64;

    /// <summary>Gets the positive aggregate byte limit for the latest normalized request per ADS type, measured by protobuf size. Defaults to 4 MiB.</summary>
    public int MaxAdsRequestBytes { get; init; } = AdsRequestBudget.DefaultLimit;

    /// <summary>Gets whether ADS uses ordered response delivery and drains on watch replacement.</summary>
    public bool OrderedAds { get; init; }

    /// <summary>Gets whether legacy empty-request wildcard behavior is disabled for every type.</summary>
    public bool DisableLegacyWildcard { get; init; }

    /// <summary>Gets the type URLs whose legacy empty-request wildcard behavior is disabled.</summary>
    public IReadOnlySet<string> LegacyWildcardDisabledTypes { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Returns whether an initial empty request uses legacy wildcard behavior.</summary>
    /// <param name="typeUrl">The stream's resource type URL.</param>
    public bool IsLegacyWildcardActive(string typeUrl) => !DisableLegacyWildcard && !LegacyWildcardDisabledTypes.Contains(typeUrl, StringComparer.Ordinal);
}

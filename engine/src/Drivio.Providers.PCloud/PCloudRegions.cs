using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>One data centre of the service: its API address and what its servers report.</summary>
/// <param name="Code">The region code of the catalogue (<c>us</c>, <c>eu</c>).</param>
/// <param name="BaseUri">The API address (scheme, host, port), for example <c>https://eapi.pcloud.com/</c>.</param>
/// <param name="Location">Untranslated place name for display; <c>null</c> when the catalogue has none.</param>
internal sealed record PCloudRegion(string Code, Uri BaseUri, string? Location)
{
    /// <summary>Host and port (the port only when it is not the scheme's default), as stored in the learned setting.</summary>
    public string Authority => BaseUri.Authority;

    /// <summary>
    /// The standard digest the region's servers report besides SHA-1: the European servers give SHA-256,
    /// the others MD5 (documented for <c>checksumfile</c>).
    /// </summary>
    public string SecondDigest => string.Equals(Code, "eu", StringComparison.OrdinalIgnoreCase) ? HashAlgorithms.Sha256 : HashAlgorithms.Md5;

    /// <summary>The digests items of this region carry, most useful first.</summary>
    public IReadOnlyList<string> DigestAlgorithms => [HashAlgorithms.ServiceSpecific, HashAlgorithms.Sha1, SecondDigest];

    /// <summary>"host (Location)" for diagnostics.</summary>
    public string Describe() => Location is null ? Authority : Authority + " (" + Location + ")";
}

/// <summary>
/// The data centres of the service, read from the catalogue entry's preset. An account lives in exactly one
/// of them; its API host is learned at sign-in (the consent callback names it) or found at connect, and
/// stored with the drive (<see cref="FieldKeys.ApiHost"/>). Tokens and requests only ever go to a host of
/// this list: a stored value that names another host is ignored.
/// </summary>
internal static class PCloudRegions
{
    /// <summary>The regions of the preset, in catalogue order.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> when the preset names no usable API address.</exception>
    public static IReadOnlyList<PCloudRegion> FromPreset(ProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var regions = new List<PCloudRegion>(preset.Regions.Count);
        foreach (EndpointRegion region in preset.Regions)
        {
            if (region.Endpoint is { Length: > 0 } endpoint
                && Uri.TryCreate(endpoint.TrimEnd('/') + "/", UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && string.IsNullOrEmpty(uri.Query))
            {
                regions.Add(new PCloudRegion(region.Code, new Uri(uri.GetLeftPart(UriPartial.Authority) + "/"), region.Location));
            }
        }

        if (regions.Count == 0)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.ApiHost, "the storage kind names no API host");
        }

        return regions;
    }

    /// <summary>
    /// The region a stored API host names, or <c>null</c> when it names none of them. Accepts the host alone
    /// (<c>eapi.pcloud.com</c>), host and port, or a full address; compared without regard to case.
    /// </summary>
    public static PCloudRegion? Match(IReadOnlyList<PCloudRegion> regions, string? stored)
    {
        ArgumentNullException.ThrowIfNull(regions);
        string? authority = ToAuthority(stored);
        if (authority is null)
        {
            return null;
        }

        foreach (PCloudRegion region in regions)
        {
            if (string.Equals(region.Authority, authority, StringComparison.OrdinalIgnoreCase))
            {
                return region;
            }
        }

        return null;
    }

    /// <summary>The order in which the regions are tried at connect: the stored one first, then the others in catalogue order.</summary>
    public static IReadOnlyList<PCloudRegion> Order(IReadOnlyList<PCloudRegion> regions, string? stored)
    {
        PCloudRegion? known = Match(regions, stored);
        if (known is null)
        {
            return regions;
        }

        var ordered = new List<PCloudRegion>(regions.Count) { known };
        ordered.AddRange(regions.Where(region => !ReferenceEquals(region, known)));
        return ordered;
    }

    private static string? ToAuthority(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        string text = stored.Trim();
        if (text.Contains("://", StringComparison.Ordinal))
        {
            return Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) ? uri.Authority : null;
        }

        return text.TrimEnd('/');
    }
}

using Drivio.Providers.OAuth;

namespace Drivio.Providers.Box;

/// <summary>
/// Where the provider talks to: the Content API, the upload host, the web interface and the authorisation
/// server. The product always uses <see cref="Default"/>; tests point the provider at an in-process fake.
/// </summary>
internal sealed record BoxEndpoints
{
    /// <summary>The public hosts of the service, from its developer documentation.</summary>
    public static BoxEndpoints Default { get; } = new()
    {
        Api = new Uri("https://api.box.com/2.0/"),
        Upload = new Uri("https://upload.box.com/api/2.0/"),
        Web = new Uri("https://app.box.com/"),
        OAuth = OAuthServices.Box,
    };

    /// <summary>Base address of the Content API, ending with '/'.</summary>
    public required Uri Api { get; init; }

    /// <summary>Base address of the upload host, ending with '/'.</summary>
    public required Uri Upload { get; init; }

    /// <summary>Base address of the web interface, ending with '/'.</summary>
    public required Uri Web { get; init; }

    /// <summary>The authorisation server.</summary>
    public required OAuthServiceDescription OAuth { get; init; }

    /// <summary>An address on the Content API.</summary>
    /// <param name="relative">Path and query below the base, without a leading '/'.</param>
    public Uri ApiUri(string relative) => new(Api, relative);

    /// <summary>An address on the upload host.</summary>
    /// <param name="relative">Path and query below the base, without a leading '/'.</param>
    public Uri UploadUri(string relative) => new(Upload, relative);

    /// <summary>The address of an item in the web interface.</summary>
    /// <param name="type">"file" or "folder".</param>
    /// <param name="id">The service's id.</param>
    public Uri WebUri(string type, string id) => new(Web, type + "/" + Uri.EscapeDataString(id));

    /// <summary>
    /// Whether the access token may be sent to an address the service handed out (upload session endpoints,
    /// the long-poll server): the configured API and upload hosts, or an HTTPS host of the service's own
    /// domains. Everything else gets no token.
    /// </summary>
    /// <param name="address">The address.</param>
    public bool MayCarryToken(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri)
        {
            return false;
        }

        if (SameAuthority(address, Api) || SameAuthority(address, Upload))
        {
            return true;
        }

        string host = address.IdnHost;
        return string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && (host.EndsWith(".box.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".box.net", StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameAuthority(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;
}

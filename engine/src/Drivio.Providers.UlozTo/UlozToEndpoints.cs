namespace Drivio.Providers.UlozTo;

/// <summary>
/// Where the provider talks to: the API host. Upload and download addresses are not configured here - the
/// service names them in its answers (upload links, resumable-upload base addresses, download links).
/// </summary>
/// <param name="ApiBase">The API's base address, ending with '/'.</param>
internal sealed record UlozToEndpoints(Uri ApiBase)
{
    /// <summary>The service's public API host.</summary>
    public static UlozToEndpoints Production { get; } = new(new Uri("https://apis.uloz.to/"));

    /// <summary>The host name, for logs and the server description.</summary>
    public string Host => ApiBase.Authority;

    /// <summary>
    /// Whether an address the service named in an answer may be used: an absolute HTTPS address, or an HTTP
    /// address when the API itself is reached over HTTP (test servers on the loopback interface).
    /// </summary>
    /// <param name="address">The address from the answer.</param>
    public bool Accepts(Uri address) =>
        address.IsAbsoluteUri
        && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && ApiBase.Scheme == Uri.UriSchemeHttp))
        && string.IsNullOrEmpty(address.UserInfo);
}

namespace Drivio.Providers.SugarSync;

/// <summary>
/// The addresses of the service: the API host, under which every resource of an account lives, and the web
/// interface. Every resource address the service hands out must lie on the API host; anything else is
/// refused before a request carries the access token there.
/// </summary>
internal sealed record SugarSyncEndpoints
{
    private readonly Uri _api = null!;
    private readonly string _prefix = string.Empty;

    /// <summary>The service's public hosts.</summary>
    public static SugarSyncEndpoints Default { get; } = new()
    {
        Api = new Uri("https://api.sugarsync.com/"),
        Web = new Uri("https://www.sugarsync.com/"),
    };

    /// <summary>The API host with a trailing slash, for example <c>https://api.sugarsync.com/</c>.</summary>
    public required Uri Api
    {
        get => _api;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _api = value;
            _prefix = value.GetLeftPart(UriPartial.Authority) + "/";
        }
    }

    /// <summary>The web interface.</summary>
    public required Uri Web { get; init; }

    /// <summary>The refresh-token resource.</summary>
    public Uri AppAuthorization => new(Api, "app-authorization");

    /// <summary>The access-token resource.</summary>
    public Uri Authorization => new(Api, "authorization");

    /// <summary>The absolute address of a resource path that starts with '/'.</summary>
    /// <exception cref="ArgumentException">The path does not start with '/'.</exception>
    public Uri Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path[0] != '/')
        {
            throw new ArgumentException("A resource path starts with '/'.", nameof(path));
        }

        return new Uri(Api, path);
    }

    /// <summary>
    /// The path of a resource address the service handed out, or <c>null</c> when the address is not absolute
    /// or does not lie on the API host (scheme, host and port must match). Query and fragment are not part of
    /// a resource address and make it unusable as well.
    /// </summary>
    public string? ToPath(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        string text = address.Trim();
        string prefix = _prefix;
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && IsPlainPath(text.AsSpan(prefix.Length - 1)))
        {
            // The usual form of the service's addresses: no need to parse them.
            string plain = text[(prefix.Length - 1)..];
            return plain.Length > 1 ? plain.TrimEnd('/') : null;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Api.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, Api.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != Api.Port
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            return null;
        }

        string path = uri.AbsolutePath;
        return path.Length > 1 ? path.TrimEnd('/') : null;
    }

    /// <summary>A path of letters, digits and <c>/:_-.~</c> only, without empty or dot segments: one that parsing would not change.</summary>
    private static bool IsPlainPath(ReadOnlySpan<char> path)
    {
        if (path.Length < 2 || path[0] != '/' || path.Contains("//", StringComparison.Ordinal)
            || path.Contains("/./", StringComparison.Ordinal) || path.Contains("/../", StringComparison.Ordinal)
            || path.EndsWith("/.", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in path)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('/' or ':' or '_' or '-' or '.' or '~'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether a request to this address may carry the access token: it lies on the API host.</summary>
    public bool MayCarryToken(Uri address) =>
        address.IsAbsoluteUri
        && string.Equals(address.Scheme, Api.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(address.Host, Api.Host, StringComparison.OrdinalIgnoreCase)
        && address.Port == Api.Port;
}

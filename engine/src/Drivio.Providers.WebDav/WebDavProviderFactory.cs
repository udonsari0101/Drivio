using System.Globalization;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Protocol;

namespace Drivio.Providers.WebDav;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.WebDav"/>: WebDAV, with Nextcloud, ownCloud and the NAS presets.
/// </summary>
/// <remarks>
/// <para>
/// One provider serves every entry of the family; the entries differ only in their preset (default ports,
/// path, scheme, host suffix and server brand), which the provider reads from
/// <see cref="ProviderContext.Preset"/>. Server abilities - class 2 locks, quota, time stamps, Nextcloud
/// chunked uploads - are detected at connect and reported in <see cref="IStorageProvider.Info"/>.
/// </para>
/// <para>
/// The WebDAV forms have no remote lists and no folder browser, so <see cref="IProviderFactory.ListChoicesAsync"/>
/// and <see cref="IProviderFactory.BrowseAsync"/> keep their "not supported" defaults; the connection test is
/// the default one (connect, read the root, the account and the space). Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class WebDavProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.WebDav);

    /// <inheritdoc />
    public string Family => ProviderFamilies.WebDav;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Family, Family, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The storage kind '{context.StorageKey}' belongs to the provider family '{context.Family}', not to '{Family}'.",
                nameof(context));
        }

        return new WebDavStorageProvider(context);
    }

    /// <summary>
    /// Creates the WebDAV provider for a drive of another family that uses WebDAV for its file access (for
    /// example a document management server that publishes its content over WebDAV and adds versions through
    /// its own interface). The drive's context is used as it is - descriptor, settings, secrets, proxy, time
    /// limits, addresses, prompt channel, settings sink and logger factory - with the family, the root folder
    /// and the withheld capabilities of <paramref name="options"/>. Performs no I/O.
    /// </summary>
    /// <param name="context">The drive's context; its family may be any family whose form is WebDAV-style (host, port, path, account).</param>
    /// <param name="options">The composition.</param>
    /// <returns>The provider, with a view of its connection after connect.</returns>
    /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
    public IComposedWebDavProvider CreateComposed(ProviderContext context, WebDavCompositionOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        return new WebDavStorageProvider(context, options);
    }

    /// <summary>
    /// The server address the drive points at, as <c>https://host:port/path</c> (the port only when it is
    /// not the scheme's default), without credentials. The browser address of a Nextcloud or ownCloud drive
    /// is the server's web interface rather than its DAV endpoint. <c>null</c> while the host is missing or
    /// malformed.
    /// </summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context) => DescribeEndpoint(context, null);

    /// <summary>
    /// The server address a composed drive points at (<see cref="CreateComposed"/>): as
    /// <see cref="DescribeEndpoint(ProviderContext)"/>, with the root folder of <paramref name="options"/> when it names one.
    /// </summary>
    /// <param name="context">The form's current values.</param>
    /// <param name="options">The composition; <c>null</c> for a WebDAV drive.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context, WebDavCompositionOptions? options)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? host = context.GetString(FieldKeys.Host)?.Trim('[', ']');
        if (string.IsNullOrEmpty(host) || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#'))
        {
            return null;
        }

        bool secure = context.GetBoolean(FieldKeys.Secure, context.Preset.Secure ?? true);
        int fallbackPort = context.Preset.GetPort(secure) ?? (secure ? 443 : 80);
        int port = context.GetInt32(FieldKeys.Port, fallbackPort);
        if (port is < 1 or > 65535)
        {
            return null;
        }

        string scheme = secure ? "https" : "http";
        string uriHost = host.Contains(':', StringComparison.Ordinal) ? "[" + host + "]" : host;
        bool defaultPort = (secure && port == 443) || (!secure && port == 80);
        string authority = defaultPort ? uriHost : uriHost + ":" + port.ToString(CultureInfo.InvariantCulture);
        string path = options?.RootPath is { } rootPath
            ? WebDavConventions.NormalizeDecodedPath(rootPath)
            : WebDavConventions.NormalizeRootPath(context.GetString(FieldKeys.Path));
        string display = $"{scheme}://{authority}{(path == "/" ? "/" : path.TrimEnd('/'))}";

        string browserPath = path;
        int nextcloud = path.IndexOf("/remote.php/", StringComparison.OrdinalIgnoreCase);
        if (nextcloud >= 0)
        {
            browserPath = path[..nextcloud] + "/";
        }

        Uri? browser = Uri.TryCreate($"{scheme}://{authority}{DavPath.Encode(browserPath)}", UriKind.Absolute, out Uri? parsed) ? parsed : null;
        return new EndpointSummary(display, browser);
    }
}

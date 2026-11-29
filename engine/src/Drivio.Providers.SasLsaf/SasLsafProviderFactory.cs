using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.SasLsaf.Composition;
using Drivio.Providers.SasLsaf.Configuration;
using Drivio.Providers.WebDav;

namespace Drivio.Providers.SasLsaf;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.SasLsaf"/>: SAS Life Science Analytics Framework: WebDAV plus its repository interface.
/// </summary>
/// <remarks>
/// <para>
/// The family has one storage kind with two areas (sub-kinds): the repository, whose files have versions and
/// can be checked out and in, and the user's workspace. The form is the WebDAV form plus the area selector;
/// the provider composes the WebDAV provider for file access and adds the server's REST interface (see
/// <c>SasLsafStorageProvider</c>).
/// </para>
/// <para>
/// The form has no remote lists and no folder browser, so <see cref="IProviderFactory.ListChoicesAsync"/> and
/// <see cref="IProviderFactory.BrowseAsync"/> keep their "not supported" defaults; the connection test is the
/// default one (connect, read the root, the account and the space). Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class SasLsafProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.SasLsaf);

    private readonly WebDavProviderFactory _webDav = new();

    /// <inheritdoc />
    public string Family => ProviderFamilies.SasLsaf;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new SasLsafStorageProvider(context, _webDav);
    }

    /// <summary>
    /// The address the drive points at: the area's WebDAV collection with the configured folder, as
    /// <c>https://host:port/lsaf/webdav/repo/folder</c> (the port only when it is not the scheme's default),
    /// without credentials. The browser address is the server's web application (<c>https://host:port/lsaf/</c>).
    /// <c>null</c> while the host is missing or malformed.
    /// </summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        LsafSettings settings = LsafSettings.Resolve(context);
        if (_webDav.DescribeEndpoint(WebDavComposition.CreateContext(context), WebDavComposition.Options(settings)) is not { } summary
            || !Uri.TryCreate(summary.DisplayText, UriKind.Absolute, out Uri? display))
        {
            return null;
        }

        string authority = display.GetLeftPart(UriPartial.Authority);
        Uri? browser = Uri.TryCreate(authority + LsafSettings.EncodePath(settings.ContextRoot) + "/", UriKind.Absolute, out Uri? parsed) ? parsed : null;
        return new EndpointSummary(summary.DisplayText, browser);
    }

    private void CheckFamily(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Family, Family, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The storage kind '{context.StorageKey}' belongs to the provider family '{context.Family}', not to '{Family}'.",
                nameof(context));
        }
    }
}

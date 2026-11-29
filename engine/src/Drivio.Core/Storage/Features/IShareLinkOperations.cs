namespace Drivio.Core.Storage;

/// <summary>Who can open a share link.</summary>
public enum ShareLinkAudience
{
    /// <summary>Whatever the service or the account's policy uses by default.</summary>
    Default = 0,

    /// <summary>Anyone who has the link, without signing in.</summary>
    Anyone = 1,

    /// <summary>Signed-in members of the owner's organisation or team.</summary>
    Organization = 2,

    /// <summary>Only people who already have access to the item.</summary>
    ExistingAccess = 3,
}

/// <summary>What a share link allows.</summary>
public enum ShareLinkRole
{
    /// <summary>Whatever the service uses by default (normally view).</summary>
    Default = 0,

    /// <summary>View and download.</summary>
    View = 1,

    /// <summary>View, download and change.</summary>
    Edit = 2,
}

/// <summary>What the link feature of the connected store offers.</summary>
public sealed record ShareLinkSupport
{
    /// <summary>Items have an address in the service's web interface (<see cref="ItemLinks.WebUrl"/>).</summary>
    public bool WebLinks { get; init; }

    /// <summary>Existing share links of an item can be read.</summary>
    public bool ReadLinks { get; init; }

    /// <summary>New share links can be created.</summary>
    public bool CreateLinks { get; init; }

    /// <summary>Share links can be revoked.</summary>
    public bool RevokeLinks { get; init; }

    /// <summary>
    /// The store exposes one link per item and addresses it by the item itself. Other stores may instead
    /// interpret a null identifier as revoking multiple links.
    /// </summary>
    public bool RevokeSingleLinkWithoutId { get; init; }

    /// <summary>The audiences a new link can be given; empty when only <see cref="ShareLinkAudience.Default"/> is possible.</summary>
    public IReadOnlyList<ShareLinkAudience> Audiences { get; init; } = [];

    /// <summary>The roles a new link can be given; empty when only <see cref="ShareLinkRole.Default"/> is possible.</summary>
    public IReadOnlyList<ShareLinkRole> Roles { get; init; } = [];

    /// <summary>A new link can carry an expiry time.</summary>
    public bool Expiration { get; init; }

    /// <summary>The store uses an expiry date in UTC rather than an exact time.</summary>
    public bool ExpirationByDate { get; init; }

    /// <summary>A new link can be protected by a password.</summary>
    public bool Password { get; init; }
}

/// <summary>A link through which an item can be opened by others.</summary>
public sealed record ShareLink
{
    /// <summary>The service's identifier of the link, for <see cref="IShareLinkOperations.RevokeShareLinkAsync"/>; <c>null</c> when the item has a single link that is addressed through the item.</summary>
    public string? Id { get; init; }

    /// <summary>The address to hand out.</summary>
    public required Uri Url { get; init; }

    /// <summary>Who can open the link, as far as the service tells.</summary>
    public ShareLinkAudience Audience { get; init; }

    /// <summary>What the link allows, as far as the service tells.</summary>
    public ShareLinkRole Role { get; init; }

    /// <summary>When the link stops working (UTC); <c>null</c> for no expiry or unknown.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>Whether opening the link asks for a password.</summary>
    public bool HasPassword { get; init; }

    /// <summary>False for a link known or suspected to be inherited or otherwise not removable from this item.</summary>
    public bool IsRevocable { get; init; } = true;

    /// <summary>An engine-issued marker for revoking this exact listed link. Null when revocation is unavailable.</summary>
    public string? RevocationMarker { get; init; }

    /// <summary>Hides the URL and its identifier, which may contain a bearer token.</summary>
    public override string ToString() =>
        $"ShareLink {{ Audience = {Audience}, Role = {Role}, ExpiresUtc = {ExpiresUtc}, HasPassword = {HasPassword} }}";
}

/// <summary>The links of one item.</summary>
public sealed record ItemLinks
{
    /// <summary>Address of the item in the service's own web interface, for the signed-in user ("view on the web"); <c>null</c> when the service has none.</summary>
    public Uri? WebUrl { get; init; }

    /// <summary>The share links that already exist for the item; empty when none or when the service cannot list them.</summary>
    public IReadOnlyList<ShareLink> ShareLinks { get; init; } = [];
}

/// <summary>What kind of share link to create. Values the service does not offer fail with <see cref="StorageErrorKind.NotSupported"/>.</summary>
public sealed record ShareLinkRequest
{
    /// <summary>Who may open the link.</summary>
    public ShareLinkAudience Audience { get; init; }

    /// <summary>What the link allows.</summary>
    public ShareLinkRole Role { get; init; }

    /// <summary>When the link should stop working (UTC); <c>null</c> for the service's default.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>Password that protects the link; <c>null</c> for none. Never logged.</summary>
    public string? Password { get; init; }

    /// <summary>
    /// Return an existing link with the same audience and role instead of creating another one, where the
    /// service can tell. Default <c>true</c>.
    /// </summary>
    public bool ReuseExisting { get; init; } = true;

    /// <summary>Hides the password.</summary>
    public override string ToString() =>
        $"ShareLinkRequest {{ Audience = {Audience}, Role = {Role}, ExpiresUtc = {ExpiresUtc}, Password = {(Password is null ? "none" : "***")}, ReuseExisting = {ReuseExisting} }}";
}

/// <summary>
/// Links of items: the address in the service's web interface ("view on the web") and share links
/// ("copy link"). Feature of providers with <see cref="ProviderCapabilities.ShareLinks"/> and/or
/// <see cref="ProviderCapabilities.WebLinks"/>; obtained through <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// Members fail with <see cref="StorageErrorKind.NotSupported"/> when <see cref="Support"/> lacks the ability,
/// <see cref="StorageErrorKind.NotFound"/> when the item is gone and <see cref="StorageErrorKind.AccessDenied"/>
/// when the account or the organisation's policy does not allow sharing.
/// </remarks>
public interface IShareLinkOperations : IStorageFeature
{
    /// <summary>What the feature offers on this connection. Constant after connect.</summary>
    ShareLinkSupport Support { get; }

    /// <summary>Reads the web address and the existing share links of an item. Creates nothing.</summary>
    Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken);

    /// <summary>
    /// Returns a share link for the item, creating one when needed.
    /// </summary>
    /// <param name="item">Handle of the file or folder.</param>
    /// <param name="request">Audience, role, expiry, password; <c>null</c> for the service's defaults and reuse of an existing link.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes a share link. Succeeds silently when the link no longer exists.
    /// </summary>
    /// <param name="item">Handle of the item the link belongs to.</param>
    /// <param name="linkId"><see cref="ShareLink.Id"/>; <c>null</c> revokes the item's single link on services that address it through the item.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken);
}

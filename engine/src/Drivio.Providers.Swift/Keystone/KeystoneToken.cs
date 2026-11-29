namespace Drivio.Providers.Swift.Keystone;

/// <summary>One object-store endpoint of the service catalogue: a region and the storage URL of the account there.</summary>
/// <param name="Region">The region name as the catalogue spells it (for example <c>KR1</c>).</param>
/// <param name="StorageUrl">The account's storage URL in that region (<c>https://host/v1/AUTH_tenant</c>), without a trailing '/'.</param>
internal sealed record SwiftEndpoint(string Region, Uri StorageUrl)
{
    /// <summary>The host and port of the storage URL, for logs and the drive's details.</summary>
    public string Host => StorageUrl.IsDefaultPort ? StorageUrl.Host : StorageUrl.Host + ":" + StorageUrl.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// A Keystone v2 token with what came with it: the object-store endpoints of the service catalogue and the
/// identity of the account. Confidential: <see cref="Id"/> is the credential of every storage request.
/// </summary>
internal sealed record KeystoneToken
{
    /// <summary>The token itself. Never logged.</summary>
    public required string Id { get; init; }

    /// <summary>When the token stops working, on this computer's clock.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When the provider renews the token, on this computer's clock: the refresh lead before <see cref="ExpiresAt"/>.</summary>
    public required DateTimeOffset RenewAt { get; init; }

    /// <summary>How long the token was issued for.</summary>
    public required TimeSpan Lifetime { get; init; }

    /// <summary>The object-store endpoints, in catalogue order.</summary>
    public required IReadOnlyList<SwiftEndpoint> ObjectStores { get; init; }

    public string? TenantId { get; init; }

    public string? TenantName { get; init; }

    public string? UserId { get; init; }

    public string? UserName { get; init; }

    /// <summary>Hides the token.</summary>
    public override string ToString() => $"KeystoneToken {{ ExpiresAt = {ExpiresAt:O}, Regions = {ObjectStores.Count} }}";
}

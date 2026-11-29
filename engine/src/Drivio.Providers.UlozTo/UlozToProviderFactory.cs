using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.UlozTo"/>: Uloz.to.
/// </summary>
/// <remarks>
/// <para>
/// The provider speaks the service's REST API at <c>apis.uloz.to</c>. The connection form asks for the
/// account's login and its application login token (the secret the service issues in the account's settings
/// for use instead of the password); there is no browser sign-in, so <see cref="IProviderFactory.AuthorizeAsync"/>
/// keeps its default. Every request also carries the application's API key, which the service hands out to
/// application developers: it comes from the user's application registration
/// (<see cref="ProviderContext.Application"/>, field <c>apiKey</c>, or <c>applicationId</c> / <c>clientId</c>) -
/// nothing is embedded. Without it, connecting fails with <see cref="StorageErrorKind.InvalidConfiguration"/>.
/// </para>
/// <para>The storage kind has no further connection field: the whole account is mounted.</para>
/// </remarks>
public sealed class UlozToProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.UlozTo);

    private readonly UlozToEndpoints _endpoints;

    /// <summary>Creates the factory for the service's public API host.</summary>
    public UlozToProviderFactory()
        : this(UlozToEndpoints.Production)
    {
    }

    /// <summary>Creates a factory that talks to another API host (tests).</summary>
    internal UlozToProviderFactory(UlozToEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.UlozTo;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new UlozToStorageProvider(context, _endpoints);
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? account = context.GetString(FieldKeys.AccountName) ?? context.GetString(FieldKeys.UserName);
        return new EndpointSummary(account is null ? "Uloz.to" : account + " - Uloz.to", UlozToConstants.WebUri);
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

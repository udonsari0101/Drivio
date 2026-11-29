using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.DirectCloud"/>: DirectCloud.
/// </summary>
/// <remarks>
/// The form asks for the company's API keys (service and service key, which an administrator obtains by
/// switching the API on in the company's administration pages), the company code, and the user's id and
/// password; all five are required. The sign-in happens at connect - there is no browser step - so
/// <see cref="IProviderFactory.AuthorizeAsync"/> and <see cref="IProviderFactory.GetAuthorizationState"/>
/// keep their defaults, and the connection test of the form reports a refused service key as a form error
/// on that field.
/// </remarks>
public sealed class DirectCloudProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.DirectCloud);

    /// <inheritdoc />
    public string Family => ProviderFamilies.DirectCloud;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new DirectCloudStorageProvider(context);
    }

    /// <inheritdoc />
    /// <remarks>The API server and the company code, for example <c>api.directcloud.jp / company</c>.</remarks>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? company = context.GetString(FieldKeys.DirectCloudCompany);
        if (company is null)
        {
            return null;
        }

        Uri api;
        try
        {
            api = DirectCloudSettings.ResolveApiBase(context);
        }
        catch (StorageException)
        {
            return null;
        }

        return new EndpointSummary(api.Authority + " / " + company);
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

using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.PCloud;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.PCloud"/>: pCloud.
/// </summary>
/// <remarks>
/// <para>
/// The provider speaks the service's HTTP JSON interface. Sign-in is the browser consent of the shared
/// sign-in library with the user's own application registration (<see cref="ApplicationKeys.PCloud"/>); the
/// consent callback names the API host of the account's data centre, which is stored with the drive
/// (<see cref="FieldKeys.ApiHost"/>) together with the account's name (<see cref="FieldKeys.AccountName"/>).
/// </para>
/// <para>
/// The storage kind has no connection field: the whole account is mounted. The data centres are the regions
/// of the catalogue entry's preset; requests and tokens only ever go to those hosts.
/// </para>
/// </remarks>
public sealed class PCloudProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.PCloud);

    private readonly OAuthServiceDescription _service;

    /// <summary>Creates the factory.</summary>
    public PCloudProviderFactory()
        : this(OAuthServices.PCloud)
    {
    }

    /// <summary>Creates a factory that signs in against another authorisation server (tests).</summary>
    internal PCloudProviderFactory(OAuthServiceDescription service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.PCloud;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new PCloudStorageProvider(context, _service);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs the browser consent, exchanges the code at the API host the callback names (only the service's
    /// own hosts are accepted), stores the token, and reads the account from the same host. The returned
    /// settings carry the API host and the account's name.
    /// </remarks>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        IReadOnlyList<PCloudRegion> regions = PCloudRegions.FromPreset(context.Preset);
        OAuthSignInResult signIn = await OAuthSignIn.AuthorizeAsync(context, authorizer, _service, null, cancellationToken).ConfigureAwait(false);

        // The code was exchanged at the host of the account's data centre; that host is where the drive goes.
        PCloudRegion region = PCloudRegions.Match(regions, signIn.TokenEndpoint.Authority)
            ?? throw new StorageException(
                StorageErrorKind.AuthenticationRequired,
                "The sign-in named an API host that is not one of the data centres of the storage kind; the answer was discarded.")
            {
                ProviderCode = "token.host.rejected",
            };

        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.ApiHost] = region.Authority };
        AccountInfo? account = null;
        ILogger logger = context.CreateLogger(PCloudConstants.LogCategory);
        try
        {
            await using OAuthSession session = OAuthSession.Create(context, _service);
            var api = new PCloudApi(region, session.Http, session.Http, session.AnonymousHttp, context.Timeouts.Request, context.Clock, logger);
            JsonElement user = await api.CallAsync("userinfo", null, cancellationToken).ConfigureAwait(false);
            account = PCloudStorageProvider.ReadAccount(user);
            settings[FieldKeys.AccountName] = account.DisplayName;
        }
        catch (StorageException exception)
        {
            // The sign-in itself succeeded and the token is stored; the account is read again at connect.
            PCloudLog.AccountAfterSignInFailed(logger, exception.Kind, exception);
        }

        return new AuthorizationResult
        {
            Account = account,
            Settings = new ReadOnlyDictionary<string, string>(settings),
        };
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        IReadOnlyList<PCloudRegion> regions;
        try
        {
            regions = PCloudRegions.FromPreset(context.Preset);
        }
        catch (StorageException)
        {
            return null;
        }

        PCloudRegion? region = PCloudRegions.Match(regions, context.GetString(FieldKeys.ApiHost));
        string? account = context.GetString(FieldKeys.AccountName);
        string? where = region?.Location ?? region?.Authority;
        string service = where is null ? "pCloud" : "pCloud (" + where + ")";
        return new EndpointSummary(account is null ? service : account + " - " + service, PCloudConstants.WebUri);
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

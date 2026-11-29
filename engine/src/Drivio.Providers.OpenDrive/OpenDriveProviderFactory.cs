using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.OpenDrive"/>: OpenDrive, through its REST
/// API v1.
/// </summary>
/// <remarks>
/// <para>
/// The storage kind signs in with the account's user name (or e-mail address) and password from the form;
/// accounts with two-step verification are asked for the code through the prompt channel, at connect or in
/// <see cref="AuthorizeAsync"/>, and the verified session is kept with the drive so that a later connection
/// does not ask again. The drive is the account's whole tree. There is nothing to load or browse for the form;
/// the connection test is the default one. Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class OpenDriveProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.OpenDrive);

    private readonly OpenDriveEndpoints _endpoints;

    /// <summary>Creates the factory for the service's public API.</summary>
    public OpenDriveProviderFactory()
        : this(OpenDriveEndpoints.Default)
    {
    }

    /// <summary>Creates a factory whose providers talk to another address (tests).</summary>
    internal OpenDriveProviderFactory(OpenDriveEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.OpenDrive;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new OpenDriveStorageProvider(context, _endpoints);
    }

    /// <summary>
    /// Signs in with the form's user name and password, asks for the two-step verification code through
    /// <see cref="IInteractiveAuthorizer.Prompt"/> when the account has one, keeps a verified session with the
    /// drive (replacing an earlier one), and reads the account for display. An account without two-step
    /// verification needs nothing stored: its session is signed out again.
    /// </summary>
    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        OpenDriveSettings settings = OpenDriveSettings.Resolve(context);
        ILogger logger = context.CreateLogger(OpenDriveConstants.LogCategory);
        using OpenDriveTransport transport = OpenDriveTransport.Create(settings);
        using var authenticator = new OpenDriveAuthenticator(transport, _endpoints, settings, context.Secrets, authorizer.Prompt, context.Clock, logger);

        // A fresh sign-in replaces whatever session was kept before.
        context.Secrets.Set(ProviderSecretKeys.Session, null);
        OdSession session = await authenticator.SignInAsync(useSaved: false, cancellationToken).ConfigureAwait(false);

        AccountInfo? account = null;
        try
        {
            var api = new OpenDriveApi(new OpenDriveClient(transport, _endpoints, authenticator, logger));
            OdUser user = await api.UserInfoAsync(cancellationToken).ConfigureAwait(false);
            account = OpenDriveStorageProvider.ToAccount(user, session);
        }
        catch (StorageException exception)
        {
            // The sign-in itself succeeded; the account shows after the first connect.
            OpenDriveLog.AccountAfterSignInFailed(logger, exception.Kind, exception);
        }
        finally
        {
            await authenticator.SignOutAsync(cancellationToken).ConfigureAwait(false);
        }

        return new AuthorizationResult { Account = account };
    }

    /// <summary>The address of the service's web site; a cloud drive has no address of its own.</summary>
    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        return new EndpointSummary(_endpoints.Web.Host, _endpoints.Web);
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

using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Auth;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.SugarSync"/>: SugarSync, through its XML
/// REST API.
/// </summary>
/// <remarks>
/// <para>
/// The form asks for the account's e-mail address and password. Signing in also needs the application id,
/// access key id and private access key of the user's own registration with the service's developer
/// programme (<see cref="ProviderContext.Application"/>; nothing is built in): without them every sign-in fails
/// with the "registration required" failure, which names the missing value. The refresh token a sign-in
/// yields is kept in the drive's secrets, so later connections do not send the password.
/// </para>
/// <para>
/// There is nothing to load or browse for the form, so <see cref="IProviderFactory.ListChoicesAsync"/> and
/// <see cref="IProviderFactory.BrowseAsync"/> keep their "not supported" defaults; the connection test is the
/// default one. Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class SugarSyncProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.SugarSync);

    private readonly SugarSyncEndpoints _endpoints;

    /// <summary>Creates the factory for the service's public hosts.</summary>
    public SugarSyncProviderFactory()
        : this(SugarSyncEndpoints.Default)
    {
    }

    /// <summary>Creates a factory whose providers talk to other addresses (tests).</summary>
    internal SugarSyncProviderFactory(SugarSyncEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.SugarSync;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new SugarSyncStorageProvider(context, _endpoints);
    }

    /// <summary>
    /// Signs in with the account's e-mail address and password (asking for them through the authorizer's
    /// prompt when the password is not stored), replaces the saved session with the new refresh token, and
    /// reads the account for display.
    /// </summary>
    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        cancellationToken.ThrowIfCancellationRequested();
        SugarSyncRegistration registration = SugarSyncRegistration.From(context);
        _ = context.GetRequired(FieldKeys.UserName);
        ILogger logger = context.CreateLogger(SugarSyncConstants.LogCategory);
        SugarSyncHttp http = SugarSyncHttp.Create(context, _endpoints, logger);
        await using (http.ConfigureAwait(false))
        {
            using var authenticator = new SugarSyncAuthenticator(http, context, registration, logger) { InteractivePrompt = authorizer.Prompt };
            SugarSyncAccessToken token = await authenticator.SignInWithPasswordAsync(cancellationToken).ConfigureAwait(false);

            AccountInfo? account = null;
            try
            {
                const string Operation = "Reading the signed-in account";
                var client = new SugarSyncClient(http, authenticator);
                XDocument document = await client.GetXmlAsync(
                    new SugarSyncRequest { Method = HttpMethod.Get, Uri = _endpoints.Resolve(token.UserPath), Operation = Operation },
                    cancellationToken).ConfigureAwait(false);
                account = SugarSyncStorageProvider.ToAccount(SugarSyncXml.ReadUser(document, Operation), token.UserPath);
            }
            catch (StorageException exception)
            {
                // The sign-in itself succeeded and the session is stored; the account shows after the first connect.
                SugarSyncLog.AccountAfterSignInFailed(logger, exception.Kind);
            }

            return new AuthorizationResult { Account = account };
        }
    }

    /// <summary>The service's web interface with the account name; the drive has no address of its own.</summary>
    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? user = context.GetString(FieldKeys.UserName);
        return new EndpointSummary(user is null ? _endpoints.Web.Host : user + " - " + _endpoints.Web.Host, _endpoints.Web);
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

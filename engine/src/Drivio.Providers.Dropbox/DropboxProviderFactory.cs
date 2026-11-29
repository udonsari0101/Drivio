using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Dropbox"/>: Dropbox personal accounts and
/// team spaces, through the Dropbox HTTP API v2.
/// </summary>
/// <remarks>
/// <para>
/// Two catalogue entries share the implementation. The personal entry mounts the account's home namespace
/// (for a team member: the member folder). The team entry (<see cref="PresetKeys.TeamSpace"/>) mounts the
/// account's root namespace, where the team folders sit next to the member folder; for an account without a
/// team space both are the same.
/// </para>
/// <para>
/// Sign-in is the browser consent of the service with PKCE and a loopback redirect, through the user's own
/// application registration (<see cref="ProviderContext.Application"/>); nothing is embedded. The entries
/// have no connection field, so there is nothing to load or browse for the form.
/// </para>
/// </remarks>
public sealed class DropboxProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Dropbox);

    private readonly DropboxEndpoints _endpoints;
    private readonly DropboxTuning _tuning;

    /// <summary>Creates the factory for the service's public hosts.</summary>
    public DropboxProviderFactory()
        : this(DropboxEndpoints.Production, DropboxTuning.Default)
    {
    }

    /// <summary>Creates a factory whose providers talk to other addresses with other sizes (tests).</summary>
    internal DropboxProviderFactory(DropboxEndpoints endpoints, DropboxTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(tuning);
        _endpoints = endpoints;
        _tuning = tuning;
    }

    /// <inheritdoc />
    public string Family => ProviderFamilies.Dropbox;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new DropboxStorageProvider(context, _endpoints, _tuning);
    }

    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        await OAuthSignIn.AuthorizeAsync(context, authorizer, _endpoints.OAuth, null, cancellationToken).ConfigureAwait(false);

        // The account is shown on the drive; the sign-in itself is complete whether or not it can be read now.
        ILogger logger = context.CreateLogger(DropboxConstants.LogCategory + ".signin");
        try
        {
            DropboxApi api = new(context, _endpoints, logger);
            await using (api.ConfigureAwait(false))
            {
                JsonElement document = await api.CallAsync("users/get_current_account", null, "Reading the account", null, cancellationToken).ConfigureAwait(false);
                return new AuthorizationResult { Account = DropboxAccount.Read(document).ToAccountInfo() };
            }
        }
        catch (StorageException exception) when (!cancellationToken.IsCancellationRequested)
        {
            DropboxLog.AccountAfterSignInFailed(logger, exception.Kind, exception);
            return new AuthorizationResult();
        }
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        Uri web = _endpoints.Web;
        return new EndpointSummary(web.Host + web.AbsolutePath, web);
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

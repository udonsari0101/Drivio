using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.Premiumize.Api;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Premiumize"/>: Premiumize.me, through its
/// REST API.
/// </summary>
/// <remarks>
/// <para>
/// The storage kind is hidden from the gallery (STO-014) but complete: the whole account's cloud storage is
/// mounted, with no connection field. The account signs in through the browser (<see cref="AuthorizeAsync"/>):
/// the authorisation-code flow with PKCE of a public client, as the service documents it, with the user's own
/// application registration (<see cref="ApplicationKeys.Premiumize"/>: the client id, and a secret only for a
/// registration of the server-side kind; nothing built in), a loopback redirect on the registration's fixed
/// port, and the token stored in the drive's secrets. The service issues no refresh token: when the access
/// token expires, the drive asks for a new sign-in.
/// </para>
/// <para>Stateless and thread-safe.</para>
/// </remarks>
public sealed class PremiumizeProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Premiumize);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Premiumize;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new PremiumizeStorageProvider(context);
    }

    /// <summary>
    /// Runs the browser sign-in and stores the token in the drive's secrets, then reads the signed-in account
    /// for display (a failure of that last read does not undo the sign-in).
    /// </summary>
    /// <param name="context">The drive (or the draft being added); <see cref="ProviderContext.Application"/> carries the user's registration.</param>
    /// <param name="authorizer">The application's interactive side.</param>
    /// <param name="cancellationToken">Cancels the sign-in and releases the listener.</param>
    /// <returns>The account and, as a setting, its name (<see cref="FieldKeys.AccountName"/>).</returns>
    /// <exception cref="StorageException">The kinds of <see cref="OAuthSignIn.AuthorizeAsync"/>.</exception>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        PremiumizeEndpoints endpoints = PremiumizeEndpoints.For(context);
        await OAuthSignIn.AuthorizeAsync(context, authorizer, endpoints.OAuth, null, cancellationToken).ConfigureAwait(false);

        ILogger logger = context.CreateLogger(PremiumizeConstants.LogCategory);
        AccountInfo? account = null;
        try
        {
            OAuthSession session = OAuthSession.Create(context, endpoints.OAuth);
            await using (session.ConfigureAwait(false))
            {
                // A short-lived API over the session's own pipelines; the sign-in never uploads.
                var api = new PremiumizeApi(endpoints, session.Http, session.AnonymousHttp, session.AnonymousHttp, session.Tokens, context.Timeouts.Request, context.Clock, logger);
                account = (await api.GetAccountAsync(cancellationToken).ConfigureAwait(false)).ToAccountInfo();
            }
        }
        catch (StorageException exception)
        {
            // The sign-in itself succeeded and the token is stored; the account is read again at connect.
            PremiumizeLog.AccountAfterSignInFailed(logger, exception.Kind, exception);
        }

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (account is not null)
        {
            settings[FieldKeys.AccountName] = account.DisplayName;
        }

        return new AuthorizationResult { Account = account, Settings = new ReadOnlyDictionary<string, string>(settings) };
    }

    /// <summary>The account (when known) and the service's web address, without credentials.</summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? account = context.GetString(FieldKeys.AccountName);
        return new EndpointSummary(account is null ? "Premiumize.me" : account + " - Premiumize.me", PremiumizeConstants.WebUri);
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

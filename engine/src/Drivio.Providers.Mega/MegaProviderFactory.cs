using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Session;

namespace Drivio.Providers.Mega;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Mega"/>: MEGA, a service with client-side encryption.
/// </summary>
/// <remarks>
/// <para>
/// The storage kind signs in with the account's e-mail address and password typed into the form; an account
/// with two-factor authentication is asked for its code through the prompt channel. The resulting session is
/// stored with the drive and resumed by later connects, so the password is needed again only when the
/// service no longer accepts the session. The whole cloud drive of the account is mounted.
/// </para>
/// <para>
/// The command interface is <c>https://g.api.mega.co.nz/</c>; a catalogue entry may name another one in its
/// preset (<see cref="PresetKeys.ApiEndpoint"/>), which is how tests point the provider at a local fake.
/// </para>
/// </remarks>
public sealed class MegaProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Mega);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Mega;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new MegaStorageProvider(context);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="AuthorizationState.Authorized"/> when a session of the account the form names is stored;
    /// otherwise <see cref="AuthorizationState.NotRequired"/>: the credentials come from the form (or, for
    /// "sign in on each connection", from the prompt at connect).
    /// </remarks>
    public AuthorizationState GetAuthorizationState(ProviderContext context)
    {
        CheckFamily(context);
        string? email = MegaSignIn.NormalizeEmail(context.GetString(FieldKeys.UserName));
        return MegaSession.TryParseStored(context.GetSecret(ProviderSecretKeys.Session), out MegaSession.StoredSession? stored)
            && (email is null || string.Equals(email, stored.Email, StringComparison.Ordinal))
                ? AuthorizationState.Authorized
                : AuthorizationState.NotRequired;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Signs in afresh with the form's e-mail address and password (asking for the two-factor code through
    /// <see cref="IInteractiveAuthorizer.Prompt"/> when the account has one), stores the session in place of
    /// any earlier one, and reports the account.
    /// </remarks>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        ILogger logger = context.CreateLogger(MegaConstants.LogCategory);
        using MegaHttp http = MegaHttp.Create(context);
        var api = new MegaApi(http, MegaStorageProvider.ApiEndpoint(context), context.Clock, logger);
        (MegaSession session, _) = await MegaSignIn.SignInAsync(api, context, authorizer.Prompt, useStoredSession: false, logger, cancellationToken).ConfigureAwait(false);
        return new AuthorizationResult
        {
            Account = new AccountInfo
            {
                Id = session.UserHandle,
                DisplayName = session.Email.Length > 0 ? session.Email : "MEGA",
                Email = session.Email.Length > 0 ? session.Email : null,
            },
        };
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        string? email = context.GetString(FieldKeys.UserName);
        return new EndpointSummary(email is null ? "MEGA" : email + " - MEGA", MegaConstants.WebUri);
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

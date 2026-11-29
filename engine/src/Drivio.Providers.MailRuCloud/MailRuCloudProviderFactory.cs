using System.Collections.ObjectModel;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.MailRuCloud"/>: Mail.ru Cloud, through the
/// service's web API.
/// </summary>
/// <remarks>
/// <para>
/// The account signs in with the e-mail address and password typed into the form. Accounts with two-step
/// verification are asked for the code through the prompt channel - during <see cref="AuthorizeAsync"/> (the
/// sign-in the application runs when the drive is added or signed in again) or, when a stored session is no
/// longer accepted, during a connect that has a prompt channel. The resulting session is stored with the
/// drive, so that later connections need neither the password nor a code. When the user's settings supply an
/// application registration (a client id), the provider signs in at the service's token endpoint instead,
/// which also accepts the application passwords the service issues for third-party programs.
/// </para>
/// <para>Stateless and thread-safe.</para>
/// </remarks>
public sealed class MailRuCloudProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.MailRuCloud);

    /// <inheritdoc />
    public string Family => ProviderFamilies.MailRuCloud;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new MailRuStorageProvider(context);
    }

    /// <summary>
    /// Signs in afresh with the form's e-mail address and password, asking for a second-step code through the
    /// authorizer's prompt when the account wants one, and stores the session in the drive's secrets (the
    /// one-time code itself is never stored). Then reads the account for display.
    /// </summary>
    /// <param name="context">The drive, or the draft being added.</param>
    /// <param name="authorizer">The application's interactive side; its <see cref="IInteractiveAuthorizer.Prompt"/> is used.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> without an e-mail address,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when the service refuses the credentials or the code,
    /// <see cref="StorageErrorKind.AuthenticationCanceled"/> when the prompt is cancelled, or a connection-level kind.
    /// </exception>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        cancellationToken.ThrowIfCancellationRequested();
        var provider = new MailRuStorageProvider(context);
        await using (provider.ConfigureAwait(false))
        {
            AccountInfo account = await provider.SignInAsync(authorizer.Prompt, cancellationToken).ConfigureAwait(false);
            return new AuthorizationResult
            {
                Account = account,
                Settings = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [FieldKeys.AccountName] = account.DisplayName,
                }),
            };
        }
    }

    /// <summary>The service's web address, without credentials.</summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        try
        {
            Uri web = MailRuEndpoints.For(context).Cloud;
            return new EndpointSummary(web.Host, web);
        }
        catch (StorageException)
        {
            return null;
        }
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

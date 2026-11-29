using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Filen;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Filen"/>: Filen, a service with client-side encryption.
/// </summary>
/// <remarks>
/// <para>
/// The account signs in with the e-mail address and password of the form; an account with a second factor is
/// asked for its code through the prompt channel. The sign-in can run ahead of the first connection
/// (<see cref="AuthorizeAsync"/>, with the application's prompt) or inside it (with the connection's prompt); either
/// way the resulting session is stored with the drive's secrets, so later connections ask for nothing.
/// </para>
/// <para>
/// The service's hosts are data (<see cref="FilenEndpoints"/>): the gateway, ingest and egest hosts of its public
/// documentation, replaceable through the catalogue entry's preset. Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class FilenProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Filen);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Filen;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new FilenStorageProvider(context);
    }

    /// <summary>
    /// Signs in with the form's e-mail address and password, asks for the two-factor code through
    /// <see cref="IInteractiveAuthorizer.Prompt"/> when the account has one, and stores the session with the drive.
    /// </summary>
    /// <param name="context">The drive (or the draft being added).</param>
    /// <param name="authorizer">The application's interactive side.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (no e-mail address), <see cref="StorageErrorKind.AuthenticationRequired"/>
    /// (no password, wrong password or code), <see cref="StorageErrorKind.AuthenticationCanceled"/>, or a connection-level kind.
    /// </exception>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        cancellationToken.ThrowIfCancellationRequested();
        string email = context.GetRequired(FieldKeys.UserName);
        string password = context.GetSecret(FieldKeys.Password)
            ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, "No password is stored for the Filen account.") { SettingKey = FieldKeys.Password };

        ILogger logger = context.CreateLogger(FilenLog.Category);
        using HttpClient http = ProviderHttp.CreateClient(context);
        var api = new FilenApi(http, FilenEndpoints.For(context), logger, context.Clock);
        FilenSession session = await FilenSignIn.SignInAsync(api, email, password, authorizer.Prompt, logger, cancellationToken).ConfigureAwait(false);
        FilenSignIn.Save(context.Secrets, session);

        AccountInfo account;
        try
        {
            account = FilenStorageProvider.ToAccount(await FilenStorageProvider.GetUserAsync(api, cancellationToken).ConfigureAwait(false), session);
        }
        catch (StorageException exception) when (exception.IsTransient)
        {
            FilenLog.AccountAfterSignInFailed(logger, exception.Kind);
            account = new AccountInfo { DisplayName = session.Email, Email = session.Email };
        }

        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.AccountName] = account.DisplayName };
        return new AuthorizationResult { Account = account, Settings = new ReadOnlyDictionary<string, string>(settings) };
    }

    /// <summary>The gateway the drive talks to and the account it signs in with; no credentials.</summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        try
        {
            string host = FilenEndpoints.For(context).Gateway.Current.Host;
            string? email = context.GetString(FieldKeys.UserName);
            return new EndpointSummary(email is null ? host : email + " @ " + host);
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

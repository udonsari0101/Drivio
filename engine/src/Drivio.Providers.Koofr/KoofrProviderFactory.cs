using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.Koofr"/>: Koofr, through its REST API v2.
/// </summary>
/// <remarks>
/// <para>
/// The account signs in through the browser (<see cref="AuthorizeAsync"/>): the authorisation-code flow of
/// the shared OAuth helpers with the user's own application registration (client id and secret, entered in
/// the settings; nothing is built in), a loopback redirect on the registration's fixed port, and the tokens
/// stored in the drive's secrets. The provider refreshes them itself.
/// </para>
/// <para>
/// The places of the account (Koofr "mounts": its own storage, linked accounts, shared folders) are a remote
/// list for the setting <see cref="KoofrSettingKeys.Mount"/> (<see cref="ListChoicesAsync"/>); without that
/// setting a drive shows every place as a top-level folder. Stateless and thread-safe.
/// </para>
/// </remarks>
public sealed class KoofrProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.Koofr);

    /// <inheritdoc />
    public string Family => ProviderFamilies.Koofr;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new KoofrStorageProvider(context);
    }

    /// <summary>
    /// Runs the browser sign-in and stores the tokens in the drive's secrets, then reads the signed-in account
    /// for display (a failure of that last read that may pass does not undo the sign-in).
    /// </summary>
    /// <param name="context">The drive (or the draft being added); <see cref="ProviderContext.Application"/> carries the user's registration.</param>
    /// <param name="authorizer">The application's interactive side.</param>
    /// <param name="cancellationToken">Cancels the sign-in and releases the listener.</param>
    /// <exception cref="StorageException">The kinds of <see cref="OAuthSignIn.AuthorizeAsync"/>.</exception>
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        KoofrEndpoints endpoints = KoofrEndpoints.For(context);
        await OAuthSignIn.AuthorizeAsync(context, authorizer, endpoints.OAuth, null, cancellationToken).ConfigureAwait(false);

        ILogger logger = context.CreateLogger(KoofrLog.Category);
        AccountInfo? account = null;
        try
        {
            account = await WithApiAsync(
                context,
                endpoints,
                async (api, token) => KoofrStorageProvider.ToAccount(await api.GetUserAsync(token).ConfigureAwait(false)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.IsTransient)
        {
            KoofrLog.AccountAfterSignInFailed(logger, exception.Kind);
        }

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (account is not null)
        {
            settings[FieldKeys.AccountName] = account.DisplayName;
        }

        return new AuthorizationResult { Account = account, Settings = new ReadOnlyDictionary<string, string>(settings) };
    }

    /// <summary>
    /// Loads the places of the signed-in account for <see cref="KoofrSettingKeys.Mount"/>: the account's own
    /// storage first, then the others by name. The value is the mount id, the label the folder name the drive
    /// would show, the detail the kind of place.
    /// </summary>
    /// <param name="context">The form's current values and secrets (the tokens of the sign-in).</param>
    /// <param name="fieldKey"><see cref="KoofrSettingKeys.Mount"/>; any other key is not supported.</param>
    /// <param name="request">Not used: the list is complete in one page.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> for another field, <see cref="StorageErrorKind.AuthenticationRequired"/>
    /// before the sign-in, or a connection-level kind.
    /// </exception>
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        if (!string.Equals(fieldKey, KoofrSettingKeys.Mount, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " for '" + fieldKey + "'");
        }

        cancellationToken.ThrowIfCancellationRequested();
        KoofrEndpoints endpoints = KoofrEndpoints.For(context);
        KoofrPlaces places = await WithApiAsync(
            context,
            endpoints,
            async (api, token) => KoofrPlaces.From(await api.GetMountsAsync(token).ConfigureAwait(false), context.Clock.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);

        var choices = new List<RemoteChoice>(places.Ordered.Count);
        foreach (KoofrPlace place in places.Ordered)
        {
            choices.Add(new RemoteChoice { Value = place.Id, Label = place.DisplayName, Detail = Describe(place) });
            request?.Progress?.Report(choices.Count);
        }

        return new RemoteChoiceList(choices);
    }

    /// <summary>The service's web address, without credentials.</summary>
    /// <param name="context">The form's current values.</param>
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        try
        {
            Uri web = KoofrEndpoints.For(context).Base;
            return new EndpointSummary(web.Host, web);
        }
        catch (StorageException)
        {
            return null;
        }
    }

    private static string Describe(KoofrPlace place)
    {
        if (place.IsPrimary)
        {
            return "koofr";
        }

        if (place.Mount.IsShared)
        {
            return "shared";
        }

        return place.Mount.Origin ?? place.Mount.Type ?? "place";
    }

    /// <summary>Runs one call against the API with a short-lived session of the context's tokens.</summary>
    private static async Task<T> WithApiAsync<T>(ProviderContext context, KoofrEndpoints endpoints, Func<KoofrApi, CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        OAuthSession session = OAuthSession.Create(context, endpoints.OAuth);
        await using (session.ConfigureAwait(false))
        {
            // Form interactions never upload; the upload pipeline is the session's own.
            var api = new KoofrApi(session.Http, session.Http, endpoints, context.CreateLogger(KoofrLog.Category), context.Clock, context.Timeouts.Request);
            return await call(api, cancellationToken).ConfigureAwait(false);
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

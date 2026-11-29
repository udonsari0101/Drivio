using Drivio.Core.Storage;

namespace Drivio.Core.Providers;

/// <summary>
/// Builds providers of one family and answers the questions the add / edit form has before a drive exists:
/// sign in, load a remote list, browse remote folders, test the connection.
/// </summary>
/// <remarks>
/// <para>
/// One factory serves one provider family (<see cref="Family"/>) and with it every catalogue entry of that
/// family: the WebDAV factory serves the generic entry and every NAS preset, the S3 factory every
/// S3-compatible vendor. Which entry is meant is told by <see cref="ProviderContext.Descriptor"/>.
/// </para>
/// <para>
/// Factories are stateless singletons and safe for concurrent use. Apart from <see cref="Create"/>,
/// <see cref="GetAuthorizationState"/>, <see cref="Validate"/> and <see cref="DescribeEndpoint"/>, which
/// perform no I/O, every member may talk to the service. Failures are <see cref="StorageException"/>s carried
/// by the returned task, cancellation is an <see cref="OperationCanceledException"/>.
/// </para>
/// </remarks>
public interface IProviderFactory
{
    /// <summary>Key of the provider family this factory serves (see <see cref="ProviderFamilies"/>).</summary>
    string Family { get; }

    /// <summary>
    /// The storage kinds this factory can build providers for. The default is every catalogue entry of
    /// <see cref="Family"/> that is implementable; a factory overrides it only to serve fewer of them (a
    /// family whose kinds arrive release by release). The entries are the catalogue's own descriptors,
    /// unchanged - a subset of <see cref="StorageCatalog.GetImplementableByFamily"/> - because the form is
    /// rendered from the catalogue in a process that never sees the factory
    /// (<see cref="ProviderRegistry"/> checks this). The list is constant for the lifetime of the process.
    /// </summary>
    IReadOnlyList<ProviderDescriptor> Descriptors => StorageCatalog.GetImplementableByFamily(Family);

    /// <summary>
    /// Creates an unconnected provider for the drive described by <paramref name="context"/>. Performs no I/O
    /// and does not validate the settings; problems surface in <see cref="IStorageProvider.ConnectAsync"/>.
    /// The caller owns the provider and disposes it.
    /// </summary>
    /// <exception cref="ArgumentException">The context's descriptor does not belong to this factory's family.</exception>
    IStorageProvider Create(ProviderContext context);

    /// <summary>
    /// Whether the drive has what it needs to connect without the user. Pure: looks at the settings and the
    /// secret store only. The default answers for browser sign-in kinds from the stored tokens and says
    /// <see cref="AuthorizationState.NotRequired"/> for every other kind.
    /// </summary>
    AuthorizationState GetAuthorizationState(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Descriptor.UsesBrowserSignIn)
        {
            return AuthorizationState.NotRequired;
        }

        return OAuthToken.Load(context.Secrets) is null ? AuthorizationState.Required : AuthorizationState.Authorized;
    }

    /// <summary>
    /// Runs the interactive sign-in of the storage kind and stores what it yields - tokens, session data,
    /// cookies - through <see cref="ProviderContext.Secrets"/>, replacing earlier values.
    /// </summary>
    /// <remarks>
    /// Kinds with <see cref="ProviderAuthStyles.Browser"/> open the system browser through
    /// <see cref="IInteractiveAuthorizer.AuthorizeInBrowserAsync"/> (authorisation-code flow with PKCE, client
    /// id and secret from <see cref="ProviderContext.Application"/>); kinds with
    /// <see cref="ProviderAuthStyles.EmbeddedBrowser"/> use the embedded window; kinds that sign in with typed
    /// credentials may use this step to obtain a second factor through <see cref="IInteractiveAuthorizer.Prompt"/>
    /// and to save the resulting session. Kinds that need none of this complete at once with
    /// <see cref="AuthorizationResult.NotRequired"/> (the default).
    /// </remarks>
    /// <param name="context">The drive being signed in.</param>
    /// <param name="authorizer">The application's interactive side.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationCanceled"/>, <see cref="StorageErrorKind.Timeout"/>,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (the service refused),
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (application registration missing or wrong),
    /// <see cref="StorageErrorKind.InteractionRequired"/>, or a connection-level kind.
    /// </exception>
    Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken) =>
        Task.FromResult(AuthorizationResult.NotRequired);

    /// <summary>
    /// Loads the entries of a <see cref="ProviderFieldKind.RemoteChoice"/> field from the service, using the
    /// values currently in the form (buckets for the typed keys, sites of the signed-in account, ...).
    /// </summary>
    /// <param name="context">The form's current values and secrets.</param>
    /// <param name="fieldKey">The <see cref="ProviderField.Key"/> of the field to load.</param>
    /// <param name="request">Paging, search text and progress; <c>null</c> for the first page without filter.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <returns>The entries in display order. An empty list is a valid answer.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> for a field this factory does not load (the default),
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> when a field named in <see cref="ProviderField.DependsOn"/> is missing or wrong,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when the user has to sign in first,
    /// <see cref="StorageErrorKind.AccessDenied"/> when the credentials may not list (the form then offers manual entry where the field has it),
    /// or a connection-level kind.
    /// </exception>
    Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken) =>
        Task.FromException<RemoteChoiceList>(StorageException.NotSupported(nameof(ListChoicesAsync)));

    /// <summary>
    /// Lists the sub-folders of one folder for the remote folder browser of a
    /// <see cref="ProviderFieldKind.RemoteFolder"/> field.
    /// </summary>
    /// <param name="context">The form's current values and secrets.</param>
    /// <param name="request">Field, source tab, folder and paging.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> for a field this factory does not browse (the default),
    /// <see cref="StorageErrorKind.AuthenticationRequired"/>, <see cref="StorageErrorKind.NotFound"/> (folder gone),
    /// or a connection-level kind.
    /// </exception>
    Task<RemoteFolderPage> BrowseAsync(ProviderContext context, RemoteFolderRequest request, CancellationToken cancellationToken) =>
        Task.FromException<RemoteFolderPage>(StorageException.NotSupported(nameof(BrowseAsync)));

    /// <summary>
    /// Turns a pasted folder link (an address copied from the service's web interface) into a folder
    /// reference, for the link tab of the remote folder browser.
    /// </summary>
    /// <param name="context">The form's current values and secrets.</param>
    /// <param name="fieldKey">The <see cref="ProviderField.Key"/> of the remote-folder field.</param>
    /// <param name="link">The text the user pasted.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> (the default), <see cref="StorageErrorKind.InvalidConfiguration"/>
    /// when the text is not a folder link of this service, <see cref="StorageErrorKind.NotFound"/> or
    /// <see cref="StorageErrorKind.AccessDenied"/> when the folder cannot be opened with the signed-in account,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/>, or a connection-level kind.
    /// </exception>
    Task<RemoteFolderLink> ResolveFolderLinkAsync(ProviderContext context, string fieldKey, string link, CancellationToken cancellationToken) =>
        Task.FromException<RemoteFolderLink>(StorageException.NotSupported(nameof(ResolveFolderLinkAsync)));

    /// <summary>
    /// Checks endpoint, credentials and configured root without mounting anything: creates a provider,
    /// connects it, reads the root, the account and the space, and disposes it again.
    /// </summary>
    /// <returns>
    /// The outcome. Failures of the store are returned as <see cref="ProviderTestResult.Error"/>, never thrown;
    /// only cancellation propagates as <see cref="OperationCanceledException"/>.
    /// </returns>
    async Task<ProviderTestResult> TestAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            IStorageProvider provider = Create(context);
            await using (provider.ConfigureAwait(false))
            {
                await provider.ConnectAsync(cancellationToken).ConfigureAwait(false);
                StorageItem root = await provider.GetRootAsync(cancellationToken).ConfigureAwait(false);
                AccountInfo? account = await provider.GetAccountAsync(cancellationToken).ConfigureAwait(false);
                SpaceInfo? space = await provider.GetSpaceAsync(cancellationToken).ConfigureAwait(false);
                return new ProviderTestResult
                {
                    Success = true,
                    Info = provider.Info,
                    Root = root,
                    Account = account,
                    Space = space,
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new ProviderTestResult { Success = false, Error = StorageError.FromException(exception) };
        }
    }

    /// <summary>
    /// Validates the form values of a drive. The default applies the metadata rules of
    /// <see cref="ProviderForm.Validate"/> to the descriptor's fields and the context's
    /// <see cref="ProviderContext.EffectiveSettings"/>, counting secrets that are already stored as present; a
    /// factory overrides it to add rules that span several fields. Pure: no I/O.
    /// </summary>
    ProviderValidationResult Validate(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (ProviderField field in context.Descriptor.Fields)
        {
            if (field.IsSecret && context.Secrets.Contains(field.Key))
            {
                stored.Add(field.Key);
            }
        }

        return ProviderForm.Validate(context.Descriptor.Fields, context.EffectiveSettings, stored);
    }

    /// <summary>
    /// Describes where the drive points, for the form's address preview, the drive card and "copy address":
    /// a server address for protocol kinds, an endpoint and bucket for object stores, the account's web
    /// address for cloud kinds. Pure; <c>null</c> (the default) when there is nothing meaningful to show or
    /// the settings are still incomplete.
    /// </summary>
    EndpointSummary? DescribeEndpoint(ProviderContext context) => null;
}

/// <summary>Whether a drive can connect without interactive sign-in.</summary>
public enum AuthorizationState
{
    /// <summary>The storage kind has no interactive sign-in; credentials come from the form.</summary>
    NotRequired = 0,

    /// <summary>The user has to sign in before the drive can connect (nothing stored yet, or stored tokens were removed).</summary>
    Required = 1,

    /// <summary>Tokens or a session are stored. They may still turn out to be revoked when connecting.</summary>
    Authorized = 2,
}

/// <summary>The outcome of an interactive sign-in.</summary>
public sealed record AuthorizationResult
{
    /// <summary>The result of a storage kind that has nothing to sign in interactively.</summary>
    public static AuthorizationResult NotRequired { get; } = new();

    /// <summary>The account that signed in, for display on the drive; <c>null</c> when the service does not tell or nothing was signed in.</summary>
    public AccountInfo? Account { get; init; }

    /// <summary>
    /// Non-secret values the sign-in determined and the caller merges into the drive's settings (for example
    /// the regional API host of the account). Empty for most kinds.
    /// </summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } =
        System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>Paging, filter and progress of <see cref="IProviderFactory.ListChoicesAsync"/>.</summary>
public sealed record RemoteChoiceRequest
{
    /// <summary>Resumes after the page that returned this token; <c>null</c> for the first page.</summary>
    public string? ContinuationToken { get; init; }

    /// <summary>Text the user typed to narrow the list, for services that search on the server; <c>null</c> for no filter.</summary>
    public string? SearchText { get; init; }

    /// <summary>
    /// Receives the number of entries found so far while a slow load is running (sweeps over many regions);
    /// drives the counter next to the refresh button. May be <c>null</c>. Called on arbitrary threads.
    /// </summary>
    public IProgress<int>? Progress { get; init; }
}

/// <summary>One entry of a remote choice list.</summary>
public sealed record RemoteChoice
{
    /// <summary>The value stored for the field when the entry is picked (bucket name, site id, project id).</summary>
    public required string Value { get; init; }

    /// <summary>The text to show; stored under <see cref="ProviderField.DisplayValueKey"/>. Comes from the service, not translated.</summary>
    public required string Label { get; init; }

    /// <summary>Secondary text from the service (region, address, owner); <c>null</c> for none.</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// Further settings to store when the entry is picked, keyed by settings key - what the service revealed
    /// about the entry and the provider needs later (the bucket's region and endpoint, the site's address).
    /// </summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } =
        System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>One page of a remote choice list.</summary>
/// <param name="Items">The entries, in display order.</param>
/// <param name="ContinuationToken">Token for the next page; <c>null</c> when the list is complete.</param>
public sealed record RemoteChoiceList(IReadOnlyList<RemoteChoice> Items, string? ContinuationToken = null)
{
    /// <summary>A complete list without entries.</summary>
    public static RemoteChoiceList Empty { get; } = new([]);
}

/// <summary>What to list in the remote folder browser.</summary>
public sealed record RemoteFolderRequest
{
    /// <summary>The <see cref="ProviderField.Key"/> of the remote-folder field.</summary>
    public required string FieldKey { get; init; }

    /// <summary>The <see cref="RemoteFolderSource.Key"/> of the selected tab.</summary>
    public required string Source { get; init; }

    /// <summary>The folder whose sub-folders are wanted; <c>null</c> for the top level of the tab.</summary>
    public RemoteFolderLink? Folder { get; init; }

    /// <summary>Resumes after the page that returned this token; <c>null</c> for the first page.</summary>
    public string? ContinuationToken { get; init; }
}

/// <summary>One row of the remote folder browser.</summary>
public sealed record RemoteFolderEntry
{
    /// <summary>The folder; this is what becomes the field's value when the user accepts it.</summary>
    public required RemoteFolderLink Link { get; init; }

    /// <summary>Owner of the folder as the service reports it; <c>null</c> when unknown.</summary>
    public string? Owner { get; init; }

    /// <summary>Last modification time (UTC); <c>null</c> when unknown.</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>Whether the folder can be entered (it may hold sub-folders); <c>false</c> only when the service says it cannot.</summary>
    public bool CanEnter { get; init; } = true;

    /// <summary>Whether the folder can be chosen as the drive's root; <c>false</c> for pure containers such as the list of shared drives itself.</summary>
    public bool CanSelect { get; init; } = true;
}

/// <summary>One page of the remote folder browser.</summary>
/// <param name="Folders">The sub-folders, in the service's order.</param>
/// <param name="ContinuationToken">Token for the next page; <c>null</c> on the last page.</param>
public sealed record RemoteFolderPage(IReadOnlyList<RemoteFolderEntry> Folders, string? ContinuationToken = null)
{
    /// <summary>A last page without folders.</summary>
    public static RemoteFolderPage Empty { get; } = new([]);
}

/// <summary>The outcome of <see cref="IProviderFactory.TestAsync"/>.</summary>
public sealed record ProviderTestResult
{
    /// <summary>Whether the store could be reached, signed in to and its root read.</summary>
    public required bool Success { get; init; }

    /// <summary>Why the test failed; <c>null</c> on success.</summary>
    public StorageError? Error { get; init; }

    /// <summary>Capabilities and limits of the connection that was made; <c>null</c> on failure.</summary>
    public ProviderInfo? Info { get; init; }

    /// <summary>The root that was read; <c>null</c> on failure.</summary>
    public StorageItem? Root { get; init; }

    /// <summary>The signed-in account, when the store reports one.</summary>
    public AccountInfo? Account { get; init; }

    /// <summary>Space accounting, when the store reports it.</summary>
    public SpaceInfo? Space { get; init; }
}

/// <summary>A one-line description of where a drive points.</summary>
/// <param name="DisplayText">The text to show: an address such as <c>https://nas.example.net:5006/share</c> or an endpoint with bucket. Contains no credentials.</param>
/// <param name="BrowserUri">An address that can be opened in a browser to see the same place; <c>null</c> when there is none.</param>
public sealed record EndpointSummary(string DisplayText, Uri? BrowserUri = null);

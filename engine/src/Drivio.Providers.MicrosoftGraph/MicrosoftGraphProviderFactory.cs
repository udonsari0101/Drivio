using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The factory of the provider family <see cref="ProviderFamilies.MicrosoftGraph"/>: Microsoft Graph drive items: OneDrive, OneDrive for work or school and SharePoint, with their national clouds.
/// </summary>
/// <remarks>
/// <para>
/// One implementation serves every catalogue entry of the family: the entry's preset names the national cloud
/// (global or China), the kind of account and whether a drive or a SharePoint site is mounted. OneDrive entries
/// mount the account's files, the items shared with the account, or a folder picked in the folder browser
/// (also through a pasted sharing link); the legacy "shared" entries always mount the shared items. SharePoint
/// entries mount a site, whose document libraries appear as folders.
/// </para>
/// <para>
/// Sign-in is the browser consent of <see cref="OAuthSignIn"/> with the user's own application registration
/// (<see cref="ProviderContext.Application"/>); nothing is embedded.
/// </para>
/// </remarks>
public sealed class MicrosoftGraphProviderFactory : IProviderFactory
{
    /// <summary>
    /// Whether this package contains a working provider. <c>false</c> marks the package as a stub: the
    /// composition root then leaves the factory out of the provider registry, the registry reports the
    /// family as not implemented, and no storage kind of the family is offered. Whoever implements the
    /// provider sets it to <c>true</c>.
    /// </summary>
    public const bool IsImplemented = true;

    private static readonly IReadOnlyList<ProviderDescriptor> FamilyDescriptors =
        StorageCatalog.GetImplementableByFamily(ProviderFamilies.MicrosoftGraph);

    private readonly GraphTestHooks? _hooks;

    /// <summary>Creates the factory.</summary>
    public MicrosoftGraphProviderFactory()
    {
    }

    /// <summary>Creates a factory whose providers use the given test switches.</summary>
    internal MicrosoftGraphProviderFactory(GraphTestHooks? hooks) => _hooks = hooks;

    /// <inheritdoc />
    public string Family => ProviderFamilies.MicrosoftGraph;

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors => FamilyDescriptors;

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        CheckFamily(context);
        return new GraphStorageProvider(context, _hooks);
    }

    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(ProviderContext context, IInteractiveAuthorizer authorizer, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        GraphEndpoints endpoints = GraphEndpoints.Resolve(context.Descriptor, _hooks);
        await OAuthSignIn.AuthorizeAsync(context, authorizer, endpoints.SignIn, null, cancellationToken).ConfigureAwait(false);

        // The account is read with the new tokens, for the drive's display; the sign-in stands without it.
        await using GraphFormSession form = GraphFormSession.Open(context, endpoints);
        try
        {
            AccountInfo account = await GraphStorageProvider.ReadAccountAsync(form.Client, cancellationToken).ConfigureAwait(false);
            return new AuthorizationResult
            {
                Account = account,
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { [FieldKeys.AccountName] = account.DisplayName }.AsReadOnly(),
            };
        }
        catch (StorageException exception) when (!cancellationToken.IsCancellationRequested)
        {
            GraphLog.AccountUnavailable(form.Logger, exception.Kind);
            return new AuthorizationResult();
        }
    }

    /// <inheritdoc />
    public async Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        GraphEndpoints endpoints = GraphEndpoints.Resolve(context.Descriptor, _hooks);
        if (!string.Equals(fieldKey, FieldKeys.Site, StringComparison.Ordinal) || !endpoints.MountsSite)
        {
            throw StorageException.NotSupported(nameof(ListChoicesAsync) + " " + fieldKey);
        }

        await using GraphFormSession form = GraphFormSession.Open(context, endpoints);
        return await GraphSiteChoices.ListAsync(form.Client, context, request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RemoteFolderPage> BrowseAsync(ProviderContext context, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(request);
        GraphEndpoints endpoints = GraphEndpoints.Resolve(context.Descriptor, _hooks);
        if (!string.Equals(request.FieldKey, FieldKeys.Folder, StringComparison.Ordinal) || endpoints.MountsSite)
        {
            throw StorageException.NotSupported(nameof(BrowseAsync) + " " + request.FieldKey);
        }

        await using GraphFormSession form = GraphFormSession.Open(context, endpoints);
        return await GraphFolderBrowser.BrowseAsync(form.Client, request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RemoteFolderLink> ResolveFolderLinkAsync(ProviderContext context, string fieldKey, string link, CancellationToken cancellationToken)
    {
        CheckFamily(context);
        ArgumentNullException.ThrowIfNull(fieldKey);
        ArgumentNullException.ThrowIfNull(link);
        GraphEndpoints endpoints = GraphEndpoints.Resolve(context.Descriptor, _hooks);
        if (!string.Equals(fieldKey, FieldKeys.Folder, StringComparison.Ordinal) || endpoints.MountsSite)
        {
            throw StorageException.NotSupported(nameof(ResolveFolderLinkAsync) + " " + fieldKey);
        }

        await using GraphFormSession form = GraphFormSession.Open(context, endpoints);
        return await GraphFolderBrowser.ResolveLinkAsync(form.Client, fieldKey, link, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public EndpointSummary? DescribeEndpoint(ProviderContext context)
    {
        CheckFamily(context);
        GraphEndpoints endpoints;
        try
        {
            endpoints = GraphEndpoints.Resolve(context.Descriptor, _hooks);
        }
        catch (StorageException)
        {
            return null;
        }

        if (endpoints.MountsSite)
        {
            if (string.Equals(context.GetString(FieldKeys.SiteScope), ChoiceValues.SiteScopeUrl, StringComparison.Ordinal)
                && GraphJson.TryUri(context.GetString(FieldKeys.SiteUrl)) is { } siteUrl)
            {
                return new EndpointSummary(siteUrl.AbsoluteUri, siteUrl);
            }

            string? site = context.GetString(FieldKeys.Site + ProviderField.DisplayValueSuffix) ?? context.GetString(FieldKeys.Site);
            return site is null ? null : new EndpointSummary(context.Descriptor.DisplayName + " - " + site);
        }

        if (string.Equals(context.GetString(FieldKeys.Location), ChoiceValues.LocationFolder, StringComparison.Ordinal))
        {
            RemoteFolderLink? folder = context.GetFolder(FieldKeys.Folder);
            return folder is null
                ? null
                : new EndpointSummary(context.Descriptor.DisplayName + " - " + folder.Name, GraphJson.TryUri(folder.WebUrl));
        }

        string owner = context.GetString(FieldKeys.AccountName) ?? endpoints.ApiBase.Host;
        return new EndpointSummary(context.Descriptor.DisplayName + " - " + owner);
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

/// <summary>A short-lived session for what the form asks before a drive exists: site lists, folder browsing, links.</summary>
internal sealed class GraphFormSession : IAsyncDisposable
{
    private readonly OAuthSession _session;

    private GraphFormSession(OAuthSession session, GraphClient client, ILogger logger)
    {
        _session = session;
        Client = client;
        Logger = logger;
    }

    /// <summary>The request client.</summary>
    public GraphClient Client { get; }

    /// <summary>The logger.</summary>
    public ILogger Logger { get; }

    /// <summary>Opens a session with the drive's stored tokens. Performs no I/O.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for an unusable proxy setting.</exception>
    public static GraphFormSession Open(ProviderContext context, GraphEndpoints endpoints)
    {
        ILogger logger = context.CreateLogger(GraphConstants.LogCategory + ".form");
        OAuthSession session = OAuthSession.Create(context, endpoints.SignIn);
        return new GraphFormSession(session, new GraphClient(session, endpoints.ApiBase, context.Clock, logger), logger);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _session.DisposeAsync();
}

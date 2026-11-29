using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// Consumer OneDrive restore uses Graph. SharePoint and business OneDrive list and restore only
/// recycle-bin entries whose original path belongs to the mounted library or folder.
/// </summary>
internal sealed class GraphTrashOperations : ITrashOperations
{
    private readonly GraphStorageProvider _provider;

    public GraphTrashOperations(GraphStorageProvider provider, bool personal)
    {
        _provider = provider;
        SupportedActions = provider.RequireConnection().Kind == GraphRootKind.SharedWithMe && !personal
            ? TrashActions.None
            : personal
            ? TrashActions.Restore | TrashActions.RestoreElsewhere
            : TrashActions.List | (provider.Context.ReadOnly ? TrashActions.None : TrashActions.Restore);
    }

    /// <inheritdoc />
    public TrashActions SupportedActions { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        GraphConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.Personal || connection.Kind == GraphRootKind.SharedWithMe)
        {
            throw StorageException.NotSupported("listing the recycle bin of this drive");
        }

        await foreach (TrashPage page in _provider.SharePointRest.ListTrashAsync(options, cancellationToken).ConfigureAwait(false))
        {
            yield return page;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        GraphConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (!SupportedActions.HasFlag(TrashActions.Restore))
        {
            throw StorageException.NotSupported("restoring from the recycle bin");
        }

        if (!connection.Personal)
        {
            return await _provider.SharePointRest.RestoreTrashAsync(trashedItem, options, cancellationToken).ConfigureAwait(false);
        }

        options ??= new RestoreOptions();
        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("restoring over an existing item");
        }

        GraphRef reference = GraphIds.Parse(trashedItem);
        var body = new JsonObject();
        if (options.Parent is { } parent)
        {
            body["parentReference"] = new JsonObject { ["id"] = GraphIds.Parse(parent).ItemId };
        }

        if (options.Name is { } name)
        {
            GraphStorageProvider.CheckName(name);
            body["name"] = name;
        }

        GraphClient client = _provider.Client;
        JsonElement answer = await client.SendJsonAsync(HttpMethod.Post, client.Resolve(reference.Path + "/restore"), body, "POST restore", trashedItem, cancellationToken).ConfigureAwait(false)
            ?? throw GraphJson.Malformed("restored item");
        return _provider.ReadAnswer(connection, answer, reference.DriveId);
    }

    /// <inheritdoc />
    public Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("deleting one item of the recycle bin"));

    /// <inheritdoc />
    public Task EmptyTrashAsync(CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("emptying the recycle bin"));
}

/// <summary>Versions of files: Graph v1.0 reads and restores; SharePoint REST deletes work or school versions.</summary>
internal sealed class GraphRevisionOperations : IRevisionOperations
{
    private readonly GraphStorageProvider _provider;

    public GraphRevisionOperations(GraphStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support => new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Download | RevisionActions.Restore
            | (_provider.RequireConnection().Personal || _provider.RequireConnection().Kind == GraphRootKind.SharedWithMe || _provider.Context.ReadOnly
                ? RevisionActions.None : RevisionActions.Delete | RevisionActions.DeleteAll),
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        GraphRef reference = RequireFile(item);
        GraphClient client = _provider.Client;
        Uri first;
        bool firstPage = continuationToken is null;
        if (continuationToken is not null)
        {
            first = GraphPaths.UnpackToken(continuationToken, item) is { } link && client.IsApiAddress(link)
                ? link
                : throw new StorageException(StorageErrorKind.Conflict, "The version listing cannot be resumed from this token.") { ItemId = item };
        }
        else
        {
            first = client.Resolve(reference.Path + "/versions");
        }

        await foreach ((IReadOnlyList<JsonElement> values, Uri? next) in client.GetPagesAsync(first, "GET versions", item, cancellationToken).ConfigureAwait(false))
        {
            var revisions = new List<Revision>(values.Count);
            foreach (JsonElement value in values)
            {
                bool current = firstPage && revisions.Count == 0;
                revisions.Add(new Revision
                {
                    Id = value.GetString("id") ?? throw GraphJson.Malformed("version"),
                    ModifiedUtc = value.GetTime("lastModifiedDateTime"),
                    Size = value.GetInt64("size"),
                    Author = value.GetIdentityName("lastModifiedBy"),
                    Label = value.GetObject("publication")?.GetString("versionId"),
                    State = current ? RevisionState.Current : RevisionState.None,
                    Actions = current ? RevisionActions.Download
                        : RevisionActions.Download | RevisionActions.Restore
                            | (_provider.RequireConnection().Personal || _provider.RequireConnection().Kind == GraphRootKind.SharedWithMe || _provider.Context.ReadOnly
                                ? RevisionActions.None : RevisionActions.Delete),
                });
            }

            firstPage = false;
            yield return new RevisionPage(revisions, next is null ? null : GraphPaths.PackToken(item, next));
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        GraphRef reference = RequireFile(item);
        GraphClient client = _provider.Client;
        JsonElement? version = await client.TryGetJsonAsync(
            client.Resolve(reference.Path + "/versions/" + GraphPaths.Segment(revisionId)),
            "GET version",
            item,
            cancellationToken).ConfigureAwait(false);
        if (version is not { } found)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version no longer exists.") { ItemId = item };
        }

        long size = found.GetInt64("size") ?? long.MaxValue;
        if (offset >= size || length == 0)
        {
            return new MemoryStream([], writable: false);
        }

        Uri address = GraphJson.TryUri(found.GetString("@microsoft.graph.downloadUrl"))
            ?? throw StorageException.ContentUnavailable(item, "the service offers no download of this version");
        long? wanted = length is { } count && size != long.MaxValue ? Math.Min(count, size - offset) : length;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (offset > 0 || wanted is not null)
        {
            request.Headers.Range = new RangeHeaderValue(offset, wanted is { } w ? offset + w - 1 : null);
        }

        HttpResponseMessage response = await client.SendRawAsync(request, anonymous: true, HttpCompletionOption.ResponseHeadersRead, cancellationToken, acceptJson: false).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            return await DownloadStream.CreateAsync(response, 0, wanted, cancellationToken).ConfigureAwait(false);
        }

        if (response.StatusCode == HttpStatusCode.OK)
        {
            return await DownloadStream.CreateAsync(response, offset, wanted, cancellationToken).ConfigureAwait(false);
        }

        using (response)
        {
            await client.EnsureSuccessAsync(response, "GET version content", item, GraphErrorContext.Download, cancellationToken).ConfigureAwait(false);
            throw new StorageException(StorageErrorKind.Transient, $"The download of the version answered with HTTP {(int)response.StatusCode}.") { ItemId = item };
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        GraphConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        GraphRef reference = RequireFile(item);
        GraphClient client = _provider.Client;
        await client.SendJsonAsync(
            HttpMethod.Post,
            client.Resolve(reference.Path + "/versions/" + GraphPaths.Segment(revisionId) + "/restoreVersion"),
            null,
            "POST restoreVersion",
            item,
            cancellationToken).ConfigureAwait(false);
        return await _provider.RequireItemAsync(connection, reference, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken) =>
        _provider.RequireConnection().Personal || _provider.RequireConnection().Kind == GraphRootKind.SharedWithMe || _provider.Context.ReadOnly
            ? Task.FromException(StorageException.NotSupported("deleting a version"))
            : _provider.SharePointRest.DeleteVersionAsync(item, revisionId, cancellationToken);

    /// <inheritdoc />
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken) =>
        _provider.RequireConnection().Personal || _provider.RequireConnection().Kind == GraphRootKind.SharedWithMe || _provider.Context.ReadOnly
            ? Task.FromException(StorageException.NotSupported("deleting all versions"))
            : _provider.SharePointRest.DeleteAllVersionsAsync(item, cancellationToken);

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported("version action " + actionKey));

    private static GraphRef RequireFile(ItemId item) =>
        GraphIds.IsVirtual(item) ? throw StorageException.WrongItemType(item, ItemKind.File) : GraphIds.Parse(item);
}

/// <summary>The web address of items and sharing links (<c>createLink</c>, <c>permissions</c>).</summary>
internal sealed class GraphShareLinkOperations : IShareLinkOperations
{
    private readonly GraphStorageProvider _provider;
    private readonly bool _personal;

    public GraphShareLinkOperations(GraphStorageProvider provider, bool personal)
    {
        _provider = provider;
        _personal = personal;
        Support = new ShareLinkSupport
        {
            WebLinks = true,
            ReadLinks = true,
            CreateLinks = true,
            RevokeLinks = true,
            Audiences = personal ? [ShareLinkAudience.Anyone] : [ShareLinkAudience.Anyone, ShareLinkAudience.Organization],
            Roles = [ShareLinkRole.View, ShareLinkRole.Edit],
            Expiration = true,
            Password = personal,
        };
    }

    /// <inheritdoc />
    public ShareLinkSupport Support { get; }

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        GraphConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(item))
        {
            return new ItemLinks { WebUrl = GraphJson.TryUri(connection.Site?.WebUrl) };
        }

        GraphRef reference = GraphIds.Parse(item);
        StorageItem current = await _provider.RequireItemAsync(connection, reference, cancellationToken).ConfigureAwait(false);
        GraphClient client = _provider.Client;
        var links = new List<ShareLink>();
        await foreach ((IReadOnlyList<JsonElement> values, Uri? _) in client.GetPagesAsync(client.Resolve(reference.Path + "/permissions"), "GET permissions", item, cancellationToken).ConfigureAwait(false))
        {
            foreach (JsonElement permission in values)
            {
                if (ReadLink(permission) is { } link)
                {
                    links.Add(link);
                }
            }
        }

        return new ItemLinks { WebUrl = current.WebUrl, ShareLinks = links };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(item))
        {
            throw StorageException.NotSupported("sharing the virtual root");
        }

        request ??= new ShareLinkRequest();
        string type = request.Role == ShareLinkRole.Edit ? "edit" : "view";
        string? scope = request.Audience switch
        {
            ShareLinkAudience.Default => null,
            ShareLinkAudience.Anyone => "anonymous",
            ShareLinkAudience.Organization when !_personal => "organization",
            _ => throw StorageException.NotSupported("a sharing link for " + request.Audience),
        };

        var body = new JsonObject { ["type"] = type };
        if (scope is not null)
        {
            body["scope"] = scope;
        }

        if (request.ExpiresUtc is { } expires)
        {
            body["expirationDateTime"] = GraphPaths.Time(expires);
        }

        if (request.Password is { Length: > 0 } password)
        {
            if (!_personal)
            {
                throw StorageException.NotSupported("a password on a sharing link of a work or school account");
            }

            body["password"] = password;
        }

        GraphRef reference = GraphIds.Parse(item);
        GraphClient client = _provider.Client;
        JsonElement answer = await client.SendJsonAsync(HttpMethod.Post, client.Resolve(reference.Path + "/createLink"), body, "POST createLink", item, cancellationToken).ConfigureAwait(false)
            ?? throw GraphJson.Malformed("sharing link");
        return ReadLink(answer) ?? throw GraphJson.Malformed("sharing link");
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (linkId is null)
        {
            throw StorageException.NotSupported("revoking a sharing link without its id");
        }

        GraphRef reference = GraphIds.Parse(item);
        GraphClient client = _provider.Client;
        using var request = new HttpRequestMessage(HttpMethod.Delete, client.Resolve(reference.Path + "/permissions/" + GraphPaths.Segment(linkId)));
        using HttpResponseMessage response = await client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await client.EnsureSuccessAsync(response, "DELETE permission", item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
    }

    private ShareLink? ReadLink(JsonElement permission)
    {
        if (permission.GetObject("link") is not { } link || GraphJson.TryUri(link.GetString("webUrl")) is not { } url)
        {
            return null;
        }

        return new ShareLink
        {
            Id = permission.GetString("id"),
            Url = url,
            Audience = link.GetString("scope") switch
            {
                "anonymous" => ShareLinkAudience.Anyone,
                "organization" => ShareLinkAudience.Organization,
                "users" or "existingAccess" => ShareLinkAudience.ExistingAccess,
                _ => ShareLinkAudience.Default,
            },
            Role = link.GetString("type") switch
            {
                "edit" => ShareLinkRole.Edit,
                "view" or "embed" => ShareLinkRole.View,
                _ => ShareLinkRole.Default,
            },
            ExpiresUtc = permission.GetTime("expirationDateTime"),
            HasPassword = permission.TryGetProperty("hasPassword", out JsonElement hasPassword) && hasPassword.ValueKind == JsonValueKind.True,
            // Work and school drives can omit inheritedFrom even on inherited permissions.
            IsRevocable = permission.TryGetProperty("inheritedFrom", out JsonElement inheritedFrom)
                ? inheritedFrom.ValueKind == JsonValueKind.Null
                : _personal,
        };
    }
}

/// <summary>Thumbnails rendered by the service (<c>thumbnails</c>): small 96, medium 176, large 800 pixels on the longest edge.</summary>
internal sealed class GraphThumbnailSource : IThumbnailSource
{
    private readonly GraphStorageProvider _provider;

    public GraphThumbnailSource(GraphStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public int? MaxPixelSize => GraphConstants.ThumbnailSizes[^1].Edge;

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(item))
        {
            return null;
        }

        GraphRef reference = GraphIds.Parse(item);
        GraphClient client = _provider.Client;
        JsonElement? sets = await client.TryGetJsonAsync(client.Resolve(reference.Path + "/thumbnails"), "GET thumbnails", item, cancellationToken).ConfigureAwait(false);
        if (sets is not { } found)
        {
            throw StorageException.NotFound(item);
        }

        JsonElement? set = found.GetArray("value").Select(value => (JsonElement?)value).FirstOrDefault();
        if (set is not { } chosen || chosen.GetString("id") is not { } setId)
        {
            return null;
        }

        int wanted = Math.Max(request.MaxWidth, request.MaxHeight);
        string? size = null;
        foreach ((string name, int edge) in GraphConstants.ThumbnailSizes)
        {
            if (chosen.Has(name))
            {
                size = name;
                if (edge >= wanted)
                {
                    break;
                }
            }
        }

        if (size is null)
        {
            return null;
        }

        using var message = new HttpRequestMessage(HttpMethod.Get, client.Resolve(reference.Path + "/thumbnails/" + GraphPaths.Segment(setId) + "/" + size + "/content"));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        HttpResponseMessage response = await client.SendRawAsync(message, anonymous: false, HttpCompletionOption.ResponseHeadersRead, cancellationToken, acceptJson: false).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                await client.EnsureSuccessAsync(response, "GET thumbnail", item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
            }
        }

        string mime = response.Content.Headers.ContentType?.MediaType is { } type && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? type : "image/jpeg";
        long? contentLength = response.Content.Headers.ContentLength;
        Stream stream = await DownloadStream.CreateAsync(response, 0, null, cancellationToken).ConfigureAwait(false);
        return new ThumbnailContent(stream, mime, contentLength);
    }
}

/// <summary>Check-out and check-in of files in SharePoint document libraries (<c>checkout</c>, <c>checkin</c>, <c>discardCheckout</c>).</summary>
internal sealed class GraphCheckOutOperations : ICheckOutOperations
{
    private readonly GraphStorageProvider _provider;

    public GraphCheckOutOperations(GraphStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public async Task<CheckOutState> GetCheckOutStateAsync(ItemId item, CancellationToken cancellationToken)
    {
        _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        GraphRef reference = RequireFile(item);
        GraphClient client = _provider.Client;
        JsonElement? answer = await client.TryGetJsonAsync(_provider.ItemAddress(reference, GraphConstants.ItemSelectWithPublication), "GET publication", item, cancellationToken).ConfigureAwait(false);
        if (answer is not { } found || GraphJson.IsDeleted(found))
        {
            throw StorageException.NotFound(item);
        }

        JsonElement? publication = found.GetObject("publication");
        bool checkedOut = string.Equals(publication?.GetString("level"), "checkout", StringComparison.OrdinalIgnoreCase);
        string? holderId = publication?.GetObject("checkedOutBy")?.GetObject("user")?.GetString("id");
        bool byCaller = false;
        if (checkedOut)
        {
            AccountInfo? account = await _provider.GetAccountAsync(cancellationToken).ConfigureAwait(false);
            byCaller = holderId is not null && account?.Id is not null
                && string.Equals(holderId, account.Id, StringComparison.OrdinalIgnoreCase);
        }

        return new CheckOutState
        {
            IsCheckedOut = checkedOut,
            IsCheckedOutByCaller = byCaller,
            CheckedOutBy = publication?.GetIdentityName("checkedOutBy"),
            CheckOutRequired = false,
            IsVersioned = true,
        };
    }

    /// <inheritdoc />
    public async Task<StorageItem> CheckOutAsync(ItemId item, CancellationToken cancellationToken)
    {
        CheckOutState state = await GetCheckOutStateAsync(item, cancellationToken).ConfigureAwait(false);
        if (state.IsCheckedOut)
        {
            throw StorageException.CheckedOut(item, state.IsCheckedOutByCaller ? "the file is already checked out to the account" : "the file is checked out by somebody else");
        }

        return await PostAsync(item, "checkout", null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CheckInAsync(ItemId item, CheckInRequest? request, CancellationToken cancellationToken)
    {
        request ??= new CheckInRequest();
        if (request.Kind == CheckInKind.Overwrite)
        {
            throw StorageException.NotSupported("a check-in that overwrites the latest version");
        }

        CheckOutState state = await GetCheckOutStateAsync(item, cancellationToken).ConfigureAwait(false);
        if (!state.IsCheckedOutByCaller)
        {
            throw StorageException.CheckedOut(item, "the file is not checked out to the account");
        }

        var body = new JsonObject { ["comment"] = request.Comment ?? string.Empty };
        if (request.Kind == CheckInKind.Major)
        {
            body["checkInAs"] = "published";
        }

        return await PostAsync(item, "checkin", body, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> UndoCheckOutAsync(ItemId item, CancellationToken cancellationToken)
    {
        CheckOutState state = await GetCheckOutStateAsync(item, cancellationToken).ConfigureAwait(false);
        if (!state.IsCheckedOutByCaller)
        {
            throw StorageException.CheckedOut(item, "the file is not checked out to the account");
        }

        return await PostAsync(item, "discardCheckout", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StorageItem> PostAsync(ItemId item, string action, JsonObject? body, CancellationToken cancellationToken)
    {
        GraphConnection connection = _provider.RequireConnection();
        GraphRef reference = RequireFile(item);
        GraphClient client = _provider.Client;
        try
        {
            await client.SendJsonAsync(HttpMethod.Post, client.Resolve(reference.Path + "/" + action), body, "POST " + action, item, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is not StorageErrorKind.NotFound && !exception.Kind.AffectsConnection() && !exception.IsTransient)
        {
            throw new StorageException(StorageErrorKind.CheckedOut, $"The service refused the {action} of the file.", exception)
            {
                ItemId = item,
                ProviderCode = exception.ProviderCode,
                ProviderMessage = exception.ProviderMessage,
            };
        }

        return await _provider.RequireItemAsync(connection, reference, cancellationToken, GraphConstants.ItemSelectWithPublication).ConfigureAwait(false);
    }

    private static GraphRef RequireFile(ItemId item) =>
        GraphIds.IsVirtual(item) ? throw StorageException.WrongItemType(item, ItemKind.File) : GraphIds.Parse(item);
}

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

internal sealed partial class GraphStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(parent))
        {
            throw StorageException.AccessDenied("create a folder in the virtual root of the drive", parent);
        }

        CheckName(name);
        GraphRef folder = GraphIds.Parse(parent);
        var body = new JsonObject
        {
            ["name"] = name,
            ["folder"] = new JsonObject(),
            ["@microsoft.graph.conflictBehavior"] = "fail",
        };

        try
        {
            JsonElement answer = await Client.SendJsonAsync(HttpMethod.Post, Client.Resolve(folder.Path + "/children"), body, "POST children", parent, cancellationToken).ConfigureAwait(false)
                ?? throw GraphJson.Malformed("created folder");
            return ReadAnswer(connection, answer, folder.DriveId, parent);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw new StorageException(StorageErrorKind.AlreadyExists, $"'{name}' already exists in the folder.", exception)
            {
                ItemId = parent,
                ProviderCode = exception.ProviderCode,
            };
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        if (GraphIds.IsVirtual(item) || IsFixedFolder(connection, item))
        {
            throw StorageException.AccessDenied("move the root of the drive or a document library", item);
        }

        if (GraphIds.IsVirtual(newParent))
        {
            throw StorageException.AccessDenied("move an item into the virtual root of the drive", newParent);
        }

        CheckName(newName);
        if (connection.SharedTops.ContainsKey(item))
        {
            throw StorageException.AccessDenied("move or rename an item somebody else shared with the account", item);
        }

        GraphRef source = GraphIds.Parse(item);
        GraphRef target = GraphIds.Parse(newParent);
        StorageItem current = await RequireItemAsync(connection, source, cancellationToken).ConfigureAwait(false);
        if (connection.Shortcuts.TryGetValue(item, out GraphShortcut? shortcut))
        {
            // A shortcut to another drive's item: the shortcut is renamed or moved, the item stays where its owner keeps it.
            if (shortcut.Removed)
            {
                throw StorageException.NotFound(item);
            }

            if (!string.Equals(shortcut.Local.DriveId, target.DriveId, StringComparison.Ordinal))
            {
                throw StorageException.AccessDenied("move a shortcut into another drive", item);
            }

            source = shortcut.Local;
        }

        if (options.IfVersion is { } version && !string.Equals(version, current.Version, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(item, "the item changed since it was last read");
        }

        if (current.ParentId == newParent && string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return current;
        }

        if (current.IsFolder)
        {
            await EnsureNotBelowAsync(connection, item, target, cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(source.DriveId, target.DriveId, StringComparison.Ordinal))
        {
            // The service moves only inside one drive: across drives the item is copied and the source deleted.
            StorageItem copied = await CopyAsync(item, newParent, newName, new CopyOptions { Conflict = options.Conflict }, cancellationToken).ConfigureAwait(false);
            await DeleteAsync(item, new DeleteOptions { Recursive = true, IfVersion = options.IfVersion }, cancellationToken).ConfigureAwait(false);
            return copied;
        }

        string name = newName;
        bool caseOnlyRename = current.ParentId == newParent && string.Equals(current.Name, newName, StringComparison.OrdinalIgnoreCase);
        for (int attempt = 0; ; attempt++)
        {
            var body = new JsonObject { ["name"] = name };
            if (current.ParentId != newParent)
            {
                body["parentReference"] = new JsonObject { ["id"] = target.ItemId };
            }

            try
            {
                JsonElement answer = await Client.SendJsonAsync(HttpMethod.Patch, ItemAddress(source), body, "PATCH move", item, cancellationToken, ifMatch: shortcut is null ? options.IfVersion : null).ConfigureAwait(false)
                    ?? throw GraphJson.Malformed("moved item");
                _downloadAddresses.TryRemove(item, out _);
                return ReadAnswer(connection, answer, source.DriveId, newParent);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && attempt == 0 && !caseOnlyRename)
            {
                switch (options.Conflict)
                {
                    case ConflictPolicy.Replace:
                        await RemoveHolderAsync(newParent, name, current, cancellationToken).ConfigureAwait(false);
                        break;
                    case ConflictPolicy.Rename:
                        name = await FindFreeNameAsync(newParent, newName, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        throw new StorageException(StorageErrorKind.AlreadyExists, $"'{newName}' already exists in the destination folder.", exception)
                        {
                            ItemId = newParent,
                            ProviderCode = exception.ProviderCode,
                        };
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        if (GraphIds.IsVirtual(item) || IsFixedFolder(connection, item))
        {
            throw StorageException.AccessDenied("copy the root of the drive or a document library", item);
        }

        if (GraphIds.IsVirtual(newParent))
        {
            throw StorageException.AccessDenied("copy an item into the virtual root of the drive", newParent);
        }

        CheckName(newName);
        GraphRef source = GraphIds.Parse(item);
        GraphRef target = GraphIds.Parse(newParent);
        StorageItem current = await RequireItemAsync(connection, source, cancellationToken).ConfigureAwait(false);
        if (current.IsFolder)
        {
            await EnsureNotBelowAsync(connection, item, target, cancellationToken).ConfigureAwait(false);
        }

        if (options.SourceRevisionId is { } revision)
        {
            return await CopyRevisionAsync(connection, current, revision, newParent, newName, options.Conflict, cancellationToken).ConfigureAwait(false);
        }

        // Consumer OneDrive ignores the conflict parameter of a copy: the rule is applied here first.
        string name = newName;
        bool personal = connection.Personal;
        if (personal && await TryGetChildAsync(newParent, newName, cancellationToken).ConfigureAwait(false) is not null)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                    await RemoveHolderAsync(newParent, newName, current, cancellationToken).ConfigureAwait(false);
                    break;
                case ConflictPolicy.Rename:
                    name = await FindFreeNameAsync(newParent, newName, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw StorageException.AlreadyExists(newParent, newName);
            }
        }
        else if (!personal && options.Conflict == ConflictPolicy.Replace && current.IsFolder
            && await TryGetChildAsync(newParent, newName, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            throw StorageException.WrongItemType(existing.Id, existing.IsFolder ? ItemKind.File : ItemKind.Folder);
        }

        var body = new JsonObject
        {
            ["parentReference"] = new JsonObject { ["driveId"] = target.DriveId, ["id"] = target.ItemId },
            ["name"] = name,
        };
        string query = personal ? string.Empty : "?@microsoft.graph.conflictBehavior=" + GraphPaths.ConflictBehavior(options.Conflict);
        using var request = new HttpRequestMessage(HttpMethod.Post, Client.Resolve(source.Path + "/copy" + query))
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        Uri monitor;
        using (HttpResponseMessage response = await Client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false))
        {
            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                await Client.EnsureSuccessAsync(response, "POST copy", item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
                throw new StorageException(StorageErrorKind.Transient, $"The copy request answered with HTTP {(int)response.StatusCode} instead of accepting the job.") { ItemId = item };
            }

            monitor = response.Headers.Location is { IsAbsoluteUri: true } location
                ? location
                : throw new StorageException(StorageErrorKind.Transient, "The service accepted the copy but named no address to follow it.") { ItemId = item };
        }

        return await WaitForCopyAsync(connection, item, monitor, target, newParent, name, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (GraphIds.IsVirtual(item) || IsFixedFolder(connection, item))
        {
            throw StorageException.AccessDenied("delete the root of the drive or a document library", item);
        }

        if (connection.SharedTops.ContainsKey(item))
        {
            throw StorageException.AccessDenied("delete an item somebody else shared with the account", item);
        }

        if (!GraphIds.TryParse(item, out GraphRef reference))
        {
            return;
        }

        if (connection.Shortcuts.TryGetValue(item, out GraphShortcut? removed) && removed.Removed)
        {
            return;
        }

        StorageItem? current = await GetItemAsync(connection, reference, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return;
        }

        if (options.IfVersion is { } version && !string.Equals(version, current.Version, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(item, "the item changed since it was last read");
        }

        bool shortcut = connection.Shortcuts.TryGetValue(item, out GraphShortcut? link);
        if (shortcut)
        {
            // Deleting a shortcut removes the shortcut only; the owner's item and its content stay. The
            // shortcut's own version is not the item's, so the precondition was checked above instead.
            reference = link!.Local;
            options = options with { Recursive = true, IfVersion = null };
        }

        if (current.IsFolder && !options.Recursive && current.ChildCount is not 0)
        {
            bool empty = current.ChildCount is null && await IsEmptyFolderAsync(item, cancellationToken).ConfigureAwait(false);
            if (!empty)
            {
                throw StorageException.NotEmpty(item);
            }
        }

        _downloadAddresses.TryRemove(item, out _);
        if (options.Mode == DeleteMode.Permanent)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Client.Resolve(reference.Path + "/permanentDelete"));
            using HttpResponseMessage response = await Client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                await Client.EnsureSuccessAsync(response, "POST permanentDelete", item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
            }

            ForgetShortcut(connection, item, shortcut);
            return;
        }

        // The ordinary delete moves the item to the recycle bin of its drive.
        using (var request = new HttpRequestMessage(HttpMethod.Delete, Client.Resolve(reference.Path)))
        {
            if (options.IfVersion is { } ifMatch)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            using HttpResponseMessage response = await Client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                await Client.EnsureSuccessAsync(response, "DELETE item", item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
            }

            ForgetShortcut(connection, item, shortcut);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(item))
        {
            throw StorageException.AccessDenied("change the times of the virtual root", item);
        }

        GraphRef reference = GraphIds.Parse(item);
        if (FileSystemInfo(modifiedUtc, createdUtc) is not { } times)
        {
            return await RequireItemAsync(connection, reference, cancellationToken).ConfigureAwait(false);
        }

        JsonElement answer = await Client.SendJsonAsync(
            HttpMethod.Patch,
            ItemAddress(reference),
            new JsonObject { ["fileSystemInfo"] = times },
            "PATCH fileSystemInfo",
            item,
            cancellationToken).ConfigureAwait(false) ?? throw GraphJson.Malformed("updated item");
        return ReadAnswer(connection, answer, reference.DriveId);
    }

    // ------------------------------------------------------------------------------------------------------
    // Helpers

    /// <summary>
    /// Marks a shortcut as removed. The entry is kept for the connection, so that a repeated delete of the
    /// handle (a retry after a lost answer) can never reach the owner's item.
    /// </summary>
    private static void ForgetShortcut(GraphConnection connection, ItemId item, bool shortcut)
    {
        if (shortcut && connection.Shortcuts.TryGetValue(item, out GraphShortcut? link))
        {
            connection.Shortcuts[item] = link with { Removed = true };
        }
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when <paramref name="destination"/> is the folder itself or lies below it.</summary>
    private async Task EnsureNotBelowAsync(GraphConnection connection, ItemId folder, GraphRef destination, CancellationToken cancellationToken)
    {
        ItemId? current = destination.ToItemId();
        for (int depth = 0; current is { } id && depth < 256; depth++)
        {
            if (id == folder)
            {
                throw StorageException.Conflict(folder, "a folder cannot be moved or copied into itself or below itself");
            }

            if (id == connection.RootId || GraphIds.IsVirtual(id) || !GraphIds.TryParse(id, out GraphRef reference))
            {
                return;
            }

            StorageItem? item = await GetItemAsync(connection, reference, cancellationToken, "id,parentReference,root").ConfigureAwait(false);
            current = item?.ParentId;
        }
    }

    /// <summary>Removes the item that holds a name, for "replace": files only; the item being moved itself never.</summary>
    private async Task RemoveHolderAsync(ItemId parent, string name, StorageItem incoming, CancellationToken cancellationToken)
    {
        StorageItem? holder = await TryGetChildAsync(parent, name, cancellationToken).ConfigureAwait(false);
        if (holder is null || holder.Id == incoming.Id)
        {
            return;
        }

        if (holder.IsFolder || incoming.IsFolder)
        {
            throw StorageException.WrongItemType(holder.Id, holder.IsFolder ? ItemKind.File : ItemKind.Folder);
        }

        GraphLog.ReplacingTarget(_logger, holder.Id.Value);
        await DeleteAsync(holder.Id, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The first of "name (2).ext", "name (3).ext", ... that is free in the folder.</summary>
    private async Task<string> FindFreeNameAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number < 1000; number++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
            if (Names.Check(candidate) == NameProblem.None
                && await TryGetChildAsync(parent, candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    private async Task<bool> IsEmptyFolderAsync(ItemId folder, CancellationToken cancellationToken)
    {
        await foreach (ItemPage page in ListChildrenAsync(folder, new ListOptions { PageSize = 1 }, cancellationToken).ConfigureAwait(false))
        {
            return page.Items.Count == 0 && page.ContinuationToken is null;
        }

        return true;
    }

    private async Task<StorageItem> WaitForCopyAsync(
        GraphConnection connection,
        ItemId source,
        Uri monitor,
        GraphRef target,
        ItemId newParent,
        string name,
        CancellationToken cancellationToken)
    {
        TimeSpan delay = _hooks?.CopyPollDelay ?? GraphConstants.CopyPollInitialDelay;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, monitor);
            using HttpResponseMessage response = await Client.SendRawAsync(request, anonymous: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                await Client.EnsureSuccessAsync(response, "GET copy status", source, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
            }

            JsonElement status = await ReadStatusAsync(response, cancellationToken).ConfigureAwait(false);
            if (status.GetString("status") is not { } state)
            {
                // A redirect that ended at the new item itself.
                if (status.GetString("id") is not null && status.GetString("name") is not null)
                {
                    return ReadAnswer(connection, status, target.DriveId, newParent);
                }

                throw GraphJson.Malformed("copy status");
            }

            GraphLog.CopyProgress(_logger, source.Value, state, status.GetDouble("percentageComplete") ?? status.GetDouble("percentComplete") ?? 0);
            switch (state)
            {
                case "completed":
                    if (status.GetString("resourceId") is { Length: > 0 } resourceId)
                    {
                        return await RequireItemAsync(connection, new GraphRef(target.DriveId, resourceId), cancellationToken).ConfigureAwait(false);
                    }

                    return await TryGetChildAsync(newParent, name, cancellationToken).ConfigureAwait(false)
                        ?? throw new StorageException(StorageErrorKind.Transient, "The copy completed but the copy cannot be found yet.") { ItemId = source };

                case "failed" or "deleteFailed" or "cancelled":
                    GraphError error = ReadJobError(status);
                    throw GraphErrors.Map(error, "copy", null, source, GraphErrorContext.Item);
            }

            await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, GraphConstants.CopyPollMaxDelay.Ticks));
        }
    }

    private static GraphError ReadJobError(JsonElement status)
    {
        JsonElement? error = status.GetObject("error");
        string? code = error?.GetString("code");
        if (code is null && error is { } e)
        {
            foreach (JsonElement detail in e.GetArray("details"))
            {
                code ??= detail.GetString("code");
            }
        }

        int httpStatus = code switch
        {
            "nameAlreadyExists" => 409,
            "itemNotFound" => 404,
            "accessDenied" => 403,
            "quotaLimitReached" or "insufficientStorage" => 507,
            _ => 500,
        };
        return new GraphError(httpStatus, code ?? status.GetString("errorCode"), null, error?.GetString("message") ?? status.GetString("statusDescription"));
    }

    private static async Task<JsonElement> ReadStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                return document.RootElement.Clone();
            }
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, "The copy status could not be read.", exception) { ProviderCode = "malformed.response" };
        }
    }

    private async Task<StorageItem> CopyRevisionAsync(
        GraphConnection connection,
        StorageItem current,
        string revisionId,
        ItemId newParent,
        string newName,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        if (!current.IsFile)
        {
            throw StorageException.WrongItemType(current.Id, ItemKind.File);
        }

        var revisions = new GraphRevisionOperations(this);
        Revision? revision = null;
        await foreach (RevisionPage page in revisions.ListRevisionsAsync(current.Id, null, cancellationToken).ConfigureAwait(false))
        {
            revision ??= page.Revisions.FirstOrDefault(candidate => string.Equals(candidate.Id, revisionId, StringComparison.Ordinal));
        }

        if (revision?.Size is not { } size)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version to copy no longer exists.") { ItemId = current.Id };
        }

        Stream content = await revisions.OpenRevisionReadAsync(current.Id, revisionId, 0, null, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            return await UploadAsync(UploadTarget.NewChild(newParent, newName), content, size, new UploadOptions { Conflict = conflict, ModifiedUtc = revision.ModifiedUtc }, null, cancellationToken).ConfigureAwait(false);
        }
    }
}

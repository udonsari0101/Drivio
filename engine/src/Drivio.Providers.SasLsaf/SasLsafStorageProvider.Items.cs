using System.Diagnostics;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.SasLsaf.Api;
using Drivio.Providers.SasLsaf.Configuration;

namespace Drivio.Providers.SasLsaf;

internal sealed partial class SasLsafStorageProvider
{
    /// <summary>A failed read of repository details is logged as a warning at most this often; otherwise at Debug.</summary>
    private static readonly TimeSpan DetailsWarningInterval = TimeSpan.FromMinutes(1);

    private const ItemPermissions ChangePermissions = ItemPermissions.Write | ItemPermissions.Delete | ItemPermissions.Rename | ItemPermissions.Move;

    // ------------------------------------------------------------------------------------------ reading the namespace

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return await _inner.GetRootAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = Handle(id, nameof(id));
        if (ActiveApi is not { } api || IsFolderHandle(handle))
        {
            return await _inner.TryGetItemAsync(id, cancellationToken).ConfigureAwait(false);
        }

        // The details are read while the WebDAV side answers.
        using var details = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<LsafItem?> pending = LoadDetailsAsync(api, handle, id, details.Token);
        try
        {
            StorageItem? item = await _inner.TryGetItemAsync(id, cancellationToken).ConfigureAwait(false);
            return item is null ? null : Merge(item, await pending.ConfigureAwait(false), api);
        }
        finally
        {
            await details.CancelAsync().ConfigureAwait(false);
            await ObserveAsync(pending).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        StorageItem? item = await _inner.TryGetChildAsync(folder, name, cancellationToken).ConfigureAwait(false);
        if (item is null || !item.IsFile || ActiveApi is not { } api)
        {
            return item;
        }

        LsafItem? details = await LoadDetailsAsync(api, Handle(item.Id, nameof(folder)), item.Id, cancellationToken).ConfigureAwait(false);
        return Merge(item, details, api);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder,
        ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = Handle(folder, nameof(folder));
        if (ActiveApi is not { } api || options?.FoldersOnly == true)
        {
            await foreach (ItemPage page in _inner.ListChildrenAsync(folder, options, cancellationToken).ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        // The folder's details are read while the WebDAV side lists; every page is completed with them.
        using var details = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<IReadOnlyDictionary<string, LsafItem>?> pending = LoadChildDetailsAsync(api, handle, details.Token);
        try
        {
            await foreach (ItemPage page in _inner.ListChildrenAsync(folder, options, cancellationToken).ConfigureAwait(false))
            {
                IReadOnlyDictionary<string, LsafItem>? byName = await pending.ConfigureAwait(false);
                yield return byName is null || page.Items.Count == 0 ? page : page with { Items = Merge(page.Items, byName, api) };
            }
        }
        finally
        {
            await details.CancelAsync().ConfigureAwait(false);
            await ObserveAsync(pending).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return await _inner.OpenReadAsync(file, offset, length, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return await _inner.GetSpaceAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return await _inner.GetAccountAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ changing the namespace

    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        Enter(cancellationToken);
        try
        {
            return await _inner.UploadAsync(target, content, length, options, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (MayBeCheckOutRefusal(exception, cancellationToken))
        {
            StorageException? explained = await ExplainAsync(exception, TargetHandle(target), null, cancellationToken).ConfigureAwait(false);
            if (explained is null)
            {
                throw;
            }

            throw explained;
        }
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        Enter(cancellationToken);
        try
        {
            return await _inner.BeginUploadAsync(target, totalLength, options, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (MayBeCheckOutRefusal(exception, cancellationToken))
        {
            StorageException? explained = await ExplainAsync(exception, TargetHandle(target), null, cancellationToken).ConfigureAwait(false);
            if (explained is null)
            {
                throw;
            }

            throw explained;
        }
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return await _inner.ResumeUploadAsync(resumeToken, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return await _inner.CreateFolderAsync(parent, name, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        try
        {
            return await _inner.MoveAsync(item, newParent, newName, options, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (MayBeCheckOutRefusal(exception, cancellationToken))
        {
            string handle = Handle(item, nameof(item));
            string? destination = IsFolderHandle(handle) ? null : ChildHandle(Handle(newParent, nameof(newParent)), newName);
            StorageException? explained = await ExplainAsync(exception, handle, destination, cancellationToken).ConfigureAwait(false);
            if (explained is null)
            {
                throw;
            }

            throw explained;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        try
        {
            return await _inner.CopyAsync(item, newParent, newName, options, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (MayBeCheckOutRefusal(exception, cancellationToken))
        {
            string? destination = IsFolderHandle(Handle(item, nameof(item))) ? null : ChildHandle(Handle(newParent, nameof(newParent)), newName);
            StorageException? explained = await ExplainAsync(exception, destination, null, cancellationToken).ConfigureAwait(false);
            if (explained is null)
            {
                throw;
            }

            throw explained;
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        try
        {
            await _inner.DeleteAsync(item, options, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (MayBeCheckOutRefusal(exception, cancellationToken))
        {
            StorageException? explained = await ExplainAsync(exception, Handle(item, nameof(item)), null, cancellationToken).ConfigureAwait(false);
            if (explained is null)
            {
                throw;
            }

            throw explained;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        try
        {
            return await _inner.SetTimesAsync(item, modifiedUtc, createdUtc, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (MayBeCheckOutRefusal(exception, cancellationToken))
        {
            StorageException? explained = await ExplainAsync(exception, Handle(item, nameof(item)), null, cancellationToken).ConfigureAwait(false);
            if (explained is null)
            {
                throw;
            }

            throw explained;
        }
    }

    // ------------------------------------------------------------------------------------------ check-out refusals

    /// <summary>Whether a refusal of the WebDAV side may stem from a check-out: a lock or access failure while check-out exists.</summary>
    private bool MayBeCheckOutRefusal(StorageException exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && exception.Kind is StorageErrorKind.Locked or StorageErrorKind.AccessDenied
        && ActiveApi is not null
        && Info.Can(ProviderCapabilities.CheckOut);

    /// <summary>
    /// Looks at the files a refused change concerned and returns the check-out failure that explains it:
    /// a file checked out by somebody else, or a versioned file that must be checked out first (when the
    /// server's own message says so). <c>null</c> when the check-out state does not explain the refusal or
    /// cannot be read; the caller then reports the original failure.
    /// </summary>
    private async Task<StorageException?> ExplainAsync(StorageException original, string? primary, string? secondary, CancellationToken cancellationToken)
    {
        if (ActiveApi is not { } api)
        {
            return null;
        }

        foreach (string? handle in new[] { primary, secondary })
        {
            if (handle is null || IsFolderHandle(handle))
            {
                continue;
            }

            var id = new ItemId(handle);
            LsafItem? details;
            try
            {
                details = await api.GetItemAsync(LsafArea.Repository, RestPath(handle), id, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (!cancellationToken.IsCancellationRequested)
            {
                SasLsafLog.DetailsMissing(_logger, handle, exception.Kind.ToString());
                return null;
            }

            if (details is null)
            {
                continue;
            }

            if (details.CheckedOut && !IsCaller(details.CheckedOutBy, api))
            {
                string holder = details.CheckedOutBy ?? "another user";
                SasLsafLog.RefusedByCheckOut(_logger, handle, original.Kind.ToString(), holder);
                return new StorageException(StorageErrorKind.CheckedOut, $"Item '{handle}' is checked out by {holder}.", original)
                {
                    ItemId = id,
                    ProviderCode = original.ProviderCode,
                    ProviderMessage = original.ProviderMessage ?? $"Checked out by {holder}.",
                };
            }

            if (details.Versioned && !details.CheckedOut && original.Kind == StorageErrorKind.AccessDenied && LsafErrors.MentionsCheckOut(original.ProviderMessage))
            {
                return new StorageException(StorageErrorKind.CheckedOut, $"Item '{handle}' must be checked out before it can be changed.", original)
                {
                    ItemId = id,
                    ProviderCode = original.ProviderCode,
                    ProviderMessage = original.ProviderMessage,
                };
            }
        }

        return null;
    }

    /// <summary>The handle of the file an upload writes.</summary>
    private static string TargetHandle(UploadTarget target) =>
        target.Existing is { } existing
            ? Handle(existing, nameof(target))
            : ChildHandle(Handle(target.Parent ?? default, nameof(target)), target.Name ?? string.Empty);

    // ------------------------------------------------------------------------------------------ repository details

    /// <summary>The details of one file; <c>null</c> when they cannot be read (logged).</summary>
    private async Task<LsafItem?> LoadDetailsAsync(LsafApiClient api, string handle, ItemId id, CancellationToken cancellationToken)
    {
        try
        {
            return await api.GetItemAsync(LsafArea.Repository, RestPath(handle), id, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (!cancellationToken.IsCancellationRequested)
        {
            NoteDetailsUnavailable(handle, exception);
            return null;
        }
    }

    /// <summary>The details of a folder's items by name; <c>null</c> when they cannot be read (logged).</summary>
    private async Task<IReadOnlyDictionary<string, LsafItem>?> LoadChildDetailsAsync(LsafApiClient api, string handle, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<LsafItem>? children = await api.ListChildrenAsync(LsafArea.Repository, RestPath(handle), cancellationToken).ConfigureAwait(false);
            if (children is null)
            {
                return null;
            }

            StringComparer comparer = _inner.Info.Can(ProviderCapabilities.CaseSensitiveNames) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var byName = new Dictionary<string, LsafItem>(children.Count, comparer);
            foreach (LsafItem child in children)
            {
                byName.TryAdd(child.Name, child);
            }

            return byName;
        }
        catch (StorageException exception) when (!cancellationToken.IsCancellationRequested)
        {
            NoteDetailsUnavailable(handle, exception);
            return null;
        }
    }

    private void NoteDetailsUnavailable(string handle, StorageException exception)
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastDetailsWarning);
        bool warn = last == long.MinValue || Stopwatch.GetElapsedTime(last, now) >= DetailsWarningInterval;
        if (warn && Interlocked.CompareExchange(ref _lastDetailsWarning, now, last) == last)
        {
            SasLsafLog.DetailsUnavailable(_logger, exception.Kind.ToString());
        }
        else
        {
            SasLsafLog.DetailsMissing(_logger, handle, exception.Kind.ToString());
        }
    }

    /// <summary>Waits for a background read that was cancelled or finished; its own cancellation is expected.</summary>
    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The read was cancelled because its result was no longer needed.
        }
    }

    private IReadOnlyList<StorageItem> Merge(IReadOnlyList<StorageItem> items, IReadOnlyDictionary<string, LsafItem> byName, LsafApiClient api)
    {
        var merged = new StorageItem[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            StorageItem item = items[i];
            merged[i] = item.IsFile && byName.TryGetValue(item.Name, out LsafItem? details) ? Merge(item, details, api) : item;
        }

        return merged;
    }

    /// <summary>
    /// Adds the repository details to a file: versioned, checked out, locked; a file checked out by somebody
    /// else or locked by the service loses the permissions to change it.
    /// </summary>
    private StorageItem Merge(StorageItem item, LsafItem? details, LsafApiClient api)
    {
        if (details is null || !item.IsFile)
        {
            return item;
        }

        ItemFlags flags = item.Flags;
        if (details.Versioned)
        {
            flags |= ItemFlags.Versioned;
        }

        if (details.CheckedOut)
        {
            flags |= ItemFlags.CheckedOut;
        }

        if (details.Locked)
        {
            flags |= ItemFlags.Locked;
        }

        ItemPermissions? permissions = item.Permissions;
        if ((details.CheckedOut && !IsCaller(details.CheckedOutBy, api)) || details.Locked)
        {
            permissions = (permissions ?? ItemPermissions.All) & ~ChangePermissions;
        }

        return flags == item.Flags && permissions == item.Permissions ? item : item with { Flags = flags, Permissions = permissions };
    }
}

using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Http;
using Drivio.Providers.WebDav.Protocol;

namespace Drivio.Providers.WebDav;

internal sealed partial class WebDavStorageProvider
{
    private const int MaxRenameAttempts = 100;

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        using SessionLease lease = AcquireSession();
        return await StatItemAsync(lease.Session, DavPath.Root, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The drive's root folder no longer exists.") { ItemId = new ItemId(DavPath.Root) };
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(id, nameof(id));
        using SessionLease lease = AcquireSession();
        return await StatItemAsync(lease.Session, handle, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string parent = DavPath.FromId(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!StoragePath.IsValidSegment(name))
        {
            return null;
        }

        using SessionLease lease = AcquireSession();

        // File or folder is not known yet: ask without the slash; a collection may answer with a redirect.
        return await StatItemAsync(lease.Session, DavPath.Child(parent, name, isFolder: false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(folder, nameof(folder));
        options ??= ListOptions.Default;
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        if (!DavPath.IsFolder(handle))
        {
            StorageItem item = await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(folder);
            if (!item.IsFolder)
            {
                throw StorageException.WrongItemType(folder, ItemKind.Folder);
            }

            handle = DavPath.AsFolder(handle);
        }

        using var listing = new FolderListing(this, session, handle, options, cancellationToken);
        while (await listing.NextPageAsync().ConfigureAwait(false) is { } page)
        {
            yield return page;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string parentHandle = DavPath.AsFolder(DavPath.FromId(parent, nameof(parent)));
        CheckName(name);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        string handle = DavPath.Child(parentHandle, name, isFolder: true);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = NewRequest(Mkcol, session.Url(handle));
            int tokens = attempt == 0 ? ApplyLockTokens(session, request, handle, includeBelow: false) : 0;
            using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return await TryGetCommittedItemAsync(session, handle, cancellationToken).ConfigureAwait(false)
                    ?? StorageItem.Folder(new ItemId(handle), name, new ItemId(parentHandle));
            }

            if (IsLockTokenFailure(response, tokens))
            {
                NoteLockTokensRejected(tokens);
                continue;
            }

            throw await FailureAsync(response, request, DavOperation.CreateFolder, new ItemId(handle), cancellationToken).ConfigureAwait(false);
        }

        throw StorageException.Transient("MKCOL could not be completed.");
    }

    /// <inheritdoc />
    public Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken) =>
        TransferAsync(MoveMethod, item, newParent, newName, (options ?? MoveOptions.Default).Conflict, (options ?? MoveOptions.Default).IfVersion, cancellationToken);

    /// <inheritdoc />
    public Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken) =>
        TransferAsync(CopyMethod, item, newParent, newName, (options ?? CopyOptions.Default).Conflict, ifVersion: null, cancellationToken);

    /// <summary>MOVE and COPY with the conflict rules of the contract.</summary>
    private async Task<StorageItem> TransferAsync(
        HttpMethod method,
        ItemId item,
        ItemId newParent,
        string newName,
        ConflictPolicy conflict,
        string? ifVersion,
        CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string source = DavPath.FromId(item, nameof(item));
        string parent = DavPath.AsFolder(DavPath.FromId(newParent, nameof(newParent)));
        CheckName(newName);
        if (source == DavPath.Root)
        {
            throw StorageException.AccessDenied($"{method.Method} of the root folder", item);
        }

        bool isMove = method == MoveMethod;
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        StringComparison comparison = session.Profile.PathComparison;
        bool isFolder = DavPath.IsFolder(source);
        string destination = DavPath.Child(parent, newName, isFolder);

        if (DavPath.SamePath(source, destination, StringComparison.Ordinal))
        {
            if (!isMove)
            {
                throw StorageException.AlreadyExists(new ItemId(parent), newName);
            }

            return await StatItemAsync(session, source, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        if (isFolder && (DavPath.IsBelow(source, destination, comparison) || DavPath.SamePath(source, destination, comparison) && !isMove))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
        }

        // A rename that only changes letter case on a server that ignores case goes through a temporary name.
        if (isMove && !session.Profile.CaseSensitive && DavPath.SamePath(source, destination, StringComparison.OrdinalIgnoreCase))
        {
            string temporary = DavPath.Child(parent, $".~drivio-{Guid.NewGuid():N}", isFolder);
            await SendTransferAsync(session, method, source, temporary, overwrite: false, ifVersion, item, cancellationToken).ConfigureAwait(false);
            await SendTransferAsync(session, method, temporary, destination, overwrite: false, null, item, cancellationToken).ConfigureAwait(false);
            _locks.ForgetAt(source, includeBelow: true, comparison);
            return await TryGetCommittedItemAsync(session, destination, cancellationToken).ConfigureAwait(false)
                ?? (isFolder ? StorageItem.Folder(new ItemId(destination), newName, new ItemId(parent)) : StorageItem.File(new ItemId(destination), newName, null, new ItemId(parent)));
        }

        string finalName = newName;
        switch (conflict)
        {
            case ConflictPolicy.Replace:
                StorageItem? existing = await StatItemAsync(session, DavPath.Child(parent, newName, isFolder: false), cancellationToken).ConfigureAwait(false);
                if (existing is not null && (existing.IsFolder || isFolder))
                {
                    throw StorageException.WrongItemType(existing.Id, existing.IsFolder ? ItemKind.File : ItemKind.Folder);
                }

                await SendTransferAsync(session, method, source, destination, overwrite: true, ifVersion, item, cancellationToken).ConfigureAwait(false);
                break;
            case ConflictPolicy.Rename:
                for (int attempt = 1; ; attempt++)
                {
                    finalName = attempt == 1 ? newName : DavPath.NumberedName(newName, attempt, isFolder);
                    destination = DavPath.Child(parent, finalName, isFolder);
                    if (attempt > 1 && await StatAsync(session, DavPath.AsFile(destination), [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is not null)
                    {
                        continue;
                    }

                    try
                    {
                        await SendTransferAsync(session, method, source, destination, overwrite: false, ifVersion, item, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && attempt < MaxRenameAttempts)
                    {
                        // Taken in the meantime (or at the first try): pick the next free name.
                    }
                }

                break;
            default:
                await SendTransferAsync(session, method, source, destination, overwrite: false, ifVersion, item, cancellationToken).ConfigureAwait(false);
                break;
        }

        if (isMove)
        {
            // Locks never travel with a moved resource.
            _locks.ForgetAt(source, includeBelow: true, comparison);
        }

        return await TryGetCommittedItemAsync(session, destination, cancellationToken).ConfigureAwait(false)
            ?? (isFolder ? StorageItem.Folder(new ItemId(destination), finalName, new ItemId(parent)) : StorageItem.File(new ItemId(destination), finalName, null, new ItemId(parent)));
    }

    private async Task SendTransferAsync(
        WebDavSession session,
        HttpMethod method,
        string source,
        string destination,
        bool overwrite,
        string? ifVersion,
        ItemId item,
        CancellationToken cancellationToken)
    {
        DavOperation operation = method == MoveMethod ? DavOperation.Move : DavOperation.Copy;
        bool isFolder = DavPath.IsFolder(source);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = NewRequest(method, session.Url(source));
            request.Headers.TryAddWithoutValidation("Destination", session.Url(destination).AbsoluteUri);
            request.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
            if (isFolder)
            {
                request.Headers.TryAddWithoutValidation("Depth", "infinity");
            }

            await ApplyIfVersionAsync(session, request, source, ifVersion, cancellationToken).ConfigureAwait(false);
            int tokens = attempt == 0
                ? ApplyLockTokens(session, request, source, includeBelow: method == MoveMethod, destination)
                : 0;
            using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 207)
            {
                await ThrowIfMultiStatusFailedAsync(session, response, operation, item, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (response.IsSuccessStatusCode)
            {
                return;
            }

            if (status == 412)
            {
                if (tokens > 0 && ifVersion is null)
                {
                    NoteLockTokensRejected(tokens);
                    continue;
                }

                // Overwrite: F with an existing destination, or a version that no longer matches.
                bool destinationExists = await StatAsync(session, DavPath.AsFile(destination), [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is not null;
                if (!overwrite && destinationExists)
                {
                    throw StorageException.AlreadyExists(new ItemId(DavPath.Parent(destination)), DavPath.Name(destination));
                }

                if (ifVersion is not null)
                    throw StorageException.Conflict(item, "its version no longer matches");
                var reason = await FailureAsync(response, request, operation, item, cancellationToken).ConfigureAwait(false);
                if (reason.Kind == StorageErrorKind.AlreadyExists)
                    throw StorageException.Conflict(item, "a transfer precondition failed without a confirmed name collision", reason);
                throw reason;
            }

            if (status is 404 or 410)
            {
                throw StorageException.NotFound(item);
            }

            throw await FailureAsync(response, request, operation, item, cancellationToken).ConfigureAwait(false);
        }

        throw StorageException.Transient($"{method.Method} could not be completed.");
    }

    /// <summary>A multistatus answer to DELETE, MOVE or COPY lists the members that failed.</summary>
    private async Task ThrowIfMultiStatusFailedAsync(WebDavSession session, HttpResponseMessage response, DavOperation operation, ItemId item, CancellationToken cancellationToken)
    {
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = new MultiStatusReader(stream);
            while (await ReadResponseAsync(reader).ConfigureAwait(false) is { } element)
            {
                DavResponse parsed = ParseResponse(element, session.RootPath);
                if (parsed.Status is { } status and >= 300)
                {
                    var error = DavErrors.Create(status, operation, operation.ToString().ToUpperInvariant(),
                        new DavErrorBody(null, parsed.Description, null), null, item);
                    // A 207 may follow successful changes to siblings. Its child failure must not cause
                    // a retry or a native handoff of the complete parent collection.
                    if (operation is DavOperation.Copy or DavOperation.Move && error.Kind == StorageErrorKind.AlreadyExists)
                        throw StorageException.Conflict(item, "the server reported a conflict within the transfer", error);
                    throw error;
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(item, nameof(item));
        options ??= DeleteOptions.Default;
        if (handle == DavPath.Root)
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        ProviderInfo info = Info;
        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("Delete into the trash");
        }

        if (options.Mode == DeleteMode.Permanent && !info.Can(ProviderCapabilities.PermanentDelete))
        {
            throw StorageException.NotSupported("Permanent delete");
        }

        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        if (DavPath.IsFolder(handle) && !options.Recursive)
        {
            // A DELETE of a collection is always recursive on the server; the contract wants the check first.
            bool hasChildren;
            using (var listing = new FolderListing(this, session, handle, new ListOptions { PageSize = 1 }, cancellationToken))
            {
                try
                {
                    ItemPage? first = await listing.NextPageAsync().ConfigureAwait(false);
                    hasChildren = first is { Items.Count: > 0 };
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
                {
                    return;
                }
            }

            if (hasChildren)
            {
                throw StorageException.NotEmpty(item);
            }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = NewRequest(HttpMethod.Delete, session.Url(handle));
            await ApplyIfVersionAsync(session, request, handle, options.IfVersion, cancellationToken).ConfigureAwait(false);
            int tokens = attempt == 0 ? ApplyLockTokens(session, request, handle, includeBelow: true) : 0;
            using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is 404 or 410)
            {
                _locks.ForgetAt(handle, includeBelow: true, session.Profile.PathComparison);
                return;
            }

            if (status == 207)
            {
                await ThrowIfMultiStatusFailedAsync(session, response, DavOperation.Delete, item, cancellationToken).ConfigureAwait(false);
                _locks.ForgetAt(handle, includeBelow: true, session.Profile.PathComparison);
                return;
            }

            if (response.IsSuccessStatusCode)
            {
                _locks.ForgetAt(handle, includeBelow: true, session.Profile.PathComparison);
                return;
            }

            if (status == 412 && tokens > 0 && options.IfVersion is null)
            {
                NoteLockTokensRejected(tokens);
                continue;
            }

            throw await FailureAsync(response, request, DavOperation.Delete, item, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(item, nameof(item));
        ProviderInfo info = Info;
        bool setModified = modifiedUtc is not null && info.Can(ProviderCapabilities.SetModifiedTime);
        bool setCreated = createdUtc is not null && info.Can(ProviderCapabilities.SetCreatedTime);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        if (modifiedUtc is null && createdUtc is null)
        {
            return await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        if ((!setModified && !setCreated) || Volatile.Read(ref _timesIneffective) == 1)
        {
            throw StorageException.NotSupported("Setting the time stamps on this server");
        }

        var values = new List<KeyValuePair<XName, string>>();
        if (session.Profile.Times == TimeConvention.UnixLastModified)
        {
            values.Add(new(DavNames.LastModifiedUnix, modifiedUtc!.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        }
        else
        {
            if (setModified)
            {
                values.Add(new(DavNames.Win32LastModifiedTime, DavProperties.FormatHttpDate(modifiedUtc!.Value)));
            }

            if (setCreated)
            {
                values.Add(new(DavNames.Win32CreationTime, DavProperties.FormatHttpDate(createdUtc!.Value)));
            }
        }

        await ProppatchAsync(session, handle, values, item, cancellationToken).ConfigureAwait(false);
        StorageItem updated = await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (setModified && updated.ModifiedUtc is { } stored
            && (stored - DavProperties.TruncateToSeconds(modifiedUtc!.Value)).Duration() > info.Limits.TimestampResolution)
        {
            // The server stored the property but kept its own time: nothing will ever be kept here.
            if (Interlocked.Exchange(ref _timesIneffective, 1) == 0)
            {
                WebDavLog.TimesNotApplied(_logger);
                StoreQuirks();
            }

            throw StorageException.NotSupported("Setting the modification time on this server");
        }

        return updated;
    }

    private async Task ProppatchAsync(WebDavSession session, string handle, IReadOnlyList<KeyValuePair<XName, string>> values, ItemId item, CancellationToken cancellationToken)
    {
        string body = DavXml.Proppatch(values);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = NewRequest(Proppatch, session.Url(handle));
            request.Content = XmlBody(body);
            int tokens = attempt == 0 ? ApplyLockTokens(session, request, handle, includeBelow: false) : 0;
            using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 412 && tokens > 0)
            {
                NoteLockTokensRejected(tokens);
                continue;
            }

            if (status is 404 or 410)
            {
                throw StorageException.NotFound(item);
            }

            if (status == 207)
            {
                Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    using var reader = new MultiStatusReader(stream);
                    while (await ReadResponseAsync(reader).ConfigureAwait(false) is { } element)
                    {
                        DavResponse parsed = ParseResponse(element, session.ServerPath(handle));
                        int? refused = null;
                        foreach (KeyValuePair<XName, string> value in values)
                        {
                            // 424 only says "not applied because another property failed"; the other one tells why.
                            if (parsed.PropertyStatus.TryGetValue(value.Key, out int propertyStatus) && propertyStatus is < 200 or >= 300
                                && (refused is null or 424))
                            {
                                refused = propertyStatus;
                            }
                        }

                        if (refused == 423)
                        {
                            throw StorageException.Locked(item);
                        }

                        if (refused is { } code)
                        {
                            throw new StorageException(StorageErrorKind.NotSupported, $"The server refused to set the time stamps (HTTP {code}).")
                            {
                                ProviderCode = code.ToString(CultureInfo.InvariantCulture),
                                ItemId = item,
                            };
                        }
                    }
                }

                return;
            }

            if (response.IsSuccessStatusCode)
            {
                return;
            }

            throw await FailureAsync(response, request, DavOperation.SetTimes, item, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        if (!Info.Can(ProviderCapabilities.SpaceInfo))
        {
            return null;
        }

        using SessionLease lease = AcquireSession();
        DavResponse? root = await StatAsync(lease.Session, DavPath.Root, [DavNames.QuotaAvailableBytes, DavNames.QuotaUsedBytes], cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The drive's root folder no longer exists.");

        // RFC 4331; negative values are the "unknown" and "unlimited" markers of Nextcloud and ownCloud.
        long? available = DavProperties.ParseLong(root.GetText(DavNames.QuotaAvailableBytes)) is >= 0 and var a ? a : null;
        long? used = DavProperties.ParseLong(root.GetText(DavNames.QuotaUsedBytes)) is >= 0 and var u ? u : null;
        if (available is null && used is null)
        {
            return null;
        }

        long? total = available is not null && used is not null ? available + used : null;
        return new SpaceInfo(total, used, available);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Info.Can(ProviderCapabilities.AccountInfo) || _credentials.Current is not { } credential)
        {
            return Task.FromResult<AccountInfo?>(null);
        }

        WebDavServerProfile profile = Profile;
        string display = profile.AccountDisplayName ?? credential.UserName;
        return Task.FromResult<AccountInfo?>(new AccountInfo
        {
            Id = profile.NextcloudUserId ?? credential.UserName,
            DisplayName = display,
            Email = credential.UserName.Contains('@', StringComparison.Ordinal) ? credential.UserName : null,
        });
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        // WebDAV has no tokens or sessions to renew; every request carries its own authentication.
        Enter(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------------------------------ listing

    /// <summary>
    /// One enumeration of a folder: PROPFIND depth 1, read response by response and handed out in pages. On
    /// Nextcloud the server is asked to paginate; elsewhere the single answer is cut into pages locally. Tolerates
    /// all three href styles, a proxy that rewrites the path prefix and servers that list more than one level.
    /// </summary>
    private sealed class FolderListing : IDisposable
    {
        private const string TokenPrefix = "ncp1|";

        private readonly WebDavStorageProvider _owner;
        private readonly WebDavSession _session;
        private readonly string _handle;
        private readonly ListOptions _options;
        private readonly CancellationToken _cancellationToken;
        private readonly int _pageSize;
        private readonly StringComparison _comparison;

        private string _requestPath;
        private HttpResponseMessage? _response;
        private MultiStatusReader? _reader;
        private Stream? _stream;
        private bool _finished;
        private bool _paginated;
        private bool _continuing;
        private long _received;
        private long _total;
        private string? _serverToken;
        private bool _firstEntry = true;

        public FolderListing(WebDavStorageProvider owner, WebDavSession session, string handle, ListOptions options, CancellationToken cancellationToken)
        {
            _owner = owner;
            _session = session;
            _handle = handle;
            _options = options;
            _cancellationToken = cancellationToken;
            _pageSize = Math.Clamp(options.PageSize ?? MaxListPageSize, 1, MaxListPageSize);
            _comparison = session.Profile.PathComparison;
            _requestPath = HrefDecoder.TrimTrailingSlash(session.ServerPath(handle));
            if (options.ContinuationToken is { } token)
            {
                ParseToken(token);
            }
        }

        /// <summary>The folder's own entry, once seen.</summary>
        public DavResponse? Self { get; private set; }

        public async Task<ItemPage?> NextPageAsync()
        {
            var items = new List<StorageItem>(Math.Min(_pageSize, 256));
            while (items.Count < _pageSize)
            {
                if (_reader is null)
                {
                    if (_finished)
                    {
                        break;
                    }

                    await StartRequestAsync().ConfigureAwait(false);
                }

                XElement? element = await ReadAsync().ConfigureAwait(false);
                if (element is null)
                {
                    CloseResponse();
                    if (_paginated && _received < _total)
                    {
                        _continuing = true;
                        continue;
                    }

                    _finished = true;
                    break;
                }

                _received++;
                DavResponse parsed = _owner.ParseResponse(element, _requestPath + "/");
                if (Classify(parsed) is { } child && (!_options.FoldersOnly || child.IsFolder))
                {
                    items.Add(child);
                }
            }

            if (items.Count == 0 && _finished)
            {
                return null;
            }

            string? token = _paginated && !(_finished || (_reader is null && _received >= _total))
                ? CreateToken()
                : null;
            return new ItemPage(items, token);
        }

        private StorageItem? Classify(DavResponse parsed)
        {
            bool first = _firstEntry;
            _firstEntry = false;
            if (parsed.Status is >= 300 && parsed.Properties.Count == 0)
            {
                // A member the server could not describe (permission, broken link): leave it out.
                return null;
            }

            if (Self is null && string.Equals(parsed.Path, _requestPath, _comparison))
            {
                Self = parsed;
                ThrowIfNotFolder(parsed);
                return null;
            }

            string parent = HrefDecoder.ParentOf(parsed.Path);
            if (string.Equals(parent, _requestPath, _comparison))
            {
                string name = HrefDecoder.LastSegment(parsed.Path);
                return name.Length == 0 ? null : ToItem(parsed, DavPath.Child(_handle, name, parsed.IsCollection), name);
            }

            if (first && Self is null && !_continuing)
            {
                // The first entry is the folder itself under another prefix (a proxy that rewrites paths).
                Self = parsed;
                _requestPath = parsed.Path;
                ThrowIfNotFolder(parsed);
            }

            // Deeper entries of a server that ignores Depth: 1 are not children.
            return null;
        }

        private void ThrowIfNotFolder(DavResponse parsed)
        {
            if (!parsed.IsCollection)
            {
                throw StorageException.WrongItemType(new ItemId(_handle), ItemKind.Folder);
            }
        }

        private async Task StartRequestAsync()
        {
            using HttpRequestMessage request = NewRequest(Propfind, _session.Url(_handle));
            request.Headers.TryAddWithoutValidation("Depth", "1");
            request.Content = XmlBody(DavXml.Propfind(_owner.ItemProperties(_session.Profile, withLocks: true)));
            if (_session.Profile.Pagination)
            {
                request.Headers.TryAddWithoutValidation("X-NC-Paginate", "true");
                request.Headers.TryAddWithoutValidation("X-NC-Paginate-Count", _pageSize.ToString(CultureInfo.InvariantCulture));
                if (_continuing && _serverToken is not null)
                {
                    request.Headers.TryAddWithoutValidation("X-NC-Paginate-Token", _serverToken);
                    request.Headers.TryAddWithoutValidation("X-NC-Paginate-Offset", _received.ToString(CultureInfo.InvariantCulture));
                }
            }

            using var watchdog = new InactivityWatchdog(_owner.RequestTimeout, _cancellationToken);
            HttpResponseMessage response = await _owner.SendAsync(
                _session.Transport, request, HttpCompletionOption.ResponseHeadersRead, watchdog, connecting: false, _cancellationToken).ConfigureAwait(false);
            try
            {
                int status = (int)response.StatusCode;
                if (status != 207)
                {
                    if (_continuing && status is 400 or 404 or 412)
                    {
                        throw new StorageException(StorageErrorKind.Conflict, "The listing can no longer be continued; it has to start again.")
                        {
                            ProviderCode = status.ToString(CultureInfo.InvariantCulture),
                        };
                    }

                    if (status is 404 or 410)
                    {
                        throw StorageException.NotFound(new ItemId(_handle));
                    }

                    throw await _owner.FailureAsync(response, request, DavOperation.List, new ItemId(_handle), _cancellationToken).ConfigureAwait(false);
                }

                if (_session.Profile.Pagination && TryReadPagination(response, out long total, out string? serverToken))
                {
                    if (!_continuing)
                    {
                        _paginated = true;
                        _total = total;
                    }

                    _serverToken = serverToken ?? _serverToken;
                }
                else if (_continuing)
                {
                    throw new StorageException(StorageErrorKind.Conflict, "The server no longer paginates this listing; it has to start again.");
                }

                Stream body = await response.Content.ReadAsStreamAsync(_cancellationToken).ConfigureAwait(false);
                _stream = new TimedReadStream(response, body, lease: null, _owner.RequestTimeout, skip: 0, limit: null, _cancellationToken);
                _response = response;
                _reader = new MultiStatusReader(_stream);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private async Task<XElement?> ReadAsync()
        {
            try
            {
                return await ReadResponseAsync(_reader!).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not StorageException and not OperationCanceledException and not OutOfMemoryException)
            {
                throw _owner.MapTransportFailure(exception, "PROPFIND", watchdog: null, connecting: false);
            }
        }

        private static bool TryReadPagination(HttpResponseMessage response, out long total, out string? token)
        {
            total = 0;
            token = null;
            if (!response.Headers.TryGetValues("X-NC-Paginate", out IEnumerable<string>? flags)
                || !flags.Any(flag => flag.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (response.Headers.TryGetValues("X-NC-Paginate-Total", out IEnumerable<string>? totals))
            {
                _ = long.TryParse(totals.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out total);
            }

            if (response.Headers.TryGetValues("X-NC-Paginate-Token", out IEnumerable<string>? tokens))
            {
                token = tokens.FirstOrDefault();
            }

            return token is not null && total > 0;
        }

        private string CreateToken()
        {
            string raw = string.Join('|', _received.ToString(CultureInfo.InvariantCulture), _total.ToString(CultureInfo.InvariantCulture), _serverToken, _handle);
            return TokenPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        }

        private void ParseToken(string token)
        {
            try
            {
                if (!_session.Profile.Pagination || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
                {
                    throw new FormatException();
                }

                string raw = Encoding.UTF8.GetString(Convert.FromBase64String(token[TokenPrefix.Length..]));
                string[] parts = raw.Split('|', 4);
                if (parts.Length != 4 || !string.Equals(parts[3], _handle, StringComparison.Ordinal))
                {
                    throw new FormatException();
                }

                _received = long.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture);
                _total = long.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture);
                _serverToken = parts[2];
                _paginated = true;
                _continuing = true;
                _firstEntry = false;
            }
            catch (FormatException exception)
            {
                throw new StorageException(StorageErrorKind.Conflict, "The listing token is not valid for this folder.", exception);
            }
        }

        private void CloseResponse()
        {
            _reader?.Dispose();
            _reader = null;
            _stream?.Dispose();
            _stream = null;
            _response = null;
        }

        public void Dispose() => CloseResponse();
    }
}

using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

/// <summary>How one <see cref="InMemoryStorageProvider"/> is connected to its store.</summary>
public sealed record InMemoryProviderOptions
{
    /// <summary>The family key the provider reports. Default <c>memory</c>.</summary>
    public string Family { get; init; } = "memory";

    /// <summary>The catalogue key the provider reports; <see langword="null"/> for none.</summary>
    public string? StorageKey { get; init; }

    /// <summary>The folder of the store the drive is rooted at. Connecting fails with <see cref="StorageErrorKind.NotFound"/> when it does not exist. Default the store's root.</summary>
    public string RootPath { get; init; } = "/";

    /// <summary>The account reported when the personality reports one.</summary>
    public AccountInfo Account { get; init; } = new() { Id = "account-1", DisplayName = "user@example.test", Email = "user@example.test" };

    /// <summary>The drive's addresses as <c>host:port</c>, primary first; empty for a storage kind without addresses.</summary>
    public IReadOnlyList<string> Addresses { get; init; } = [];

    /// <summary>The order in which to try <see cref="Addresses"/> (indexes); <see langword="null"/> for the given order.</summary>
    public IReadOnlyList<int>? AddressOrder { get; init; }

    /// <summary>The largest number of bytes one read from a content stream returns, so that callers meet short reads. Default 64 KiB.</summary>
    public int ReadChunkSize { get; init; } = 64 * 1024;

    /// <summary>The server description reported after connecting.</summary>
    public string? ServerDescription { get; init; } = "In-memory storage";

    /// <summary>A question the connect asks through <see cref="Prompt"/>; <see langword="null"/> for none.</summary>
    public UserPromptRequest? ConnectQuestion { get; init; }

    /// <summary>The prompt channel for <see cref="ConnectQuestion"/>; without one the connect fails with <see cref="StorageErrorKind.InteractionRequired"/>.</summary>
    public IUserPrompt? Prompt { get; init; }
}

/// <summary>
/// A complete <see cref="IStorageProvider"/> over an <see cref="InMemoryStore"/>: every member, every
/// optional member and every feature interface of the provider seam, shaped by an
/// <see cref="InMemoryPersonality"/> and disturbed on request by <see cref="InMemoryFaults"/>.
/// </summary>
/// <remarks>
/// A member the personality switches off behaves as the contract says for a missing capability. Calling a
/// member that needs a connection before <see cref="ConnectAsync"/> succeeded is a bug of the caller and
/// fails with <see cref="InvalidOperationException"/>. Thread-safe; deterministic.
/// </remarks>
public sealed partial class InMemoryStorageProvider : IStorageProvider
{
    private readonly InMemoryStore _store;
    private readonly InMemoryProviderOptions _options;
    private readonly InMemoryPersonality _personality;
    private readonly long _instance;
    private readonly InMemoryFeatures _features;
    private readonly InMemoryRandomWrite _randomWrite;
    private readonly ChangeFeed _changes;
    private MemNode? _root;
    private ProviderInfo _info;
    private int _connectCount;
    private int _refreshCount;
    private volatile bool _connected;
    private volatile bool _disposed;

    /// <summary>Creates a provider with a store of its own.</summary>
    /// <param name="personality">The shape to imitate; <see langword="null"/> for <see cref="InMemoryPersonality.PathAddressed"/>.</param>
    /// <param name="clock">The clock; <see langword="null"/> for the system clock.</param>
    public InMemoryStorageProvider(InMemoryPersonality? personality = null, TimeProvider? clock = null)
        : this(new InMemoryStore(personality, clock), null)
    {
    }

    /// <summary>Creates a provider on an existing store.</summary>
    /// <param name="store">The store; must not be <see langword="null"/>.</param>
    /// <param name="options">How to connect; <see langword="null"/> for the defaults.</param>
    public InMemoryStorageProvider(InMemoryStore store, InMemoryProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _options = options ?? new InMemoryProviderOptions();
        _personality = store.Personality;
        _instance = store.NextInstanceId();
        _features = new InMemoryFeatures(this);
        _randomWrite = new InMemoryRandomWrite(this);
        _changes = new ChangeFeed(this);
        _info = BuildInfo(null);
    }

    /// <summary>The store this provider is connected to.</summary>
    public InMemoryStore Store => _store;

    /// <summary>Fault injection; the same object as <see cref="InMemoryStore.Faults"/> of <see cref="Store"/>.</summary>
    public InMemoryFaults Faults => _store.Faults;

    /// <summary>How often <see cref="ConnectAsync"/> succeeded.</summary>
    public int ConnectCount => Volatile.Read(ref _connectCount);

    /// <summary>How often <see cref="RefreshSessionAsync"/> was called.</summary>
    public int RefreshCount => Volatile.Read(ref _refreshCount);

    /// <summary>True once <see cref="ConnectAsync"/> succeeded.</summary>
    public bool IsConnected => _connected;

    /// <summary>True once the provider was disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public IChangeFeed? Changes => _personality.ChangeFeed ? _changes : null;

    private object Gate => _store.Gate;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(StorageOperation.Connect, cancellationToken, requireConnection: false).ConfigureAwait(false);

        int? addressIndex = null;
        if (_options.Addresses.Count > 0)
        {
            IEnumerable<int> order = _options.AddressOrder ?? Enumerable.Range(0, _options.Addresses.Count);
            foreach (int index in order)
            {
                if (index >= 0 && index < _options.Addresses.Count && !Faults.IsAddressUnreachable(index))
                {
                    addressIndex = index;
                    break;
                }
            }

            if (addressIndex is null)
            {
                throw StorageException.Offline("none of the drive's addresses answered");
            }
        }

        if (_options.ConnectQuestion is { } question)
        {
            if (_options.Prompt is null)
            {
                throw StorageException.InteractionRequired("the connect question");
            }

            UserPromptResponse? answer = await _options.Prompt.PromptAsync(question, cancellationToken).ConfigureAwait(false);
            if (answer is null)
            {
                throw StorageException.AuthenticationCanceled();
            }
        }

        lock (Gate)
        {
            MemNode? root = _store.ResolvePath(_options.RootPath);
            if (root is null)
            {
                throw StorageException.NotFound(StoragePath.Parse(_options.RootPath));
            }

            if (!root.IsFolder)
            {
                throw new StorageException(StorageErrorKind.InvalidConfiguration, "The configured root is a file.") { SettingKey = "path" };
            }

            _root = root;
        }

        Volatile.Write(ref _info, BuildInfo(addressIndex));
        _connected = true;
        Interlocked.Increment(ref _connectCount);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(StorageOperation.GetRoot, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            return Item(LiveRoot());
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        await EnterAsync(StorageOperation.GetItem, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            MemNode? node = _store.Resolve(id);
            return node is null ? null : Item(node);
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        await EnterAsync(StorageOperation.GetChild, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            MemNode? parent = _store.Resolve(folder);
            MemNode? child = parent is { IsFolder: true } ? _store.FindChild(parent, name) : null;
            return child is null ? null : Item(child);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        options ??= ListOptions.Default;
        int pageSize = Math.Clamp(options.PageSize ?? _personality.DefaultListPageSize, 1, _personality.Limits.MaxListPageSize);
        long after = 0;
        string? token = options.ContinuationToken;
        bool first = true;

        while (true)
        {
            await EnterAsync(StorageOperation.List, cancellationToken).ConfigureAwait(false);
            ItemPage page;
            lock (Gate)
            {
                MemNode node = _store.Resolve(folder) ?? throw StorageException.NotFound(folder);
                if (!node.IsFolder)
                {
                    throw StorageException.WrongItemType(folder, ItemKind.Folder);
                }

                if (first && token is not null)
                {
                    after = ParseListToken(token, node, options.FoldersOnly) ?? throw StorageException.Conflict(folder, "the continuation token is no longer usable");
                }

                first = false;
                var items = new List<StorageItem>(Math.Min(pageSize, node.Children.Count));
                bool more = false;
                foreach (MemNode child in node.Children)
                {
                    if (child.Ordinal <= after || (options.FoldersOnly && !child.IsFolder))
                    {
                        continue;
                    }

                    if (items.Count == pageSize)
                    {
                        more = true;
                        break;
                    }

                    items.Add(Item(child));
                    after = child.Ordinal;
                }

                string? next = more && _personality.ListContinuation
                    ? string.Create(CultureInfo.InvariantCulture, $"lst:{node.Key}:{_store.ListEpoch}:{(options.FoldersOnly ? 1 : 0)}:{after}")
                    : null;
                page = new ItemPage(items, next);
                if (!more)
                {
                    token = null;
                    after = -1;
                }
            }

            yield return page;
            if (after < 0)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        await EnterAsync(StorageOperation.OpenRead, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            MemNode node = _store.Resolve(file) ?? throw StorageException.NotFound(file);
            if (node.IsFolder)
            {
                throw StorageException.WrongItemType(file, ItemKind.File);
            }

            if (options?.IfVersion is { } version && _personality.ItemVersions && !string.Equals(version, VersionOf(node), StringComparison.Ordinal))
            {
                throw StorageException.Conflict(file, "the version precondition failed");
            }

            if (offset > 0 && !_personality.RangedRead)
            {
                throw StorageException.NotSupported("a read that starts in the middle of the file");
            }

            if ((node.Flags & (ItemFlags.NotDownloadable | ItemFlags.Archived | ItemFlags.Restricted)) != 0)
            {
                throw StorageException.ContentUnavailable(file, "the service withholds the content");
            }

            if (node.Permissions is { } permissions && (permissions & ItemPermissions.Read) == 0)
            {
                throw StorageException.AccessDenied("read", file);
            }

            return OpenStream(node.Content, offset, length);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target, Stream content, long? length, UploadOptions? options, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        options ??= UploadOptions.Default;
        await EnterAsync(StorageOperation.Upload, cancellationToken).ConfigureAwait(false);
        if (length is null && !_personality.UploadUnknownLength)
        {
            throw StorageException.NotSupported("an upload of unknown length");
        }

        lock (Gate)
        {
            PrepareUpload(target, options, length);
        }

        (long AfterBytes, bool KeepPartial)? drop = Faults.TakeDrop(StorageOperation.Upload);
        byte[] bytes = await ReadContentAsync(content, length, _personality.Limits.MaxSimpleUploadSize, drop?.AfterBytes, progress, cancellationToken)
            .ConfigureAwait(false);

        lock (Gate)
        {
            return Item(CommitUpload(target, options, bytes));
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        await EnterAsync(StorageOperation.CreateFolder, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            EnsureStoreWritable();
            MemNode folder = ResolveFolder(parent);
            CheckName(folder, name);
            EnsureAllowed(folder, ItemPermissions.AddChildren, "create a folder");
            if (_store.FindChild(folder, name) is not null)
            {
                throw StorageException.AlreadyExists(parent, name);
            }

            return Item(_store.AddNode(folder, name, isFolder: true, [], null));
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newName);
        options ??= MoveOptions.Default;
        await EnterAsync(StorageOperation.Move, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            EnsureStoreWritable();
            MemNode node = _store.Resolve(item) ?? throw StorageException.NotFound(item);
            MemNode target = ResolveFolder(newParent);
            if (node == LiveRoot() || node.Parent is null)
            {
                throw StorageException.AccessDenied("move the root", item);
            }

            if (node.Parent == target && string.Equals(node.Name, newName, StringComparison.Ordinal))
            {
                return Item(node);
            }

            CheckName(target, newName);
            if (node.IsFolder && InMemoryStore.IsSameOrBelow(target, node))
            {
                throw StorageException.Conflict(item, "a folder cannot be moved into itself");
            }

            CheckVersion(node, options.IfVersion, item);
            EnsureAllowed(node, node.Parent == target ? ItemPermissions.Rename : ItemPermissions.Move, "move");
            EnsureAllowed(target, ItemPermissions.AddChildren, "move into the folder");
            EnsureUnlocked(node, item);
            string name = ResolveCollision(target, newName, options.Conflict, node, node.IsFolder);
            _store.Relocate(node, target, name);
            return Item(node);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        options ??= DeleteOptions.Default;
        await EnterAsync(StorageOperation.Delete, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            DeleteCore(item, options.Recursive, options.Mode, options.IfVersion);
        }
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength));
        }

        options ??= UploadOptions.Default;
        await EnterAsync(StorageOperation.BeginUpload, cancellationToken).ConfigureAwait(false);
        if (!_personality.UploadSessions)
        {
            throw StorageException.NotSupported(nameof(BeginUploadAsync));
        }

        if (totalLength is null && !_personality.UploadUnknownLength)
        {
            throw StorageException.NotSupported("an upload session of unknown length");
        }

        lock (Gate)
        {
            PrepareUpload(target, options, totalLength, session: true);
            ProviderLimits limits = _personality.Limits;
            long? partSize = _personality.SessionPartSize;
            if (totalLength is { } total && limits.MaxParts is { } maxParts && limits.MaxPartSize is { } maxPart
                && total > (maxPart > long.MaxValue / maxParts ? long.MaxValue : maxPart * maxParts))
            {
                throw StorageException.TooLarge(total, maxPart * maxParts);
            }

            var state = new MemSession
            {
                Token = "session-" + (++_store.Counter).ToString(CultureInfo.InvariantCulture),
                Target = target,
                Options = options,
                TotalLength = totalLength,
                PartSize = partSize,
                PartSizeDictated = partSize is not null,
                Buffer = totalLength is { } known ? new byte[known] : [],
                Expires = limits.UploadSessionLifetime is { } lifetime ? _store.Clock.GetUtcNow() + lifetime : null,
            };
            _store.Sessions[state.Token] = state;
            return new UploadSession(this, state);
        }
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        await EnterAsync(StorageOperation.ResumeUpload, cancellationToken).ConfigureAwait(false);
        if (!_personality.UploadSessions || !_personality.PersistentUploadSession)
        {
            return null;
        }

        lock (Gate)
        {
            return _store.Sessions.TryGetValue(resumeToken, out MemSession? state) && !state.Finished && !IsExpired(state)
                ? new UploadSession(this, state)
                : null;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newName);
        options ??= CopyOptions.Default;
        await EnterAsync(StorageOperation.Copy, cancellationToken).ConfigureAwait(false);
        lock (Gate)
        {
            return Item(CopyCore(item, newParent, newName, options.Conflict, options.SourceRevisionId));
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        await EnterAsync(StorageOperation.SetTimes, cancellationToken).ConfigureAwait(false);
        bool canModified = _personality.SetModifiedTime && modifiedUtc is not null;
        bool canCreated = _personality.SetCreatedTime && createdUtc is not null;
        if (!canModified && !canCreated && (modifiedUtc is not null || createdUtc is not null || (!_personality.SetModifiedTime && !_personality.SetCreatedTime)))
        {
            throw StorageException.NotSupported(nameof(SetTimesAsync));
        }

        lock (Gate)
        {
            EnsureStoreWritable();
            MemNode node = _store.Resolve(item) ?? throw StorageException.NotFound(item);
            EnsureUnlocked(node, item);
            if (canModified)
            {
                node.Modified = _store.Round(modifiedUtc!.Value);
            }

            if (canCreated)
            {
                node.Created = _store.Round(createdUtc!.Value);
            }

            if (canModified || canCreated)
            {
                _store.Touch(node, content: false);
                _store.RecordChange(ChangeKind.Upserted, node);
            }

            return Item(node);
        }
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(StorageOperation.GetSpace, cancellationToken).ConfigureAwait(false);
        if (!_personality.SpaceInfo)
        {
            return null;
        }

        lock (Gate)
        {
            long used = _store.ComputeUsedBytes();
            long trash = 0;
            foreach (MemNode node in _store.TrashBin)
            {
                trash += InMemoryStore.Sum(node);
            }

            long? total = _store.QuotaBytes;
            return new SpaceInfo(total, used, total is { } quota ? Math.Max(0, quota - used) : null, _personality.Trash ? trash : null);
        }
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(StorageOperation.GetAccount, cancellationToken).ConfigureAwait(false);
        return _personality.AccountInfo ? _options.Account : null;
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _refreshCount);
        await EnterAsync(StorageOperation.RefreshSession, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        Type type = typeof(TFeature);
        if (type == typeof(IRandomWriteOperations))
        {
            return _personality.RandomWrite || _personality.Append ? _randomWrite as TFeature : null;
        }

        bool offered =
            (type == typeof(ITrashOperations) && _personality.Trash)
            || (type == typeof(IRevisionOperations) && _personality.Revisions)
            || (type == typeof(IShareLinkOperations) && (_personality.ShareLinks || _personality.WebLinks))
            || (type == typeof(IFileLockOperations) && _personality.Locking)
            || (type == typeof(ICheckOutOperations) && _personality.CheckOut)
            || (type == typeof(IBulkOperations) && _personality.BulkOperations)
            || (type == typeof(IThumbnailSource) && _personality.Thumbnails)
            || (type == typeof(ICustomCommands) && _personality.CustomCommands);
        return offered ? _features as TFeature : null;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _connected = false;
        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ shared machinery

    internal async ValueTask EnterAsync(StorageOperation operation, CancellationToken cancellationToken, bool requireConnection = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (requireConnection && !_connected)
        {
            throw new InvalidOperationException("The provider is not connected: ConnectAsync has not succeeded.");
        }

        TimeSpan latency = Faults.Latency;
        if (latency > TimeSpan.Zero)
        {
            await Task.Delay(latency, _store.Clock, cancellationToken).ConfigureAwait(false);
        }

        if (Faults.Next(operation) is { } failure)
        {
            throw failure;
        }
    }

    internal StorageItem Item(MemNode node) => _store.ToItem(node, _root);

    private MemNode LiveRoot()
    {
        MemNode root = _root!;
        return _store.IsLive(root) ? root : throw StorageException.NotFound(StoragePath.Parse(_options.RootPath));
    }

    private string VersionOf(MemNode node) => "v" + node.Version.ToString(CultureInfo.InvariantCulture);

    private ProviderInfo BuildInfo(int? addressIndex) => new()
    {
        Family = _options.Family,
        StorageKey = _options.StorageKey,
        Capabilities = _personality.GetCapabilities(),
        Limits = _personality.Limits with { MaxParallelParts = _personality.ParallelParts ? Math.Max(1, _personality.Limits.MaxParallelParts) : 1 },
        Names = _personality.Names,
        ChangeDetection = _personality.ChangeDetection,
        ContentHashAlgorithms = _personality.HashAlgorithms,
        ServerDescription = addressIndex is null && _options.Addresses.Count > 0 ? null : _options.ServerDescription,
        AddressIndex = addressIndex,
        Address = addressIndex is { } index ? _options.Addresses[index] : null,
    };

    private Stream OpenStream(byte[] content, long offset, long? length)
    {
        long start = Math.Min(offset, content.LongLength);
        long end = length is { } wanted ? Math.Min(content.LongLength, start + wanted) : content.LongLength;
        return new ReadStream(this, content, (int)start, (int)end, Faults.TakeDrop(StorageOperation.Read)?.AfterBytes);
    }

    private long? ParseListToken(string token, MemNode folder, bool foldersOnly)
    {
        string[] parts = token.Split(':');
        if (!_personality.ListContinuation || parts.Length != 5 || parts[0] != "lst"
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long key) || key != folder.Key
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long epoch) || epoch != _store.ListEpoch
            || parts[3] != (foldersOnly ? "1" : "0")
            || !long.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out long after))
        {
            return null;
        }

        return after;
    }

    private void EnsureStoreWritable()
    {
        if (_personality.ReadOnly)
        {
            throw StorageException.ReadOnly("the in-memory store is read-only");
        }
    }

    private MemNode ResolveFolder(ItemId id)
    {
        MemNode node = _store.Resolve(id) ?? throw StorageException.NotFound(id);
        return node.IsFolder ? node : throw StorageException.WrongItemType(id, ItemKind.Folder);
    }

    private void CheckName(MemNode parent, string name)
    {
        NameProblem problem = _personality.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        if (_personality.Names.MaxPathLength is { } maxPath && _store.PathOf(parent).Length + 1 + name.Length > maxPath)
        {
            throw StorageException.InvalidName(name, "the path is too long");
        }
    }

    private void CheckVersion(MemNode node, string? ifVersion, ItemId id)
    {
        if (ifVersion is not null && _personality.ConditionalWrite && _personality.ItemVersions
            && !string.Equals(ifVersion, VersionOf(node), StringComparison.Ordinal))
        {
            throw StorageException.Conflict(id, "the version precondition failed");
        }
    }

    private static void EnsureAllowed(MemNode node, ItemPermissions needed, string operation)
    {
        if (node.Permissions is { } granted && (granted & needed) != needed)
        {
            throw StorageException.AccessDenied(operation);
        }

        if ((node.Flags & ItemFlags.ReadOnly) != 0 && (needed & (ItemPermissions.Write | ItemPermissions.Delete | ItemPermissions.Rename | ItemPermissions.Move)) != 0)
        {
            throw StorageException.AccessDenied(operation + " (the item is read-only)");
        }
    }

    /// <summary>Fails when a lock or a check-out of somebody else covers the node.</summary>
    internal void EnsureUnlocked(MemNode node, ItemId id, bool contentChange = false)
    {
        DateTimeOffset now = _store.Clock.GetUtcNow();
        for (MemNode? current = node; current is not null; current = current.Parent)
        {
            current.Locks.RemoveAll(held => held.Expires is { } expires && expires <= now);
            bool ownShared = current.Locks.Exists(held => held.Instance == _instance);
            foreach (MemLock held in current.Locks)
            {
                if (held.Instance != _instance && (current == node || held.IncludeDescendants)
                    && (held.Scope == LockScope.Exclusive || !ownShared))
                {
                    throw StorageException.Locked(id, held.Owner);
                }
            }
        }

        if (node.CheckedOutBy is not null && node.CheckOutInstance != _instance)
        {
            throw StorageException.CheckedOut(id, "the item is checked out by " + node.CheckedOutBy);
        }

        if (contentChange && _personality is { CheckOut: true, CheckOutRequired: true } && node.CheckedOutBy is null)
        {
            throw StorageException.CheckedOut(id, "the item must be checked out first");
        }
    }

    /// <summary>Applies a conflict rule to a destination name; returns the name to use after making room.</summary>
    private string ResolveCollision(MemNode parent, string name, ConflictPolicy policy, MemNode? self, bool incomingIsFolder)
    {
        MemNode? existing = _store.FindChild(parent, name);
        if (existing is null || existing == self)
        {
            return name;
        }

        switch (policy)
        {
            case ConflictPolicy.Replace:
                if (existing.IsFolder || incomingIsFolder)
                {
                    throw StorageException.WrongItemType(new ItemId(_store.IdOf(existing)), existing.IsFolder ? ItemKind.File : ItemKind.Folder);
                }

                EnsureUnlocked(existing, new ItemId(_store.IdOf(existing)));
                _store.RemovePermanently(existing);
                return name;
            case ConflictPolicy.Rename:
                return FreeName(parent, name);
            default:
                throw StorageException.AlreadyExists(new ItemId(_store.IdOf(parent)), name);
        }
    }

    internal string FreeName(MemNode parent, string name)
    {
        for (int ordinal = 1; ; ordinal++)
        {
            string candidate = WindowsNames.InsertBeforeExtension(name, string.Create(CultureInfo.InvariantCulture, $" ({ordinal})"));
            if (_store.FindChild(parent, candidate) is null)
            {
                return candidate;
            }
        }
    }

    /// <summary>Everything about an upload that can be decided before content arrives.</summary>
    private void PrepareUpload(UploadTarget target, UploadOptions options, long? length, bool session = false)
    {
        EnsureStoreWritable();
        ProviderLimits limits = _personality.Limits;
        if (length is { } size)
        {
            if (limits.MaxFileSize is { } maxFile && size > maxFile)
            {
                throw StorageException.TooLarge(size, maxFile);
            }

            if (!session && limits.MaxSimpleUploadSize is { } maxSimple && size > maxSimple)
            {
                throw StorageException.TooLarge(size, maxSimple);
            }

            if (size == 0 && !_personality.EmptyFiles)
            {
                throw StorageException.NotSupported("an empty file");
            }
        }

        if (target.Existing is { } existingId)
        {
            MemNode existing = _store.Resolve(existingId) ?? throw StorageException.NotFound(existingId);
            if (existing.IsFolder)
            {
                throw StorageException.WrongItemType(existingId, ItemKind.File);
            }

            CheckVersion(existing, options.IfVersion, existingId);
            EnsureAllowed(existing, ItemPermissions.Write, "replace the content");
            EnsureUnlocked(existing, existingId, contentChange: true);
            _store.EnsureRoom((length ?? 0) - existing.Content.LongLength);
            return;
        }

        MemNode parent = ResolveFolder(target.Parent!.Value);
        CheckName(parent, target.Name!);
        EnsureAllowed(parent, ItemPermissions.AddChildren, "create a file");
        MemNode? taken = _store.FindChild(parent, target.Name!);
        if (taken is not null)
        {
            ItemId takenId = new(_store.IdOf(taken));
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(target.Parent.Value, target.Name!);
                case ConflictPolicy.Replace when taken.IsFolder:
                    throw StorageException.WrongItemType(takenId, ItemKind.File);
                case ConflictPolicy.Replace:
                    CheckVersion(taken, options.IfVersion, takenId);
                    EnsureAllowed(taken, ItemPermissions.Write, "replace the content");
                    EnsureUnlocked(taken, takenId, contentChange: true);
                    break;
            }
        }

        _store.EnsureRoom((length ?? 0) - (taken is { IsFolder: false } && options.Conflict == ConflictPolicy.Replace ? taken.Content.LongLength : 0));
    }

    /// <summary>Stores uploaded content under its target, checking again what may have changed meanwhile.</summary>
    internal MemNode CommitUpload(UploadTarget target, UploadOptions options, byte[] bytes)
    {
        PrepareUpload(target, options, bytes.LongLength, session: true);
        if (options.ExpectedHash is { } expected
            && expected.Algorithm is HashAlgorithms.Md5 or HashAlgorithms.Sha1 or HashAlgorithms.Sha256
            && !string.Equals(expected.Value, InMemoryStore.ComputeHash(expected.Algorithm, bytes), StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.Integrity("the content does not match the expected " + expected.Algorithm + " digest");
        }

        DateTimeOffset? modified = _personality.ModifiedTimeOnUpload ? options.ModifiedUtc : null;
        DateTimeOffset? created = _personality.SetCreatedTime ? options.CreatedUtc : null;
        MemNode? node = target.Existing is { } existingId ? _store.Resolve(existingId) : null;
        if (node is null && target.Existing is null)
        {
            MemNode parent = ResolveFolder(target.Parent!.Value);
            string name = target.Name!;
            MemNode? taken = _store.FindChild(parent, name);
            if (taken is not null && options.Conflict == ConflictPolicy.Rename)
            {
                name = FreeName(parent, name);
            }
            else
            {
                node = taken;
            }

            if (node is null)
            {
                node = _store.AddNode(parent, name, isFolder: false, bytes, modified, created);
                node.MimeType = options.ContentType;
                return node;
            }
        }

        _store.SetContent(node!, bytes, modified ?? _store.Now());
        if (created is { } createdUtc)
        {
            node!.Created = _store.Round(createdUtc);
        }

        node!.MimeType = options.ContentType ?? node.MimeType;
        _store.RecordChange(ChangeKind.Upserted, node);
        return node;
    }

    internal void DeleteCore(ItemId item, bool recursive, DeleteMode mode, string? ifVersion)
    {
        EnsureStoreWritable();
        if (mode == DeleteMode.Trash && !_personality.Trash)
        {
            throw StorageException.NotSupported("deleting into a trash");
        }

        if (mode == DeleteMode.Permanent && _personality.Trash && !_personality.PermanentDelete)
        {
            throw StorageException.NotSupported("deleting past the trash");
        }

        MemNode? node = _store.Resolve(item);
        if (node is null)
        {
            return;
        }

        if (node == LiveRoot() || node.Parent is null)
        {
            throw StorageException.AccessDenied("delete the root", item);
        }

        if (node.IsFolder && node.Children.Count > 0 && !recursive)
        {
            throw StorageException.NotEmpty(item);
        }

        CheckVersion(node, ifVersion, item);
        EnsureAllowed(node, ItemPermissions.Delete, "delete");
        EnsureUnlocked(node, item);
        bool toTrash = mode == DeleteMode.Trash || (mode == DeleteMode.Default && _personality.Trash && _personality.DeleteGoesToTrash);
        if (!toTrash)
        {
            _store.RemovePermanently(node);
            return;
        }

        node.OriginalParent = node.Parent;
        node.OriginalPath = _store.PathOf(node);
        node.TrashedUtc = _store.Now();
        string trashId = _personality.Addressing == InMemoryAddressing.Id
            ? node.NativeId
            : "trash:" + (++_store.Counter).ToString(CultureInfo.InvariantCulture);
        _store.Detach(node);
        node.TrashId = trashId;
        _store.TrashBin.Add(node);
    }

    internal MemNode CopyCore(ItemId item, ItemId newParent, string newName, ConflictPolicy conflict, string? revisionId, bool bulk = false)
    {
        if (!bulk && !_personality.ServerSideCopy)
        {
            throw StorageException.NotSupported(nameof(CopyAsync));
        }

        EnsureStoreWritable();
        MemNode source = _store.Resolve(item) ?? throw StorageException.NotFound(item);
        if (!bulk && source.IsFolder && !_personality.ServerSideFolderCopy)
        {
            throw StorageException.NotSupported("copying a folder on the server");
        }

        MemNode target = ResolveFolder(newParent);
        CheckName(target, newName);
        if (source.IsFolder && InMemoryStore.IsSameOrBelow(target, source))
        {
            throw StorageException.Conflict(item, "a folder cannot be copied into itself");
        }

        EnsureAllowed(source, ItemPermissions.Copy, "copy");
        EnsureAllowed(target, ItemPermissions.AddChildren, "copy into the folder");
        byte[]? content = null;
        if (revisionId is not null && _personality.Revisions && !source.IsFolder
            && !string.Equals(revisionId, RevisionId(source.CurrentRevision), StringComparison.Ordinal))
        {
            content = (source.Revisions.Find(revision => RevisionId(revision.Id) == revisionId) ?? throw StorageException.NotFound(item)).Content;
        }

        _store.EnsureRoom(content?.LongLength ?? InMemoryStore.Sum(source));
        if (conflict == ConflictPolicy.Replace && _store.FindChild(target, newName) == source)
        {
            throw StorageException.Conflict(item, "an item cannot be replaced by its own copy");
        }

        string name = ResolveCollision(target, newName, conflict, null, source.IsFolder);
        return _store.Clone(source, target, name, content);
    }

    internal static string RevisionId(long id) => "rev-" + id.ToString(CultureInfo.InvariantCulture);

    internal bool IsExpired(MemSession session) =>
        session.Expired || (session.Expires is { } expires && expires <= _store.Clock.GetUtcNow());

    /// <summary>Reads the bytes of an upload, reporting progress and honouring a scripted connection drop.</summary>
    internal async Task<byte[]> ReadContentAsync(
        Stream content, long? length, long? limit, long? dropAfter, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        byte[] result = length is { } known ? new byte[known] : [];
        using MemoryStream? growing = length is null ? new MemoryStream() : null;
        byte[] chunk = length is null ? new byte[81920] : [];
        long total = 0;
        while (length is null || total < length)
        {
            int read = length is null
                ? await content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)
                : await content.ReadAsync(result.AsMemory((int)total, (int)Math.Min(81920, length.Value - total)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (length is not null)
                {
                    throw StorageException.Integrity("the content ended before the announced length");
                }

                break;
            }

            growing?.Write(chunk, 0, read);
            total += read;
            if (dropAfter is { } drop && total >= drop)
            {
                throw InMemoryFaults.Dropped();
            }

            if (limit is { } max && total > max)
            {
                throw StorageException.TooLarge(total, max);
            }

            progress?.Report(total);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (dropAfter is not null)
        {
            throw InMemoryFaults.Dropped();
        }

        return growing?.ToArray() ?? result;
    }

    /// <summary>A forward-only stream over a snapshot of a file's content.</summary>
    private sealed class ReadStream(InMemoryStorageProvider owner, byte[] content, int start, int end, long? dropAfter) : Stream
    {
        private int _position = start;
        private long _delivered;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Take(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => Take(buffer);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan latency = owner.Faults.ReadLatency;
            if (latency > TimeSpan.Zero)
            {
                await Task.Delay(latency, owner._store.Clock, cancellationToken).ConfigureAwait(false);
            }

            return Take(buffer.Span);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Take(Span<byte> buffer)
        {
            if (owner.Faults.Next(StorageOperation.Read) is { } failure)
            {
                throw failure;
            }

            int count = Math.Min(Math.Min(buffer.Length, end - _position), Math.Max(1, owner._options.ReadChunkSize));
            if (dropAfter is { } drop)
            {
                if (_delivered >= drop)
                {
                    throw InMemoryFaults.Dropped();
                }

                count = (int)Math.Min(count, drop - _delivered);
            }

            content.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            _delivered += count;
            return count;
        }
    }

    /// <summary>The provider's side of an upload session; the state lives in the store.</summary>
    private sealed class UploadSession(InMemoryStorageProvider owner, MemSession state) : IUploadSession
    {
        private long _committed = state.Committed;
        private bool _disposed;

        public string? ResumeToken => owner._personality.PersistentUploadSession ? state.Token : null;

        public long? PartSize => state.PartSizeDictated ? state.PartSize : null;

        public long CommittedBytes => Interlocked.Read(ref _committed);

        public DateTimeOffset? ExpiresUtc => state.Expires;

        public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(content);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            await EnterAsync(StorageOperation.WritePart, cancellationToken).ConfigureAwait(false);
            InMemoryPersonality personality = owner._personality;
            ProviderLimits limits = personality.Limits;
            lock (owner.Gate)
            {
                EnsureAlive();
                if (!personality.ParallelParts && offset != state.Committed)
                {
                    throw StorageException.Conflict(default, string.Create(CultureInfo.InvariantCulture, $"the service expects offset {state.Committed}, not {offset}"));
                }

                if (limits.MaxPartSize is { } maxPart && length > maxPart)
                {
                    throw StorageException.TooLarge(length, maxPart);
                }

                if (!isLast)
                {
                    if (length < limits.MinPartSize || length % Math.Max(1, limits.PartAlignment) != 0
                        || (state.PartSizeDictated && length != state.PartSize) || length == 0)
                    {
                        throw new ArgumentException("The part size does not respect the provider's limits.", nameof(length));
                    }

                    if (personality.ParallelParts)
                    {
                        state.PartSize ??= length;
                        if (offset % state.PartSize.Value != 0)
                        {
                            throw StorageException.Conflict(default, "the offset is not a multiple of the part size");
                        }
                    }
                }

                if (state.TotalLength is { } total && offset + length > total)
                {
                    throw StorageException.TooLarge(offset + length, total);
                }

                if (limits.MaxParts is { } maxParts && state.PartCount >= maxParts)
                {
                    throw StorageException.TooLarge();
                }

                owner._store.EnsureRoom(length);
            }

            (long AfterBytes, bool KeepPartial)? drop = owner.Faults.TakeDrop(StorageOperation.WritePart);
            byte[] bytes = await owner.ReadContentAsync(content, length, null, null, progress, cancellationToken).ConfigureAwait(false);

            lock (owner.Gate)
            {
                EnsureAlive();
                if (drop is { } dropped)
                {
                    if (dropped.KeepPartial && !personality.ParallelParts)
                    {
                        long alignment = Math.Max(1, limits.PartAlignment);
                        long kept = Math.Min(dropped.AfterBytes, length) / alignment * alignment;
                        Store(offset, bytes.AsSpan(0, (int)kept));
                        state.Committed = offset + kept;
                    }

                    throw InMemoryFaults.Dropped();
                }

                Store(offset, bytes);
                state.PartCount++;
                if (isLast)
                {
                    state.FinalLength = offset + length;
                }

                if (personality.ParallelParts)
                {
                    state.Ranges[offset] = length;
                    long contiguous = 0;
                    foreach (KeyValuePair<long, long> range in state.Ranges)
                    {
                        if (range.Key != contiguous)
                        {
                            break;
                        }

                        contiguous += range.Value;
                    }

                    state.Committed = contiguous;
                }
                else
                {
                    state.Committed = offset + length;
                }

                Interlocked.Exchange(ref _committed, state.Committed);
            }
        }

        public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
        {
            await EnterAsync(StorageOperation.QueryCommitted, cancellationToken).ConfigureAwait(false);
            lock (owner.Gate)
            {
                EnsureAlive();
                Interlocked.Exchange(ref _committed, state.Committed);
                return state.Committed;
            }
        }

        public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
        {
            await EnterAsync(StorageOperation.CompleteUpload, cancellationToken).ConfigureAwait(false);
            lock (owner.Gate)
            {
                EnsureAlive();
                long length = state.FinalLength ?? state.TotalLength
                    ?? throw new InvalidOperationException("The last part was not sent yet.");
                if (state.Committed != length || (state.TotalLength is { } total && total != length))
                {
                    throw new InvalidOperationException("Not all parts were sent yet.");
                }

                try
                {
                    byte[] bytes = state.Buffer.Length == length ? state.Buffer : state.Buffer.AsSpan(0, (int)length).ToArray();
                    MemNode node = owner.CommitUpload(state.Target, state.Options, bytes);
                    Finish();
                    return owner.Item(node);
                }
                catch (StorageException exception) when (!exception.IsTransient)
                {
                    Finish();
                    throw;
                }
            }
        }

        public async Task AbortAsync(CancellationToken cancellationToken)
        {
            // A failed abort request (injected fault) propagates; the service then keeps the session until it expires.
            await EnterAsync(StorageOperation.AbortUpload, cancellationToken).ConfigureAwait(false);
            lock (owner.Gate)
            {
                Finish();
            }
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }

        private ValueTask EnterAsync(StorageOperation operation, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return owner.EnterAsync(operation, cancellationToken);
        }

        private void EnsureAlive()
        {
            if (state.Finished && !state.Expired)
            {
                throw new InvalidOperationException("The upload session was already completed or aborted.");
            }

            if (state.Finished || owner.IsExpired(state))
            {
                state.Expired = true;
                state.Finished = true;
                state.Buffer = [];
                throw StorageException.SessionExpired();
            }
        }

        private void Store(long offset, ReadOnlySpan<byte> bytes)
        {
            long needed = offset + bytes.Length;
            if (state.Buffer.LongLength < needed)
            {
                byte[] grown = new byte[Math.Max(needed, Math.Min(int.MaxValue / 2, state.Buffer.LongLength * 2))];
                state.Buffer.CopyTo(grown, 0);
                state.Buffer = grown;
            }

            bytes.CopyTo(state.Buffer.AsSpan((int)offset));
        }

        private void Finish()
        {
            state.Finished = true;
            state.Buffer = [];
            owner._store.Sessions.Remove(state.Token);
        }
    }

    /// <summary>The change feed over the store's change log.</summary>
    private sealed class ChangeFeed(InMemoryStorageProvider owner) : IChangeFeed
    {
        public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.Changes, cancellationToken).ConfigureAwait(false);
            lock (owner.Gate)
            {
                return owner._store.CurrentCursor();
            }
        }

        public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(cursor);
            await owner.EnterAsync(StorageOperation.Changes, cancellationToken).ConfigureAwait(false);
            lock (owner.Gate)
            {
                return owner._store.ReadChanges(cursor, owner.LiveRoot());
            }
        }

        public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(cursor);
            await owner.EnterAsync(StorageOperation.Changes, cancellationToken).ConfigureAwait(false);
            if (!owner._personality.ChangeLongPoll)
            {
                await Task.Delay(timeout, owner._store.Clock, cancellationToken).ConfigureAwait(false);
                return true;
            }

            Task signal;
            lock (owner.Gate)
            {
                if (owner._store.HasChangesAfter(cursor, out signal))
                {
                    return true;
                }
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delay = Task.Delay(timeout, owner._store.Clock, linked.Token);
            Task finished = await Task.WhenAny(signal, delay).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await linked.CancelAsync().ConfigureAwait(false);
            return finished == signal;
        }
    }
}

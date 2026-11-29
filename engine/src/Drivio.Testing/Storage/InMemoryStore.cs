using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

/// <summary>
/// The remote side of the in-memory provider: one tree of folders and files with its trash, versions,
/// links, locks, upload sessions and change log. Several <see cref="InMemoryStorageProvider"/> instances can
/// be connected to one store, as several clients are to one service.
/// </summary>
/// <remarks>
/// The public members are "the other client": they change the store behind the back of every connected
/// provider (and are reported by the change feed like any other change). Paths given to them are
/// '/'-separated and start at the store's root; names are matched as the personality matches them.
/// Everything is thread-safe and deterministic: identifiers and versions are counters, times come from the
/// clock the store was created with.
/// </remarks>
public sealed class InMemoryStore
{
    private readonly Dictionary<string, MemNode> _byId = new(StringComparer.Ordinal);
    private readonly List<ChangeRecord> _changes = [];
    private long _keyCounter;
    private long _versionCounter;
    private long _ordinalCounter;
    private long _instanceCounter;
    private long _changeSeq;
    private long _cursorEpoch;
    private TaskCompletionSource _changeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Creates an empty store.</summary>
    /// <param name="personality">The shape to imitate; <see langword="null"/> for <see cref="InMemoryPersonality.PathAddressed"/>.</param>
    /// <param name="clock">The clock for time stamps, latency and expiry; <see langword="null"/> for the system clock.</param>
    /// <exception cref="ArgumentException">The personality contradicts itself.</exception>
    public InMemoryStore(InMemoryPersonality? personality = null, TimeProvider? clock = null)
    {
        Personality = personality ?? InMemoryPersonality.PathAddressed;
        Personality.Validate();
        Clock = clock ?? TimeProvider.System;
        Root = new MemNode { Key = ++_keyCounter, NativeId = "root", Name = string.Empty, IsFolder = true };
        Root.Modified = Root.Created = Now();
        Root.Version = ++_versionCounter;
        _byId[Root.NativeId] = Root;
    }

    /// <summary>The shape this store imitates.</summary>
    public InMemoryPersonality Personality { get; }

    /// <summary>The clock of the store.</summary>
    public TimeProvider Clock { get; }

    /// <summary>Fault injection for every provider on this store.</summary>
    public InMemoryFaults Faults { get; } = new();

    /// <summary>
    /// The capacity of the account in bytes; <see langword="null"/> for unlimited. An upload that would
    /// exceed it fails with <see cref="StorageErrorKind.QuotaExceeded"/>. The trash counts.
    /// </summary>
    public long? QuotaBytes { get; set; }

    /// <summary>The number of live files and folders below the root.</summary>
    public int ItemCount
    {
        get
        {
            lock (Gate)
            {
                return Count(Root) - 1;
            }
        }
    }

    /// <summary>The bytes all files hold, the trash included.</summary>
    public long UsedBytes
    {
        get
        {
            lock (Gate)
            {
                return ComputeUsedBytes();
            }
        }
    }

    internal object Gate { get; } = new();

    internal MemNode Root { get; }

    internal List<MemNode> TrashBin { get; } = [];

    internal Dictionary<string, MemSession> Sessions { get; } = new(StringComparer.Ordinal);

    internal long Counter { get; set; }

    internal long ListEpoch { get; private set; }

    internal StringComparison NameComparison =>
        Personality.CaseSensitiveNames ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>Connects a new provider to this store.</summary>
    /// <param name="options">Root folder, account, addresses; <see langword="null"/> for the defaults.</param>
    /// <returns>A provider that is not connected yet.</returns>
    public InMemoryStorageProvider CreateProvider(InMemoryProviderOptions? options = null) => new(this, options);

    /// <summary>Creates a file or replaces its content, creating missing parent folders - a change made by another client.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="content">The new content; must not be <see langword="null"/>.</param>
    /// <param name="modifiedUtc">The modification time to record; <see langword="null"/> for now.</param>
    /// <returns>The file as the store now has it.</returns>
    /// <exception cref="InvalidOperationException">A folder is in the way.</exception>
    public StorageItem WriteFile(string path, byte[] content, DateTimeOffset? modifiedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        lock (Gate)
        {
            (MemNode parent, string name) = EnsureParent(path);
            MemNode? node = FindChild(parent, name);
            if (node is null)
            {
                node = AddNode(parent, name, isFolder: false, (byte[])content.Clone(), modifiedUtc);
            }
            else if (node.IsFolder)
            {
                throw new InvalidOperationException($"'{path}' is a folder.");
            }
            else
            {
                SetContent(node, (byte[])content.Clone(), modifiedUtc ?? Now());
                RecordChange(ChangeKind.Upserted, node);
            }

            return ToItem(node, null);
        }
    }

    /// <summary>Creates a file with UTF-8 text or replaces its content; see <see cref="WriteFile(string, byte[], DateTimeOffset?)"/>.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="text">The text.</param>
    /// <returns>The file as the store now has it.</returns>
    public StorageItem WriteFile(string path, string text) => WriteFile(path, Encoding.UTF8.GetBytes(text ?? string.Empty));

    /// <summary>Adds one more file under a name that may already be taken. Needs a personality with duplicate names.</summary>
    /// <param name="path">The path of the file; its name may exist already.</param>
    /// <param name="content">The content.</param>
    /// <returns>The new file.</returns>
    /// <exception cref="InvalidOperationException">The personality does not allow duplicate names.</exception>
    public StorageItem AddDuplicate(string path, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!Personality.DuplicateNames)
        {
            throw new InvalidOperationException("This personality does not allow duplicate names.");
        }

        lock (Gate)
        {
            (MemNode parent, string name) = EnsureParent(path);
            return ToItem(AddNode(parent, name, isFolder: false, (byte[])content.Clone(), null), null);
        }
    }

    /// <summary>Creates a folder and its missing parents; does nothing when it exists.</summary>
    /// <param name="path">The path of the folder.</param>
    /// <returns>The folder.</returns>
    /// <exception cref="InvalidOperationException">A file is in the way.</exception>
    public StorageItem CreateFolder(string path)
    {
        lock (Gate)
        {
            return ToItem(EnsureFolder(path), null);
        }
    }

    /// <summary>Deletes a file or a folder with everything below, bypassing the trash.</summary>
    /// <param name="path">The path.</param>
    /// <returns>True when something was deleted.</returns>
    public bool Delete(string path)
    {
        lock (Gate)
        {
            MemNode? node = ResolvePath(path);
            if (node is null || node == Root)
            {
                return false;
            }

            RemovePermanently(node);
            return true;
        }
    }

    /// <summary>Renames or moves an item; the parent of the new path must exist and the new name must be free.</summary>
    /// <param name="path">The current path.</param>
    /// <param name="newPath">The new path.</param>
    /// <returns>The item in its new place.</returns>
    /// <exception cref="InvalidOperationException">The item or the new parent does not exist, or the new name is taken.</exception>
    public StorageItem Move(string path, string newPath)
    {
        lock (Gate)
        {
            MemNode node = ResolvePath(path) ?? throw new InvalidOperationException($"'{path}' does not exist.");
            StoragePath target = StoragePath.Parse(newPath);
            MemNode parent = ResolvePath(target.Parent.Value) ?? throw new InvalidOperationException($"'{target.Parent}' does not exist.");
            MemNode? taken = FindChild(parent, target.Name);
            if (taken is not null && taken != node && !Personality.DuplicateNames)
            {
                throw new InvalidOperationException($"'{newPath}' exists.");
            }

            Relocate(node, parent, target.Name);
            return ToItem(node, null);
        }
    }

    /// <summary>Reads a file's current content.</summary>
    /// <param name="path">The path.</param>
    /// <returns>A copy of the content, or <see langword="null"/> when there is no such file.</returns>
    public byte[]? ReadFile(string path)
    {
        lock (Gate)
        {
            MemNode? node = ResolvePath(path);
            return node is { IsFolder: false } ? (byte[])node.Content.Clone() : null;
        }
    }

    /// <summary>Tells whether a file or folder exists.</summary>
    /// <param name="path">The path.</param>
    /// <returns>True when it exists.</returns>
    public bool Exists(string path)
    {
        lock (Gate)
        {
            return ResolvePath(path) is not null;
        }
    }

    /// <summary>Returns an item as a provider rooted at the store's root would report it.</summary>
    /// <param name="path">The path.</param>
    /// <returns>The item, or <see langword="null"/> when nothing exists there.</returns>
    public StorageItem? GetItem(string path)
    {
        lock (Gate)
        {
            MemNode? node = ResolvePath(path);
            return node is null ? null : ToItem(node, null);
        }
    }

    /// <summary>Lists the names of a folder's children in the store's order.</summary>
    /// <param name="path">The folder.</param>
    /// <returns>The names; empty when the folder does not exist.</returns>
    public IReadOnlyList<string> ListNames(string path)
    {
        lock (Gate)
        {
            MemNode? node = ResolvePath(path);
            return node is null ? [] : [.. node.Children.Select(child => child.Name)];
        }
    }

    /// <summary>Sets the flags the store itself keeps for an item (read-only, not downloadable, archived, restricted and so on).</summary>
    /// <param name="path">The item.</param>
    /// <param name="flags">The flags; state flags the store derives (locked, trashed, versioned) are added by it.</param>
    public void SetFlags(string path, ItemFlags flags) => Change(path, node => node.Flags = flags);

    /// <summary>Sets what the signed-in account may do with an item; <see langword="null"/> for "not reported".</summary>
    /// <param name="path">The item.</param>
    /// <param name="permissions">The permissions.</param>
    public void SetPermissions(string path, ItemPermissions? permissions) => Change(path, node => node.Permissions = permissions);

    /// <summary>Takes an exclusive lock on an item in the name of another user.</summary>
    /// <param name="path">The item.</param>
    /// <param name="owner">The holder shown to others.</param>
    /// <param name="includeDescendants">For folders: cover everything below.</param>
    /// <returns>The lock token.</returns>
    public string LockAsOther(string path, string owner, bool includeDescendants = false)
    {
        lock (Gate)
        {
            MemNode node = ResolvePath(path) ?? throw new InvalidOperationException($"'{path}' does not exist.");
            var memLock = new MemLock
            {
                Token = "lock-" + (++Counter).ToString(CultureInfo.InvariantCulture),
                Owner = owner,
                Scope = LockScope.Exclusive,
                IncludeDescendants = includeDescendants,
                Instance = 0,
            };
            node.Locks.Add(memLock);
            Touch(node, content: false);
            RecordChange(ChangeKind.Upserted, node);
            return memLock.Token;
        }
    }

    /// <summary>Removes every lock and check-out on an item, as an administrator of the service would.</summary>
    /// <param name="path">The item.</param>
    /// <returns>True when something was removed.</returns>
    public bool ReleaseLocksAndCheckOut(string path)
    {
        lock (Gate)
        {
            MemNode node = ResolvePath(path) ?? throw new InvalidOperationException($"'{path}' does not exist.");
            bool changed = node.Locks.Count > 0 || node.CheckedOutBy is not null;
            node.Locks.Clear();
            node.CheckedOutBy = null;
            node.CheckOutSnapshot = null;
            if (changed)
            {
                Touch(node, content: false);
                RecordChange(ChangeKind.Upserted, node);
            }

            return changed;
        }
    }

    /// <summary>The store path of an item, from a handle a provider on this store handed out.</summary>
    /// <param name="id">The handle.</param>
    /// <returns>The '/'-separated path from the store's root, or <see langword="null"/> when the handle names no live item.</returns>
    public string? GetPath(ItemId id)
    {
        lock (Gate)
        {
            MemNode? node = Resolve(id);
            return node is null ? null : PathOf(node);
        }
    }

    /// <summary>Checks a file out in the name of another user.</summary>
    /// <param name="path">The file.</param>
    /// <param name="user">The holder shown to others.</param>
    public void CheckOutAsOther(string path, string user) => Change(path, node =>
    {
        node.CheckedOutBy = user;
        node.CheckOutInstance = 0;
        node.CheckOutSnapshot = node.Content;
    });

    /// <summary>Makes the service forget every open upload session: their next request fails with <see cref="StorageErrorKind.SessionExpired"/>.</summary>
    public void ExpireUploadSessions()
    {
        lock (Gate)
        {
            foreach (MemSession session in Sessions.Values)
            {
                session.Expired = true;
            }
        }
    }

    /// <summary>Makes every change cursor handed out so far too old: the next batch asks for a reset.</summary>
    public void ExpireChangeCursors()
    {
        lock (Gate)
        {
            _cursorEpoch++;
        }
    }

    /// <summary>Makes every listing continuation token handed out so far unusable.</summary>
    public void InvalidateListTokens()
    {
        lock (Gate)
        {
            ListEpoch++;
        }
    }

    // ------------------------------------------------------------------ internals (callers hold Gate)

    internal long NextInstanceId() => Interlocked.Increment(ref _instanceCounter);

    internal DateTimeOffset Now()
    {
        DateTimeOffset now = Clock.GetUtcNow();
        long resolution = Math.Max(1, Personality.Limits.TimestampResolution.Ticks);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % resolution), TimeSpan.Zero);
    }

    internal DateTimeOffset Round(DateTimeOffset time)
    {
        long resolution = Math.Max(1, Personality.Limits.TimestampResolution.Ticks);
        return new DateTimeOffset(time.UtcTicks - (time.UtcTicks % resolution), TimeSpan.Zero);
    }

    internal MemNode? ResolvePath(string? path)
    {
        MemNode current = Root;
        foreach (string segment in StoragePath.Parse(path).Segments)
        {
            MemNode? next = current.IsFolder ? FindChild(current, segment) : null;
            if (next is null)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    internal MemNode? Resolve(ItemId id)
    {
        if (id.IsEmpty)
        {
            return null;
        }

        if (Personality.Addressing == InMemoryAddressing.Path)
        {
            return id.Value.StartsWith('/') ? ResolvePath(id.Value) : null;
        }

        return _byId.TryGetValue(id.Value, out MemNode? node) && IsLive(node) ? node : null;
    }

    internal MemNode? ResolveTrashed(ItemId id)
    {
        foreach (MemNode node in TrashBin)
        {
            if (string.Equals(node.TrashId, id.Value, StringComparison.Ordinal))
            {
                return node;
            }
        }

        return null;
    }

    internal bool IsLive(MemNode node)
    {
        for (MemNode? current = node; current is not null; current = current.Parent)
        {
            if (current == Root)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsSameOrBelow(MemNode node, MemNode ancestor)
    {
        for (MemNode? current = node; current is not null; current = current.Parent)
        {
            if (current == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    internal string PathOf(MemNode node)
    {
        if (node.Parent is null)
        {
            return "/";
        }

        var names = new Stack<string>();
        for (MemNode current = node; current.Parent is not null; current = current.Parent)
        {
            names.Push(current.Name);
        }

        return "/" + string.Join('/', names);
    }

    internal string IdOf(MemNode node) =>
        Personality.Addressing == InMemoryAddressing.Path ? PathOf(node) : node.NativeId;

    /// <summary>The child with this name; among several the most recently modified, then the newest.</summary>
    internal MemNode? FindChild(MemNode folder, string name)
    {
        MemNode? best = null;
        foreach (MemNode child in folder.Children)
        {
            if (string.Equals(child.Name, name, NameComparison)
                && (best is null || child.Modified > best.Modified || (child.Modified == best.Modified && child.Ordinal > best.Ordinal)))
            {
                best = child;
            }
        }

        return best;
    }

    internal MemNode AddNode(MemNode parent, string name, bool isFolder, byte[] content, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc = null)
    {
        DateTimeOffset now = Now();
        var node = new MemNode
        {
            Key = ++_keyCounter,
            Name = name,
            IsFolder = isFolder,
            Content = content,
            Parent = parent,
            Modified = Round(modifiedUtc ?? now),
            Created = Round(createdUtc ?? now),
            Version = ++_versionCounter,
            ContentVersion = ++_versionCounter,
            CurrentRevision = ++Counter,
            Ordinal = ++_ordinalCounter,
        };
        node.NativeId = "id-" + node.Key.ToString(CultureInfo.InvariantCulture);
        _byId[node.NativeId] = node;
        parent.Children.Add(node);
        TouchFolders(parent);
        RecordChange(ChangeKind.Upserted, node);
        return node;
    }

    /// <summary>Replaces a file's content; the old content becomes an earlier version when versions are kept.</summary>
    internal void SetContent(MemNode node, byte[] content, DateTimeOffset modifiedUtc, string? author = null, string? comment = null)
    {
        if (Personality.Revisions)
        {
            node.Revisions.Add(new MemRevision
            {
                Id = node.CurrentRevision,
                Content = node.Content,
                Modified = node.Modified,
                Version = node.Version,
                Author = node.RevisionAuthor,
                Comment = node.RevisionComment,
            });
        }

        node.Content = content;
        node.Hashes = null;
        node.Modified = Round(modifiedUtc);
        node.CurrentRevision = ++Counter;
        node.RevisionAuthor = author;
        node.RevisionComment = comment;
        node.ContentVersion = ++_versionCounter;
        Touch(node, content: true);
    }

    /// <summary>Gives an item a new version token and lets its folders know.</summary>
    internal void Touch(MemNode node, bool content)
    {
        _ = content;
        node.Version = ++_versionCounter;
        if (node.Parent is not null)
        {
            TouchFolders(node.Parent);
        }
    }

    internal void TouchFolders(MemNode folder)
    {
        if (!Personality.FolderVersion && !Personality.RecursiveFolderVersion)
        {
            return;
        }

        folder.Version = ++_versionCounter;
        if (Personality.RecursiveFolderVersion)
        {
            for (MemNode? current = folder.Parent; current is not null; current = current.Parent)
            {
                current.Version = ++_versionCounter;
            }
        }
    }

    /// <summary>Moves a node to another folder and/or name, re-issuing handles where the personality says so.</summary>
    internal void Relocate(MemNode node, MemNode newParent, string newName)
    {
        string oldId = IdOf(node);
        MemNode oldParent = node.Parent!;
        if (oldParent != newParent)
        {
            oldParent.Children.Remove(node);
            node.Parent = newParent;
            node.Ordinal = ++_ordinalCounter;
            newParent.Children.Add(node);
            TouchFolders(oldParent);
        }

        node.Name = newName;
        if (Personality.Addressing == InMemoryAddressing.Id && !Personality.StableIds)
        {
            Reissue(node);
        }

        Touch(node, content: false);
        string newId = IdOf(node);
        if (!string.Equals(oldId, newId, StringComparison.Ordinal))
        {
            RecordChange(ChangeKind.Deleted, node, oldId);
        }

        RecordChange(ChangeKind.Upserted, node);
    }

    /// <summary>Takes a node out of the live tree without forgetting it (used for the trash).</summary>
    internal void Detach(MemNode node)
    {
        string id = IdOf(node);
        MemNode parent = node.Parent!;
        parent.Children.Remove(node);
        node.Parent = null;
        TouchFolders(parent);
        RecordChange(ChangeKind.Deleted, node, id);
    }

    /// <summary>Puts a detached node back into the live tree.</summary>
    internal void Attach(MemNode node, MemNode parent, string name)
    {
        node.Parent = parent;
        node.Name = name;
        node.Ordinal = ++_ordinalCounter;
        parent.Children.Add(node);
        Touch(node, content: false);
        RecordChange(ChangeKind.Upserted, node);
    }

    internal void RemovePermanently(MemNode node)
    {
        if (node.Parent is not null)
        {
            Detach(node);
        }

        Forget(node);
    }

    internal void Forget(MemNode node)
    {
        _byId.Remove(node.NativeId);
        foreach (MemNode child in node.Children)
        {
            Forget(child);
        }
    }

    /// <summary>Copies a node with everything below it into a folder; versions, links and locks are not copied.</summary>
    internal MemNode Clone(MemNode source, MemNode parent, string name, byte[]? content = null)
    {
        MemNode copy = AddNode(parent, name, source.IsFolder, content ?? source.Content, source.Modified, null);
        copy.MimeType = source.MimeType;
        foreach (MemNode child in source.Children.ToArray())
        {
            Clone(child, copy, child.Name);
        }

        return copy;
    }

    internal long ComputeUsedBytes()
    {
        long total = Sum(Root);
        foreach (MemNode node in TrashBin)
        {
            total += Sum(node);
        }

        return total;
    }

    internal static long Sum(MemNode node)
    {
        long total = node.Content.LongLength;
        foreach (MemNode child in node.Children)
        {
            total += Sum(child);
        }

        return total;
    }

    internal void EnsureRoom(long additionalBytes)
    {
        if (QuotaBytes is { } quota && additionalBytes > 0 && ComputeUsedBytes() + additionalBytes > quota)
        {
            throw StorageException.QuotaExceeded("the in-memory store is full");
        }
    }

    internal StorageItem ToItem(MemNode node, MemNode? driveRoot)
    {
        InMemoryPersonality personality = Personality;
        bool isRoot = node == (driveRoot ?? Root);
        ItemFlags flags = node.Flags;
        if (node.Locks.Count > 0)
        {
            flags |= ItemFlags.Locked;
        }

        if (node.CheckedOutBy is not null)
        {
            flags |= ItemFlags.CheckedOut;
        }

        if (node.Links.Count > 0)
        {
            flags |= ItemFlags.Shared;
        }

        if (!node.IsFolder && personality.Revisions)
        {
            flags |= ItemFlags.Versioned;
        }

        if (personality.Thumbnails && HasThumbnail(node))
        {
            flags |= ItemFlags.HasThumbnail;
        }

        if (node.TrashId is not null)
        {
            flags |= ItemFlags.Trashed;
        }

        string id = node.TrashId ?? IdOf(node);
        return new StorageItem
        {
            Id = new ItemId(id),
            ParentId = isRoot || node.Parent is null ? null : new ItemId(IdOf(node.Parent)),
            Name = isRoot ? string.Empty : node.Name,
            Kind = node.IsFolder ? ItemKind.Folder : ItemKind.File,
            Size = node.IsFolder ? null : node.Content.LongLength,
            ModifiedUtc = node.Modified,
            CreatedUtc = personality.ReportsCreatedTime ? node.Created : null,
            Version = personality.ItemVersions ? "v" + node.Version.ToString(CultureInfo.InvariantCulture) : null,
            ContentVersion = personality.ItemVersions && personality.SeparateContentVersion && !node.IsFolder
                ? "c" + node.ContentVersion.ToString(CultureInfo.InvariantCulture)
                : null,
            Hashes = node.IsFolder ? [] : GetHashes(node),
            Flags = flags,
            Permissions = node.Permissions,
            MimeType = node.MimeType,
            WebUrl = personality.WebLinks ? WebUrlOf(node) : null,
            ChildCount = node.IsFolder ? node.Children.Count : null,
        };
    }

    internal static Uri WebUrlOf(MemNode node) =>
        new("https://storage.invalid/view/" + node.Key.ToString(CultureInfo.InvariantCulture));

    internal static bool HasThumbnail(MemNode node)
    {
        if (node.IsFolder || node.Content.Length == 0)
        {
            return false;
        }

        string name = node.Name;
        return name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ComputeHash(string algorithm, byte[] content) => Convert.ToHexStringLower(algorithm switch
    {
        HashAlgorithms.Md5 => MD5.HashData(content),
        HashAlgorithms.Sha1 => SHA1.HashData(content),
        _ => SHA256.HashData(content),
    });

    internal void RecordChange(ChangeKind kind, MemNode node, string? id = null)
    {
        _changes.Add(new ChangeRecord(++_changeSeq, kind, id ?? IdOf(node), node));
        TaskCompletionSource signal = _changeSignal;
        _changeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult();
    }

    internal string CurrentCursor() => Cursor(_changeSeq);

    internal bool HasChangesAfter(string cursor, out Task signal)
    {
        signal = _changeSignal.Task;
        return !TryParseCursor(cursor, out long seq) || seq < _changeSeq;
    }

    internal ChangeBatch ReadChanges(string cursor, MemNode driveRoot)
    {
        if (!TryParseCursor(cursor, out long seq) || seq > _changeSeq)
        {
            return new ChangeBatch([], CurrentCursor(), HasMore: false, ResetRequired: true);
        }

        var changes = new List<Change>();
        long last = seq;
        foreach (ChangeRecord record in _changes)
        {
            if (record.Seq <= seq)
            {
                continue;
            }

            if (changes.Count >= Personality.ChangeBatchSize)
            {
                break;
            }

            last = record.Seq;
            if (record.Kind == ChangeKind.Deleted)
            {
                changes.Add(new Change(ChangeKind.Deleted, new ItemId(record.Id), null));
            }
            else if (IsLive(record.Node) && IsSameOrBelow(record.Node, driveRoot)
                && string.Equals(IdOf(record.Node), record.Id, StringComparison.Ordinal))
            {
                changes.Add(new Change(
                    ChangeKind.Upserted, new ItemId(record.Id), Personality.ChangesIncludeItems ? ToItem(record.Node, driveRoot) : null));
            }
        }

        return new ChangeBatch(changes, Cursor(last), HasMore: last < _changeSeq);
    }

    private string Cursor(long seq) => string.Create(CultureInfo.InvariantCulture, $"cur-{_cursorEpoch}-{seq}");

    /// <summary>Reads a cursor; one of an earlier epoch (see <see cref="ExpireChangeCursors"/>) is not usable.</summary>
    private bool TryParseCursor(string? cursor, out long seq)
    {
        seq = 0;
        string[] parts = cursor?.Split('-') ?? [];
        return parts.Length == 3 && parts[0] == "cur"
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long epoch) && epoch == _cursorEpoch
            && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    private IReadOnlyList<ContentHash> GetHashes(MemNode node)
    {
        if (Personality.HashAlgorithms.Count == 0)
        {
            return [];
        }

        return node.Hashes ??= [.. Personality.HashAlgorithms.Select(algorithm => new ContentHash(algorithm, ComputeHash(algorithm, node.Content)))];
    }

    private void Reissue(MemNode node)
    {
        _byId.Remove(node.NativeId);
        node.NativeId = "id-" + (++_keyCounter).ToString(CultureInfo.InvariantCulture);
        _byId[node.NativeId] = node;
        foreach (MemNode child in node.Children)
        {
            Reissue(child);
        }
    }

    private void Change(string path, Action<MemNode> change)
    {
        lock (Gate)
        {
            MemNode node = ResolvePath(path) ?? throw new InvalidOperationException($"'{path}' does not exist.");
            change(node);
            Touch(node, content: false);
            RecordChange(ChangeKind.Upserted, node);
        }
    }

    private (MemNode Parent, string Name) EnsureParent(string path)
    {
        StoragePath parsed = StoragePath.Parse(path);
        if (parsed.IsRoot)
        {
            throw new ArgumentException("The path names the root.", nameof(path));
        }

        return (EnsureFolder(parsed.Parent.Value), parsed.Name);
    }

    private MemNode EnsureFolder(string path)
    {
        MemNode current = Root;
        foreach (string segment in StoragePath.Parse(path).Segments)
        {
            MemNode? next = FindChild(current, segment);
            if (next is { IsFolder: false })
            {
                throw new InvalidOperationException($"'{segment}' in '{path}' is a file.");
            }

            current = next ?? AddNode(current, segment, isFolder: true, [], null);
        }

        return current;
    }

    private static int Count(MemNode node)
    {
        int count = 1;
        foreach (MemNode child in node.Children)
        {
            count += Count(child);
        }

        return count;
    }

    private sealed record ChangeRecord(long Seq, ChangeKind Kind, string Id, MemNode Node);
}

/// <summary>One file or folder of the in-memory store.</summary>
internal sealed class MemNode
{
    public long Key { get; init; }

    public string NativeId { get; set; } = string.Empty;

    public MemNode? Parent { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsFolder { get; init; }

    public byte[] Content { get; set; } = [];

    public DateTimeOffset Modified { get; set; }

    public DateTimeOffset Created { get; set; }

    public long Version { get; set; }

    public long ContentVersion { get; set; }

    public long Ordinal { get; set; }

    public List<MemNode> Children { get; } = [];

    public ItemFlags Flags { get; set; }

    public ItemPermissions? Permissions { get; set; }

    public string? MimeType { get; set; }

    public IReadOnlyList<ContentHash>? Hashes { get; set; }

    public List<MemRevision> Revisions { get; } = [];

    public long CurrentRevision { get; set; }

    public string? RevisionAuthor { get; set; }

    public string? RevisionComment { get; set; }

    public bool CurrentRevisionPinned { get; set; }

    public List<ShareLink> Links { get; } = [];

    public List<MemLock> Locks { get; } = [];

    public string? CheckedOutBy { get; set; }

    public long CheckOutInstance { get; set; }

    public byte[]? CheckOutSnapshot { get; set; }

    public string? TrashId { get; set; }

    public MemNode? OriginalParent { get; set; }

    public string? OriginalPath { get; set; }

    public DateTimeOffset? TrashedUtc { get; set; }
}

/// <summary>An earlier version of a file.</summary>
internal sealed class MemRevision
{
    public long Id { get; init; }

    public byte[] Content { get; init; } = [];

    public DateTimeOffset Modified { get; init; }

    public long Version { get; init; }

    public string? Author { get; init; }

    public string? Comment { get; init; }

    public bool Pinned { get; set; }
}

/// <summary>A lock held on a node.</summary>
internal sealed class MemLock
{
    public string Token { get; init; } = string.Empty;

    public string? Owner { get; init; }

    public LockScope Scope { get; init; }

    public bool IncludeDescendants { get; init; }

    /// <summary>The provider instance that took the lock; 0 for another user.</summary>
    public long Instance { get; init; }

    public DateTimeOffset? Expires { get; set; }
}

/// <summary>The service side of an upload session.</summary>
internal sealed class MemSession
{
    public string Token { get; init; } = string.Empty;

    public UploadTarget Target { get; init; } = new();

    public UploadOptions Options { get; init; } = UploadOptions.Default;

    public long? TotalLength { get; init; }

    public long? PartSize { get; set; }

    public bool PartSizeDictated { get; init; }

    public byte[] Buffer { get; set; } = [];

    /// <summary>Received ranges by start offset (parallel sessions).</summary>
    public SortedDictionary<long, long> Ranges { get; } = [];

    public long Committed { get; set; }

    public long? FinalLength { get; set; }

    public int PartCount { get; set; }

    public DateTimeOffset? Expires { get; set; }

    public bool Expired { get; set; }

    public bool Finished { get; set; }
}

using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Blob;

/// <summary>
/// The storage provider of the Blob service: one container (or every container of the account) as a tree of
/// folders, where folders are '/'-separated name prefixes and empty folders are kept by zero-byte marker blobs
/// named <c>folder/</c> (with the <c>hdi_isfolder</c> metadata other tools use; markers in that convention
/// without the trailing '/' are recognised too).
/// </summary>
/// <remarks>
/// <para>
/// Handles are paths (see <see cref="AzurePaths"/>), so they do not survive a move; a move or rename is a
/// server-side copy followed by a delete. Blobs are block blobs: small ones are written in one request, large
/// ones and upload sessions in blocks that are committed with a block list. A blob's modification time is
/// kept in its <c>mtime</c> metadata. Blob versions are offered as revisions when the account keeps them.
/// </para>
/// <para>
/// The provider does not retry on its own, except once after the service refused the request time of this
/// computer's clock (see <see cref="AzureClient"/>).
/// </para>
/// </remarks>
internal sealed partial class BlobStorageProvider : AzureStorageProviderBase
{
    private const string TokenPrefix = "azb:";
    private const string ContainerTokenPrefix = "azc:";
    private volatile bool _versioning;
    private BlobRevisionOperations? _revisions;

    public BlobStorageProvider(ProviderContext context, AzureTestHooks? hooks)
        : base(context, hooks, AzureServiceKind.Blob)
    {
    }

    /// <summary>Whether the account keeps blob versions.</summary>
    internal bool Versioning => _versioning;

    /// <summary>The block size of uploads.</summary>
    internal long BlockSize => Hooks?.BlockSize ?? AzureConstants.DefaultBlockSize;

    /// <inheritdoc />
    public override TFeature? GetFeature<TFeature>()
        where TFeature : class
    {
        if (IsDisposed || !Info.Can(ProviderCapabilities.Revisions))
        {
            return null;
        }

        return typeof(TFeature) == typeof(IRevisionOperations) ? _revisions as TFeature : null;
    }

    /// <inheritdoc />
    protected override ProviderLimits BuildLimits()
    {
        long blockSize = Hooks?.BlockSize ?? AzureConstants.DefaultBlockSize;
        return new ProviderLimits
        {
            MaxFileSize = AzureConstants.MaxBlobSize,
            MaxSimpleUploadSize = AzureConstants.MaxPutBlobSize,
            MinPartSize = 1,
            MaxPartSize = AzureConstants.MaxBlockSize,
            PreferredPartSize = blockSize,
            PartAlignment = 1,
            MaxParts = AzureConstants.MaxBlocks,
            MaxParallelParts = AzureConstants.DefaultParallelParts,
            UploadSessionLifetime = AzureConstants.UncommittedBlockLifetime,
            MaxListPageSize = AzureConstants.MaxListResults,
            MaxConcurrency = AzureConstants.MaxConcurrency,
            TimestampResolution = TimeSpan.FromSeconds(1),
        };
    }

    /// <inheritdoc />
    protected override async Task<ProviderInfo> ProbeAsync(AzureClient client, CancellationToken cancellationToken)
    {
        string? container = client.Settings.Container;
        if (container is not null)
        {
            try
            {
                await client.SendForHeadersAsync(
                    new AzureRequest(HttpMethod.Get, container).WithQuery("restype", "container"),
                    AzureOperation.Connect,
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Kind == StorageErrorKind.NotFound || exception.Status == 404)
            {
                throw new StorageException(StorageErrorKind.NotFound, "The container the drive is rooted at does not exist.", exception)
                {
                    SettingKey = FieldKeys.AzureContainer,
                    ProviderCode = exception.ProviderCode,
                };
            }
        }
        else
        {
            await client.SendForXmlAsync(
                new AzureRequest(HttpMethod.Get, null).WithQuery("comp", "list").WithQuery("maxresults", "1"),
                AzureOperation.Connect,
                null,
                cancellationToken).ConfigureAwait(false);
        }

        bool versioning = await DetectVersioningAsync(client, cancellationToken).ConfigureAwait(false);
        _versioning = versioning;
        _revisions = versioning ? new BlobRevisionOperations(this) : null;

        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.Write
            | ProviderCapabilities.CaseSensitiveNames
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.ServerSideCopy
            | ProviderCapabilities.ServerSideFolderCopy
            | ProviderCapabilities.ContentHash
            | ProviderCapabilities.UploadUnknownLength
            | ProviderCapabilities.UploadSessions
            | ProviderCapabilities.ResumableUpload
            | ProviderCapabilities.PersistentUploadSession
            | ProviderCapabilities.ParallelParts
            | ProviderCapabilities.ConditionalWrite
            | ProviderCapabilities.ModifiedTimeOnUpload
            | ProviderCapabilities.SetModifiedTime
            | ProviderCapabilities.AccountInfo;
        if (versioning)
        {
            capabilities |= ProviderCapabilities.Revisions;
        }

        AzureLog.Connected(Logger, client.Settings.Host, "Blob", container is null ? "all containers" : "one container", versioning ? "kept" : "not kept");
        return CreateInfo(client, capabilities, "Blob");
    }

    /// <summary>
    /// Whether the account keeps blob versions: versioning is an account setting that the data interface does
    /// not report, so the first blob of the drive's container (or of the first containers of the account) is
    /// listed with its versions; a version id shows that versions are kept.
    /// </summary>
    private async Task<bool> DetectVersioningAsync(AzureClient client, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<string> containers;
            if (client.Settings.Container is { } fixedContainer)
            {
                containers = [fixedContainer];
            }
            else
            {
                (XDocument document, _) = await client.SendForXmlAsync(
                    new AzureRequest(HttpMethod.Get, null).WithQuery("comp", "list").WithQuery("maxresults", AzureConstants.VersioningProbeContainers.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    AzureOperation.Connect,
                    null,
                    cancellationToken).ConfigureAwait(false);
                containers = [.. AzureXml.ParseContainers(document, shares: false).Entries.Select(entry => entry.Name)];
            }

            foreach (string container in containers)
            {
                (XDocument document, _) = await client.SendForXmlAsync(
                    new AzureRequest(HttpMethod.Get, container)
                        .WithQuery("restype", "container").WithQuery("comp", "list").WithQuery("include", "versions").WithQuery("maxresults", "1"),
                    AzureOperation.Connect,
                    null,
                    cancellationToken).ConfigureAwait(false);
                BlobEntry? first = AzureXml.ParseBlobs(document).Entries.Select(entry => entry.Blob).FirstOrDefault(blob => blob is not null);
                if (first is not null)
                {
                    return !string.IsNullOrEmpty(first.VersionId);
                }
            }

            return false;
        }
        catch (StorageException exception) when (exception.Kind is not StorageErrorKind.Offline and not StorageErrorKind.Timeout
            and not StorageErrorKind.UntrustedServer and not StorageErrorKind.ProxyAuthenticationRequired and not StorageErrorKind.AuthenticationRequired)
        {
            AzureLog.VersioningUnknown(Logger, exception);
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Lookups

    /// <inheritdoc />
    public override async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        CheckId(id, nameof(id));
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        if (AzurePaths.IsRoot(id))
        {
            return StorageItem.Folder(AzurePaths.RootId, string.Empty);
        }

        AzureLocation location = Paths.Locate(id);
        if (location.IsContainerRoot)
        {
            return location.IsFolder ? await HeadContainerAsync(client, id, location.Container!, cancellationToken).ConfigureAwait(false) : null;
        }

        if (!location.IsFolder)
        {
            AzureHeaders? head = await HeadBlobAsync(client, location.Container!, location.Path, null, id, cancellationToken).ConfigureAwait(false);
            return head is null || IsFolderMarker(head.Metadata) ? null : FileItem(head, id);
        }

        StorageItem? folder = await ProbeFolderAsync(client, id, location, cancellationToken).ConfigureAwait(false);
        if (folder is not null)
        {
            return folder;
        }

        AzureHeaders? marker = await HeadBlobAsync(client, location.Container!, location.TrimmedPath, null, id, cancellationToken).ConfigureAwait(false);
        return marker is not null && IsFolderMarker(marker.Metadata) ? FolderFromMarker(id, marker) : null;
    }

    /// <inheritdoc />
    public override async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        CheckId(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        if (!AzurePaths.IsFolder(folder) || !AzurePaths.IsListableName(name))
        {
            return null;
        }

        AzureLocation parent = Paths.Locate(folder);
        if (parent.IsAccount)
        {
            return AzureSettings.IsValidContainerName(name, AzureServiceKind.Blob)
                ? await HeadContainerAsync(client, AzurePaths.Child(folder, name, isFolder: true), name, cancellationToken).ConfigureAwait(false)
                : null;
        }

        // A file and a folder of the same name can both exist in a container; the folder wins, deterministically.
        ItemId folderId = AzurePaths.Child(folder, name, isFolder: true);
        ItemId fileId = AzurePaths.Child(folder, name, isFolder: false);
        Task<StorageItem?> folderProbe = ProbeFolderAsync(client, folderId, Paths.Locate(folderId), cancellationToken);
        Task<AzureHeaders?> fileProbe = HeadBlobAsync(client, parent.Container!, parent.Path + name, null, fileId, cancellationToken);
        await Task.WhenAll(folderProbe, fileProbe).ConfigureAwait(false);
        if (await folderProbe.ConfigureAwait(false) is { } found)
        {
            return found;
        }

        AzureHeaders? head = await fileProbe.ConfigureAwait(false);
        if (head is null)
        {
            return null;
        }

        return IsFolderMarker(head.Metadata) ? FolderFromMarker(folderId, head) : FileItem(head, fileId);
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder,
        ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        CheckId(folder, nameof(folder));
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        int pageSize = Math.Clamp(options.PageSize ?? AzureConstants.MaxListResults, 1, AzureConstants.MaxListResults);
        AzureLocation location = Paths.Locate(folder);

        if (!location.IsFolder)
        {
            AzureHeaders? head = location.Path.Length == 0 ? null : await HeadBlobAsync(client, location.Container!, location.Path, null, folder, cancellationToken).ConfigureAwait(false);
            throw head is null ? StorageException.NotFound(folder) : StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        if (location.IsAccount)
        {
            string? marker = DecodeToken(options.ContinuationToken, ContainerTokenPrefix, folder);
            while (true)
            {
                AzureRequest request = new AzureRequest(HttpMethod.Get, null)
                    .WithQuery("comp", "list")
                    .WithQuery("maxresults", pageSize.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithQuery("marker", marker);
                (XDocument document, _) = await client.SendForXmlAsync(request, AzureOperation.List, folder, cancellationToken).ConfigureAwait(false);
                (List<ContainerEntry> entries, string? next) = AzureXml.ParseContainers(document, shares: false);
                List<StorageItem> items = [.. entries.Select(entry => StorageItem.Folder(AzurePaths.Child(folder, entry.Name, isFolder: true), entry.Name, folder, entry.LastModified) with
                {
                    Version = entry.ETag,
                })];
                yield return new ItemPage(items, next is null ? null : ContainerTokenPrefix + next);
                if (next is null)
                {
                    yield break;
                }

                marker = next;
            }
        }

        string container = location.Container!;
        string prefix = location.Path;
        string? token = DecodeToken(options.ContinuationToken, TokenPrefix, folder);
        bool first = options.ContinuationToken is null;
        while (true)
        {
            AzureRequest request = new AzureRequest(HttpMethod.Get, container)
                .WithQuery("restype", "container")
                .WithQuery("comp", "list")
                .WithQuery("prefix", prefix.Length == 0 ? null : prefix)
                .WithQuery("delimiter", "/")
                .WithQuery("include", "metadata")
                .WithQuery("maxresults", pageSize.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .WithQuery("marker", token);
            XDocument document;
            try
            {
                (document, _) = await client.SendForXmlAsync(request, AzureOperation.List, folder, cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.ErrorCode == "ContainerNotFound")
            {
                throw StorageException.NotFound(folder, exception);
            }

            (List<BlobListEntry> entries, string? next) = AzureXml.ParseBlobs(document);
            var items = new List<StorageItem>(entries.Count);
            var folders = new HashSet<string>(StringComparer.Ordinal);
            bool anything = false;
            foreach (BlobListEntry entry in entries)
            {
                anything = true;
                if (entry.Prefix is { } childPrefix)
                {
                    if (!childPrefix.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string name = childPrefix[prefix.Length..].TrimEnd('/');
                    if (AzurePaths.IsListableName(name) && childPrefix.Length == prefix.Length + name.Length + 1 && folders.Add(name))
                    {
                        items.Add(StorageItem.Folder(AzurePaths.Child(folder, name, isFolder: true), name, folder));
                    }

                    continue;
                }

                BlobEntry blob = entry.Blob!;
                if (!blob.Name.StartsWith(prefix, StringComparison.Ordinal) || blob.Name.Length == prefix.Length)
                {
                    // The folder's own marker.
                    continue;
                }

                string relative = blob.Name[prefix.Length..];
                if (IsFolderMarker(blob.Metadata) && AzurePaths.IsListableName(relative.TrimEnd('/')))
                {
                    string name = relative.TrimEnd('/');
                    if (folders.Add(name))
                    {
                        items.Add(StorageItem.Folder(AzurePaths.Child(folder, name, isFolder: true), name, folder, ModifiedTime(blob.Metadata) ?? blob.LastModified));
                    }

                    continue;
                }

                if (!options.FoldersOnly && AzurePaths.IsListableName(relative))
                {
                    items.Add(FileItem(blob, AzurePaths.Child(folder, relative, isFolder: false), relative, folder));
                }
            }

            if (first && !anything && !location.IsContainerRoot)
            {
                if (await TryGetItemAsync(folder, cancellationToken).ConfigureAwait(false) is null)
                {
                    throw StorageException.NotFound(folder);
                }
            }

            first = false;
            yield return new ItemPage(items, next is null ? null : TokenPrefix + next);
            if (next is null)
            {
                yield break;
            }

            token = next;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Reading

    /// <inheritdoc />
    public override async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        CheckId(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ReadOptions.Default;
        AzureLocation location = Paths.Locate(file);
        if (location.IsFolder)
        {
            throw await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false) is null
                ? StorageException.NotFound(file)
                : StorageException.WrongItemType(file, ItemKind.File);
        }

        if (location.Path.Length == 0)
        {
            throw StorageException.NotFound(file);
        }

        return await OpenBlobAsync(client, location.Container!, location.Path, versionId: null, file, offset, length, options.IfVersion, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a range of a blob (or of one of its versions) for reading.</summary>
    internal async Task<Stream> OpenBlobAsync(
        AzureClient client,
        string container,
        string path,
        string? versionId,
        ItemId item,
        long offset,
        long? length,
        string? ifVersion,
        CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            AzureHeaders head = await HeadBlobAsync(client, container, path, versionId, item, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            CheckVersion(item, head.ETag, ifVersion);
            return AzureReadStream.Empty();
        }

        AzureRequest request = new AzureRequest(HttpMethod.Get, container, path).WithQuery("versionid", versionId);
        if (offset > 0 || length is not null)
        {
            request.WithRange(offset, length);
        }

        if (ifVersion is not null)
        {
            request.IfMatch = AzureValues.QuoteETag(ifVersion);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, AzureOperation.Read, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 416)
        {
            // The blob exists, the range starts at or after its end.
            return AzureReadStream.Empty();
        }
        catch (AzureRequestException exception) when (exception.IsConditionFailure)
        {
            throw StorageException.Conflict(item, "the version no longer matches", exception);
        }

        try
        {
            string? etag = AzureValues.NormalizeETag(response.Headers.ETag?.Tag);
            if (ifVersion is not null && etag is not null && !string.Equals(etag, AzureValues.NormalizeETag(ifVersion), StringComparison.Ordinal))
            {
                throw StorageException.Conflict(item, "the version no longer matches");
            }

            // An answer with the whole content although a range was asked for: skip to the offset.
            long skip = (int)response.StatusCode == 200 ? offset : 0;
            return await client.OpenBodyAsync(response, skip, length, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Probes

    /// <summary>The properties of a blob (or of one of its versions), or <c>null</c> when there is none.</summary>
    internal async Task<AzureHeaders?> HeadBlobAsync(AzureClient client, string container, string path, string? versionId, ItemId item, CancellationToken cancellationToken)
    {
        if (path.Length == 0)
        {
            return null;
        }

        try
        {
            return await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Head, container, path).WithQuery("versionid", versionId),
                AzureOperation.Stat,
                item,
                cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    /// <summary>A container as a folder, or <c>null</c> when it does not exist.</summary>
    private static async Task<StorageItem?> HeadContainerAsync(AzureClient client, ItemId id, string container, CancellationToken cancellationToken)
    {
        try
        {
            AzureHeaders headers = await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Head, container).WithQuery("restype", "container"),
                AzureOperation.Stat,
                id,
                cancellationToken).ConfigureAwait(false);
            return StorageItem.Folder(id, container, AzurePaths.RootId, headers.LastModified) with { Version = headers.ETag };
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a prefix folder exists - as a marker blob or because blobs live below its prefix - and its item;
    /// <c>null</c> when nothing has the prefix. Containers are looked up as containers.
    /// </summary>
    internal async Task<StorageItem?> ProbeFolderAsync(AzureClient client, ItemId id, AzureLocation location, CancellationToken cancellationToken)
    {
        if (location.IsAccount)
        {
            return StorageItem.Folder(AzurePaths.RootId, string.Empty);
        }

        if (location.IsContainerRoot)
        {
            return Paths.ShowsAccount
                ? await HeadContainerAsync(client, id, location.Container!, cancellationToken).ConfigureAwait(false)
                : StorageItem.Folder(id, string.Empty);
        }

        (XDocument document, _) = await client.SendForXmlAsync(
            new AzureRequest(HttpMethod.Get, location.Container)
                .WithQuery("restype", "container").WithQuery("comp", "list").WithQuery("prefix", location.Path)
                .WithQuery("include", "metadata").WithQuery("maxresults", "1"),
            AzureOperation.Stat,
            id,
            cancellationToken).ConfigureAwait(false);
        BlobEntry? first = AzureXml.ParseBlobs(document).Entries.Select(entry => entry.Blob).FirstOrDefault(blob => blob is not null);
        if (first is null)
        {
            return null;
        }

        // The marker is the smallest name with the prefix, so it comes first when it exists.
        bool explicitFolder = string.Equals(first.Name, location.Path, StringComparison.Ordinal);
        return new StorageItem
        {
            Id = id,
            ParentId = AzurePaths.ParentOf(id),
            Name = AzurePaths.NameOf(id),
            Kind = ItemKind.Folder,
            ModifiedUtc = explicitFolder ? ModifiedTime(first.Metadata) ?? first.LastModified : null,
            CreatedUtc = explicitFolder ? first.CreationTime : null,
            Flags = explicitFolder ? ItemFlags.None : ItemFlags.Implicit,
        };
    }

    /// <summary>Whether a folder exists (the root and a drive's own container always do).</summary>
    internal async Task<bool> FolderExistsAsync(AzureClient client, ItemId folder, CancellationToken cancellationToken)
    {
        if (AzurePaths.IsRoot(folder))
        {
            return true;
        }

        AzureLocation location = Paths.Locate(folder);
        if (await ProbeFolderAsync(client, folder, location, cancellationToken).ConfigureAwait(false) is not null)
        {
            return true;
        }

        if (location.IsContainerRoot)
        {
            return false;
        }

        AzureHeaders? marker = await HeadBlobAsync(client, location.Container!, location.TrimmedPath, null, folder, cancellationToken).ConfigureAwait(false);
        return marker is not null && IsFolderMarker(marker.Metadata);
    }

    // ------------------------------------------------------------------------------------------------------
    // Items

    /// <summary>The item of a listed blob.</summary>
    internal StorageItem FileItem(BlobEntry blob, ItemId id, string name, ItemId parent) => new()
    {
        Id = id,
        ParentId = parent,
        Name = name,
        Kind = ItemKind.File,
        Size = blob.Size,
        ModifiedUtc = ModifiedTime(blob.Metadata) ?? blob.LastModified,
        CreatedUtc = blob.CreationTime,
        Version = blob.ETag,
        ContentVersion = blob.ETag,
        Hashes = AzureValues.Md5FromBase64(blob.ContentMd5) is { } md5 ? [md5] : [],
        MimeType = blob.ContentType,
        Flags = Flags(blob.AccessTier, blob.ArchiveStatus),
    };

    /// <summary>The item of a blob from its properties.</summary>
    internal StorageItem FileItem(AzureHeaders head, ItemId id) => new()
    {
        Id = id,
        ParentId = AzurePaths.ParentOf(id),
        Name = AzurePaths.NameOf(id),
        Kind = ItemKind.File,
        Size = head.ContentLength,
        ModifiedUtc = ModifiedTime(head.Metadata) ?? head.LastModified,
        CreatedUtc = AzureValues.ParseHttpDate(head["x-ms-creation-time"]),
        Version = head.ETag,
        ContentVersion = head.ETag,
        Hashes = AzureValues.Md5FromBase64(head["Content-MD5"]) is { } md5 ? [md5] : [],
        MimeType = head["Content-Type"],
        Flags = Flags(head["x-ms-access-tier"], head["x-ms-archive-status"]),
    };

    private static StorageItem FolderFromMarker(ItemId id, AzureHeaders marker) => new()
    {
        Id = id,
        ParentId = AzurePaths.ParentOf(id),
        Name = AzurePaths.NameOf(id),
        Kind = ItemKind.Folder,
        ModifiedUtc = ModifiedTime(marker.Metadata) ?? marker.LastModified,
        CreatedUtc = AzureValues.ParseHttpDate(marker["x-ms-creation-time"]),
    };

    private ItemFlags Flags(string? accessTier, string? archiveStatus)
    {
        ItemFlags flags = _versioning ? ItemFlags.Versioned : ItemFlags.None;
        if (string.Equals(accessTier, "Archive", StringComparison.OrdinalIgnoreCase))
        {
            flags |= ItemFlags.Archived;
        }

        return flags;
    }

    /// <summary>Whether metadata marks a blob as a directory marker.</summary>
    internal static bool IsFolderMarker(IReadOnlyDictionary<string, string> metadata) =>
        metadata.TryGetValue(AzureConstants.FolderMetadata, out string? value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The modification time kept in a blob's metadata, when there is one.</summary>
    internal static DateTimeOffset? ModifiedTime(IReadOnlyDictionary<string, string> metadata) =>
        metadata.TryGetValue(AzureConstants.ModifiedTimeMetadata, out string? text) ? AzureValues.ParseIsoTime(text) : null;

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when the entity tag is not the expected version.</summary>
    internal static void CheckVersion(ItemId id, string? etag, string? expected)
    {
        if (expected is not null && !string.Equals(AzureValues.NormalizeETag(etag), AzureValues.NormalizeETag(expected), StringComparison.Ordinal))
        {
            throw StorageException.Conflict(id, "the version no longer matches");
        }
    }

    private static string? DecodeToken(string? token, string prefix, ItemId folder)
    {
        if (token is null)
        {
            return null;
        }

        if (!token.StartsWith(prefix, StringComparison.Ordinal) || token.Length == prefix.Length)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The listing token does not belong to this listing; start again from the first page.")
            {
                ItemId = folder,
            };
        }

        return token[prefix.Length..];
    }
}

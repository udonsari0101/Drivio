using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Files;

/// <summary>
/// The storage provider of the File service: one file share (or every share of the account) with real
/// directories. Names are case-preserving and matched without regard to case, as on the service.
/// </summary>
/// <remarks>
/// <para>
/// Handles are paths (see <see cref="AzurePaths"/>). Rename and move inside a share are one server-side
/// operation; between shares a move is a copy followed by a delete. Content is written in ranges of at most
/// 4 MiB, which also gives random writes inside existing files (<see cref="WriteAtAsync"/>, length changes
/// through <see cref="SetLengthAsync"/>, appends through <see cref="AppendAsync"/>; offered to the virtual file
/// system as <see cref="IRandomWriteOperations"/>). A new or replaced file is written under a temporary name in its
/// directory and renamed over the target at the end, so an upload that breaks off leaves nothing under the
/// target name. Space is the share's quota and usage.
/// </para>
/// <para>
/// Every file and directory request carries <c>x-ms-allow-trailing-dot</c>, so names that end with a dot
/// (made by other clients) are addressed exactly.
/// </para>
/// </remarks>
internal sealed partial class FileShareProvider : AzureStorageProviderBase, IRandomWriteOperations
{
    private const string TokenPrefix = "azf:";
    private const string ShareTokenPrefix = "azs:";

    public FileShareProvider(ProviderContext context, AzureTestHooks? hooks)
        : base(context, hooks, AzureServiceKind.File)
    {
    }

    /// <inheritdoc />
    public override TFeature? GetFeature<TFeature>()
        where TFeature : class
    {
        if (IsDisposed || !(Info.Can(ProviderCapabilities.RandomWrite) || Info.Can(ProviderCapabilities.Append)))
        {
            return null;
        }

        return typeof(TFeature) == typeof(IRandomWriteOperations) ? this as TFeature : null;
    }

    /// <summary>The part size of upload sessions.</summary>
    internal long PartSizeOfSessions => Hooks?.FilePartSize ?? AzureConstants.DefaultFilePartSize;

    /// <inheritdoc />
    protected override ProviderLimits BuildLimits() => new()
    {
        MaxFileSize = AzureConstants.MaxShareFileSize,
        MaxSimpleUploadSize = null,
        MinPartSize = 1,
        MaxPartSize = null,
        PreferredPartSize = Hooks?.FilePartSize ?? AzureConstants.DefaultFilePartSize,
        PartAlignment = 1,
        MaxParts = null,
        MaxParallelParts = AzureConstants.DefaultParallelParts,
        UploadSessionLifetime = null,
        MaxListPageSize = AzureConstants.MaxListResults,
        MaxConcurrency = AzureConstants.MaxConcurrency,
        TimestampResolution = TimeSpan.FromTicks(1),
    };

    /// <inheritdoc />
    protected override async Task<ProviderInfo> ProbeAsync(AzureClient client, CancellationToken cancellationToken)
    {
        string? share = client.Settings.Container;
        if (share is not null)
        {
            try
            {
                await client.SendForHeadersAsync(
                    new AzureRequest(HttpMethod.Get, share).WithQuery("restype", "share"),
                    AzureOperation.Connect,
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Kind == StorageErrorKind.NotFound || exception.Status == 404)
            {
                throw new StorageException(StorageErrorKind.NotFound, "The share the drive is rooted at does not exist.", exception)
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

        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.Write
            | ProviderCapabilities.RealFolders
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.ServerSideCopy
            | ProviderCapabilities.ServerSideFolderCopy
            | ProviderCapabilities.MoveOverwrite
            | ProviderCapabilities.UploadUnknownLength
            | ProviderCapabilities.UploadSessions
            | ProviderCapabilities.ResumableUpload
            | ProviderCapabilities.PersistentUploadSession
            | ProviderCapabilities.ParallelParts
            | ProviderCapabilities.RandomWrite
            | ProviderCapabilities.Append
            | ProviderCapabilities.SetModifiedTime
            | ProviderCapabilities.SetCreatedTime
            | ProviderCapabilities.ModifiedTimeOnUpload
            | ProviderCapabilities.SpaceInfo
            | ProviderCapabilities.AccountInfo;
        if (share is not null)
        {
            // Inside one share every rename and move is one operation; between shares it is a copy.
            capabilities |= ProviderCapabilities.AtomicFileMove | ProviderCapabilities.AtomicFolderMove;
        }

        AzureLog.Connected(Logger, client.Settings.Host, "File", share is null ? "all shares" : "one share", "not applicable");
        return CreateInfo(client, capabilities, "File");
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
            return location.IsFolder ? await HeadShareAsync(client, id, location.Container!, cancellationToken).ConfigureAwait(false) : null;
        }

        return location.IsFolder
            ? await HeadDirectoryAsync(client, location, id, cancellationToken).ConfigureAwait(false)
            : await HeadFileItemAsync(client, location, id, cancellationToken).ConfigureAwait(false);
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
            string share = name.ToLowerInvariant();
            return AzureSettings.IsValidContainerName(share, AzureServiceKind.File)
                ? await HeadShareAsync(client, AzurePaths.Child(folder, share, isFolder: true), share, cancellationToken).ConfigureAwait(false)
                : null;
        }

        // The listing tells the name as the share keeps it (names are matched without regard to case).
        string? marker = null;
        do
        {
            XDocument document;
            try
            {
                (document, _) = await client.SendForXmlAsync(ListRequest(parent, prefix: name, marker, AzureConstants.MaxListResults), AzureOperation.Stat, folder, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Status == 404)
            {
                return null;
            }

            (List<FileEntry> entries, string? next) = AzureXml.ParseFiles(document);
            foreach (FileEntry entry in entries)
            {
                if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return EntryItem(entry, folder);
                }
            }

            marker = next;
        }
        while (marker is not null);

        // Not listed under this spelling: ask for the name directly, which the service matches without regard to case.
        ItemId fileId = AzurePaths.Child(folder, name, isFolder: false);
        ItemId directoryId = AzurePaths.Child(folder, name, isFolder: true);
        Task<StorageItem?> file = HeadFileItemAsync(client, Paths.Locate(fileId), fileId, cancellationToken);
        Task<StorageItem?> directory = HeadDirectoryAsync(client, Paths.Locate(directoryId), directoryId, cancellationToken);
        await Task.WhenAll(file, directory).ConfigureAwait(false);
        return await directory.ConfigureAwait(false) ?? await file.ConfigureAwait(false);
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
            StorageItem? file = location.Path.Length == 0 ? null : await HeadFileItemAsync(client, location, folder, cancellationToken).ConfigureAwait(false);
            throw file is null ? StorageException.NotFound(folder) : StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        if (location.IsAccount)
        {
            string? shareMarker = DecodeToken(options.ContinuationToken, ShareTokenPrefix, folder);
            while (true)
            {
                AzureRequest request = new AzureRequest(HttpMethod.Get, null)
                    .WithQuery("comp", "list")
                    .WithQuery("maxresults", pageSize.ToString(CultureInfo.InvariantCulture))
                    .WithQuery("marker", shareMarker);
                (XDocument document, _) = await client.SendForXmlAsync(request, AzureOperation.List, folder, cancellationToken).ConfigureAwait(false);
                (List<ContainerEntry> entries, string? next) = AzureXml.ParseContainers(document, shares: true);
                List<StorageItem> shares = [.. entries.Select(entry => StorageItem.Folder(AzurePaths.Child(folder, entry.Name, isFolder: true), entry.Name, folder, entry.LastModified) with
                {
                    Version = entry.ETag,
                })];
                yield return new ItemPage(shares, next is null ? null : ShareTokenPrefix + next);
                if (next is null)
                {
                    yield break;
                }

                shareMarker = next;
            }
        }

        string? marker = DecodeToken(options.ContinuationToken, TokenPrefix, folder);
        while (true)
        {
            XDocument document;
            try
            {
                (document, _) = await client.SendForXmlAsync(ListRequest(location, prefix: null, marker, pageSize), AzureOperation.List, folder, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Status == 404)
            {
                ItemId fileId = new(folder.Value.TrimEnd('/'));
                bool isFile = location.Path.Length > 0 && await HeadFileItemAsync(client, Paths.Locate(fileId), fileId, cancellationToken).ConfigureAwait(false) is not null;
                throw isFile ? StorageException.WrongItemType(folder, ItemKind.Folder) : StorageException.NotFound(folder, exception);
            }

            (List<FileEntry> entries, string? next) = AzureXml.ParseFiles(document);
            List<StorageItem> items = [.. entries
                .Where(entry => (entry.IsDirectory || !options.FoldersOnly) && AzurePaths.IsListableName(entry.Name))
                .Select(entry => EntryItem(entry, folder))];
            yield return new ItemPage(items, next is null ? null : TokenPrefix + next);
            if (next is null)
            {
                yield break;
            }

            marker = next;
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

        if (length == 0)
        {
            StorageItem item = await HeadFileItemAsync(client, location, file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            BlobCheck(file, item.Version, options.IfVersion);
            return AzureReadStream.Empty();
        }

        AzureRequest request = FileRequest(HttpMethod.Get, location);
        if (offset > 0 || length is not null)
        {
            request.WithRange(offset, length);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, AzureOperation.Read, file, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 416)
        {
            return AzureReadStream.Empty();
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ResourceTypeMismatch")
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        try
        {
            // The File service has no read precondition: the version is compared with the answer's.
            BlobCheck(file, AzureValues.NormalizeETag(response.Headers.ETag?.Tag), options.IfVersion);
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
    // Probes and items

    /// <summary>A request on a file or directory, with the trailing-dot rule.</summary>
    internal static AzureRequest FileRequest(HttpMethod method, AzureLocation location, string? path = null) =>
        new AzureRequest(method, location.Container, path ?? location.TrimmedPath).WithHeader("x-ms-allow-trailing-dot", "true");

    /// <summary>A request on a directory (<c>restype=directory</c>).</summary>
    internal static AzureRequest DirectoryRequest(HttpMethod method, AzureLocation location, string? path = null) =>
        FileRequest(method, location, path).WithQuery("restype", "directory");

    private static AzureRequest ListRequest(AzureLocation directory, string? prefix, string? marker, int pageSize) =>
        DirectoryRequest(HttpMethod.Get, directory)
            .WithQuery("comp", "list")
            .WithQuery("prefix", prefix)
            .WithQuery("marker", marker)
            .WithQuery("maxresults", pageSize.ToString(CultureInfo.InvariantCulture))
            .WithQuery("include", "Timestamps,ETag,Attributes")
            .WithHeader("x-ms-file-extended-info", "true");

    /// <summary>The properties of a file, or <c>null</c> when there is none.</summary>
    internal async Task<AzureHeaders?> HeadFileAsync(AzureClient client, AzureLocation location, ItemId id, CancellationToken cancellationToken)
    {
        if (location.TrimmedPath.Length == 0)
        {
            return null;
        }

        try
        {
            return await client.SendForHeadersAsync(FileRequest(HttpMethod.Head, location), AzureOperation.Stat, id, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404 || exception.ErrorCode == "ResourceTypeMismatch")
        {
            return null;
        }
    }

    private async Task<StorageItem?> HeadFileItemAsync(AzureClient client, AzureLocation location, ItemId id, CancellationToken cancellationToken)
    {
        AzureHeaders? head = await HeadFileAsync(client, location, id, cancellationToken).ConfigureAwait(false);
        return head is null || IsDirectory(head) ? null : FileItem(head, id);
    }

    /// <summary>A directory, or <c>null</c> when there is none.</summary>
    internal async Task<StorageItem?> HeadDirectoryAsync(AzureClient client, AzureLocation location, ItemId id, CancellationToken cancellationToken)
    {
        try
        {
            AzureHeaders head = await client.SendForHeadersAsync(DirectoryRequest(HttpMethod.Head, location), AzureOperation.Stat, id, cancellationToken).ConfigureAwait(false);
            return DirectoryItem(head, id);
        }
        catch (AzureRequestException exception) when (exception.Status == 404 || exception.ErrorCode == "ResourceTypeMismatch")
        {
            return null;
        }
    }

    /// <summary>A share as a folder, or <c>null</c> when it does not exist.</summary>
    private static async Task<StorageItem?> HeadShareAsync(AzureClient client, ItemId id, string share, CancellationToken cancellationToken)
    {
        try
        {
            AzureHeaders headers = await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Head, share).WithQuery("restype", "share"),
                AzureOperation.Stat,
                id,
                cancellationToken).ConfigureAwait(false);
            return StorageItem.Folder(id, share, AzurePaths.RootId, headers.LastModified) with { Version = headers.ETag };
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Whether a directory (or share, or the root) exists.</summary>
    internal async Task<bool> DirectoryExistsAsync(AzureClient client, ItemId folder, CancellationToken cancellationToken)
    {
        if (AzurePaths.IsRoot(folder))
        {
            return true;
        }

        AzureLocation location = Paths.Locate(folder);
        if (location.IsContainerRoot)
        {
            return !Paths.ShowsAccount || await HeadShareAsync(client, folder, location.Container!, cancellationToken).ConfigureAwait(false) is not null;
        }

        return await HeadDirectoryAsync(client, location, folder, cancellationToken).ConfigureAwait(false) is not null;
    }

    private static bool IsDirectory(AzureHeaders head) =>
        string.Equals(head["x-ms-type"], "Directory", StringComparison.OrdinalIgnoreCase);

    /// <summary>The item of a listed entry.</summary>
    internal static StorageItem EntryItem(FileEntry entry, ItemId parent) => new()
    {
        Id = AzurePaths.Child(parent, entry.Name, entry.IsDirectory),
        ParentId = parent,
        Name = entry.Name,
        Kind = entry.IsDirectory ? ItemKind.Folder : ItemKind.File,
        Size = entry.IsDirectory ? null : entry.Size,
        ModifiedUtc = entry.LastWriteTime ?? entry.LastModified,
        CreatedUtc = entry.CreationTime,
        AccessedUtc = entry.LastAccessTime,
        Version = entry.ETag,
        ContentVersion = entry.IsDirectory ? null : entry.ETag,
        Flags = AttributeFlags(entry.Attributes),
    };

    /// <summary>The item of a file from its properties.</summary>
    internal static StorageItem FileItem(AzureHeaders head, ItemId id) => new()
    {
        Id = id,
        ParentId = AzurePaths.ParentOf(id),
        Name = AzurePaths.NameOf(id),
        Kind = ItemKind.File,
        Size = head.ContentLength,
        ModifiedUtc = AzureValues.ParseIsoTime(head["x-ms-file-last-write-time"]) ?? head.LastModified,
        CreatedUtc = AzureValues.ParseIsoTime(head["x-ms-file-creation-time"]),
        Version = head.ETag,
        ContentVersion = head.ETag,
        MimeType = head["Content-Type"],
        Flags = AttributeFlags(head["x-ms-file-attributes"]),
    };

    /// <summary>The item of a directory from its properties.</summary>
    internal static StorageItem DirectoryItem(AzureHeaders head, ItemId id) => new()
    {
        Id = id,
        ParentId = AzurePaths.ParentOf(id),
        Name = AzurePaths.NameOf(id),
        Kind = ItemKind.Folder,
        ModifiedUtc = AzureValues.ParseIsoTime(head["x-ms-file-last-write-time"]) ?? head.LastModified,
        CreatedUtc = AzureValues.ParseIsoTime(head["x-ms-file-creation-time"]),
        Version = head.ETag,
        Flags = AttributeFlags(head["x-ms-file-attributes"]),
    };

    /// <summary>The flags of the SMB attributes the service reports (<c>ReadOnly | Hidden | System | Archive ...</c>).</summary>
    internal static ItemFlags AttributeFlags(string? attributes)
    {
        if (string.IsNullOrWhiteSpace(attributes))
        {
            return ItemFlags.None;
        }

        ItemFlags flags = ItemFlags.None;
        foreach (string part in attributes.Split(['|', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            flags |= part.ToLowerInvariant() switch
            {
                "readonly" => ItemFlags.ReadOnly,
                "hidden" => ItemFlags.Hidden,
                "system" => ItemFlags.System,
                "archive" => ItemFlags.ArchiveAttribute,
                _ => ItemFlags.None,
            };
        }

        return flags;
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when the entity tag is not the expected version.</summary>
    private static void BlobCheck(ItemId id, string? etag, string? expected)
    {
        if (expected is not null && etag is not null && !string.Equals(etag, AzureValues.NormalizeETag(expected), StringComparison.Ordinal))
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

using System.Globalization;
using System.Runtime.CompilerServices;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

internal sealed partial class S3StorageProvider
{
    private const string TokenPrefix = "s3:";

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(RootItem());
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        S3Keys.Validate(id, nameof(id));
        S3Session session = RequireSession();
        if (S3Keys.IsRoot(id))
        {
            return RootItem();
        }

        if (!S3Keys.IsFolder(id))
        {
            return await HeadFileAsync(session, id, cancellationToken).ConfigureAwait(false);
        }

        StorageItem? folder = await ProbeFolderAsync(session, id, cancellationToken).ConfigureAwait(false);
        if (folder is null || folder.Has(ItemFlags.Implicit))
        {
            return folder;
        }

        // The most complete view: a folder marker may keep the modification time a program set.
        GetObjectMetadataResponse? marker = await HeadAsync(session, id, cancellationToken).ConfigureAwait(false);
        return marker is not null && ReadModifiedTime(marker.Metadata, session.IsBackblazeB2) is { } kept
            ? folder with { ModifiedUtc = kept }
            : folder;
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        S3Keys.Validate(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        S3Session session = RequireSession();
        if (!S3Keys.IsFolder(folder) || !S3Keys.IsListableName(name))
        {
            return null;
        }

        // A file and a folder of the same name can both exist in a bucket; the folder wins, deterministically.
        Task<StorageItem?> folderProbe = ProbeFolderAsync(session, S3Keys.Child(folder, name, isFolder: true), cancellationToken);
        Task<StorageItem?> fileProbe = HeadFileAsync(session, S3Keys.Child(folder, name, isFolder: false), cancellationToken);
        await Task.WhenAll(folderProbe, fileProbe).ConfigureAwait(false);
        return await folderProbe.ConfigureAwait(false) ?? await fileProbe.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder,
        ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        S3Keys.Validate(folder, nameof(folder));
        S3Session session = RequireSession();
        options ??= ListOptions.Default;

        if (!S3Keys.IsFolder(folder))
        {
            StorageItem? file = await HeadFileAsync(session, folder, cancellationToken).ConfigureAwait(false);
            throw file is null ? StorageException.NotFound(folder) : StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        string prefix = session.Keys.ToKey(folder);
        int pageSize = Math.Clamp(options.PageSize ?? S3Constants.MaxKeysPerRequest, 1, S3Constants.MaxKeysPerRequest);
        string? token = DecodeToken(options.ContinuationToken, folder);
        bool first = options.ContinuationToken is null;
        bool isRoot = S3Keys.IsRoot(folder);
        S3Log.Request(_logger, "List", prefix);

        while (true)
        {
            S3ListPage response;
            try
            {
                string? current = token;
                response = await S3Listing.ListAsync(
                    _caller,
                    session,
                    "Listing a folder",
                    prefix,
                    "/",
                    pageSize,
                    current,
                    cancellationToken,
                    folder).ConfigureAwait(false);
            }
            catch (StorageException exception) when (token is not null && exception.Kind == StorageErrorKind.Unknown && S3Errors.GetStatus(exception) == 400)
            {
                throw new StorageException(StorageErrorKind.Conflict, "The listing can no longer be continued; start again from the first page.", exception)
                {
                    ItemId = folder,
                    ProviderCode = exception.ProviderCode,
                };
            }

            var items = new List<StorageItem>(response.KeyCount);
            bool anything = false;
            if (response.Prefixes is { } prefixes)
            {
                foreach (string childPrefix in prefixes)
                {
                    anything = true;
                    if (!childPrefix.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string name = childPrefix[prefix.Length..].TrimEnd('/');
                    if (S3Keys.IsListableName(name) && childPrefix.Length == prefix.Length + name.Length + 1)
                    {
                        items.Add(StorageItem.Folder(S3Keys.Child(folder, name, isFolder: true), name, folder));
                    }
                }
            }

            if (response.Objects is { } objects)
            {
                foreach (S3Object entry in objects)
                {
                    anything = true;
                    if (options.FoldersOnly || !entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string name = entry.Key[prefix.Length..];
                    if (S3Keys.IsListableName(name))
                    {
                        items.Add(FileItem(session, entry, S3Keys.Child(folder, name, isFolder: false), name, folder));
                    }
                }
            }

            if (first && !anything && !isRoot)
            {
                throw StorageException.NotFound(folder);
            }

            if (session.IsBackblazeB2)
            {
                await EnrichB2ModifiedTimesAsync(session, items, cancellationToken).ConfigureAwait(false);
            }

            first = false;
            string? next = response.IsTruncated && !string.IsNullOrEmpty(response.NextToken) ? response.NextToken : null;
            yield return new ItemPage(items, next is null ? null : EncodeToken(next));
            if (next is null)
            {
                yield break;
            }

            token = next;
        }
    }

    /// <summary>
    /// B2's S3 listing omits source modification metadata. Read it with bounded HEAD requests so the first
    /// folder view after a reconnect shows the same time as a direct lookup. A failed HEAD leaves the listing
    /// entry intact; a caller cancellation still stops the whole listing.
    /// </summary>
    private async Task EnrichB2ModifiedTimesAsync(S3Session session, List<StorageItem> items, CancellationToken cancellationToken)
    {
        var modified = new DateTimeOffset?[items.Count];
        int failures = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                StorageItem item = items[index];
                if (item.Kind != ItemKind.File)
                {
                    return;
                }

                try
                {
                    GetObjectMetadataResponse? head = await HeadAsync(session, item.Id, token).ConfigureAwait(false);
                    modified[index] = ReadModifiedTime(head?.Metadata, isBackblazeB2: true);
                }
                catch (StorageException)
                {
                    Interlocked.Increment(ref failures);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failures);
                }
            }).ConfigureAwait(false);

        for (int index = 0; index < items.Count; index++)
        {
            if (modified[index] is { } kept)
            {
                items[index] = items[index] with { ModifiedUtc = kept };
            }
        }

        if (failures > 0)
        {
            _logger.LogDebug("Source modification metadata was unavailable for {Count} listed B2 objects.", failures);
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Lookups

    /// <summary>The state of a file, or <c>null</c> when there is no object with its key.</summary>
    internal async Task<StorageItem?> HeadFileAsync(S3Session session, ItemId id, CancellationToken cancellationToken)
    {
        GetObjectMetadataResponse? head = await HeadAsync(session, id, cancellationToken).ConfigureAwait(false);
        return head is null ? null : FileItem(session, head, id);
    }

    /// <summary>The metadata of the object behind a file handle, or <c>null</c> when it does not exist.</summary>
    internal async Task<GetObjectMetadataResponse?> HeadAsync(S3Session session, ItemId id, CancellationToken cancellationToken, string? versionId = null)
    {
        string key = session.Keys.ToKey(id);
        try
        {
            return await CallAsync(
                session,
                "Reading object metadata",
                (client, watch) => client.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = session.Bucket, Key = key, VersionId = versionId },
                    watch.Token),
                cancellationToken,
                id).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && S3Errors.GetStatus(exception) is 404 or 0)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a folder exists - as a marker object or because objects live below its prefix - and its item;
    /// <c>null</c> when nothing has the prefix.
    /// </summary>
    internal async Task<StorageItem?> ProbeFolderAsync(S3Session session, ItemId id, CancellationToken cancellationToken)
    {
        if (S3Keys.IsRoot(id))
        {
            return RootItem();
        }

        string prefix = session.Keys.ToKey(id);
        S3ListPage response = await S3Listing.ListAsync(
            _caller,
            session,
            "Looking up a folder",
            prefix,
            null,
            1,
            null,
            cancellationToken,
            id).ConfigureAwait(false);

        if (response.Objects is not { Count: > 0 } objects)
        {
            return null;
        }

        // The marker is the smallest key with the prefix, so it comes first when it exists.
        S3Object firstObject = objects[0];
        bool explicitFolder = string.Equals(firstObject.Key, prefix, StringComparison.Ordinal);
        return new StorageItem
        {
            Id = id,
            ParentId = S3Keys.ParentOf(id),
            Name = S3Keys.NameOf(id),
            Kind = ItemKind.Folder,
            ModifiedUtc = explicitFolder ? ToSeconds(ToUtc(firstObject.LastModified)) : null,
            Flags = explicitFolder ? ItemFlags.None : ItemFlags.Implicit,
        };
    }

    /// <summary>Whether any object lives below a folder's prefix other than its own marker.</summary>
    internal async Task<bool> HasChildrenAsync(S3Session session, ItemId folder, CancellationToken cancellationToken)
    {
        string prefix = session.Keys.ToKey(folder);
        S3ListPage response = await S3Listing.ListAsync(
            _caller,
            session,
            "Looking into a folder",
            prefix,
            null,
            2,
            null,
            cancellationToken,
            folder).ConfigureAwait(false);
        return response.Objects.Any(entry => !string.Equals(entry.Key, prefix, StringComparison.Ordinal));
    }

    /// <summary>Whether a folder exists (the root always does).</summary>
    internal async Task<bool> FolderExistsAsync(S3Session session, ItemId folder, CancellationToken cancellationToken) =>
        S3Keys.IsRoot(folder) || await ProbeFolderAsync(session, folder, cancellationToken).ConfigureAwait(false) is not null;

    // ------------------------------------------------------------------------------------------------------
    // Items

    private StorageItem FileItem(S3Session session, S3Object entry, ItemId id, string name, ItemId parent)
    {
        string? etag = S3Keys.NormalizeETag(entry.ETag);
        ContentHash? md5 = S3Keys.Md5FromETag(etag);
        return new StorageItem
        {
            Id = id,
            ParentId = parent,
            Name = name,
            Kind = ItemKind.File,
            Size = entry.Size,
            ModifiedUtc = ToSeconds(ToUtc(entry.LastModified)),
            Version = etag,
            ContentVersion = etag,
            Hashes = md5 is null ? [] : [md5],
            Flags = FileFlags(session, entry.StorageClass?.Value, restored: false),
        };
    }

    internal StorageItem FileItem(S3Session session, GetObjectMetadataResponse head, ItemId id)
    {
        string? etag = S3Keys.NormalizeETag(head.ETag);
        ContentHash? md5 = S3Keys.Md5FromETag(etag);
        DateTimeOffset? kept = ReadModifiedTime(head.Metadata, session.IsBackblazeB2);
        return new StorageItem
        {
            Id = id,
            ParentId = S3Keys.ParentOf(id),
            Name = S3Keys.NameOf(id),
            Kind = ItemKind.File,
            Size = head.ContentLength,
            ModifiedUtc = kept ?? ToSeconds(ToUtc(head.LastModified)),
            Version = etag,
            ContentVersion = etag,
            Hashes = md5 is null ? [] : [md5],
            MimeType = string.IsNullOrEmpty(head.Headers.ContentType) ? null : head.Headers.ContentType,
            Flags = FileFlags(session, head.StorageClass?.Value, restored: head.RestoreExpiration is not null),
        };
    }

    private static ItemFlags FileFlags(S3Session session, string? storageClass, bool restored)
    {
        ItemFlags flags = ItemFlags.None;
        if (!restored && storageClass is { } value
            && (string.Equals(value, "GLACIER", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "DEEP_ARCHIVE", StringComparison.OrdinalIgnoreCase)))
        {
            flags |= ItemFlags.Archived;
        }

        if (session.VersioningEnabled)
        {
            flags |= ItemFlags.Versioned;
        }

        return flags;
    }

    /// <summary>The modification time kept in the object's user metadata, when there is one.</summary>
    internal static DateTimeOffset? ReadModifiedTime(MetadataCollection? metadata, bool isBackblazeB2 = false)
    {
        if (metadata is null)
        {
            return null;
        }

        if (isBackblazeB2)
        {
            foreach (string key in metadata.Keys)
            {
                if (!string.Equals(key, "x-amz-meta-" + S3Constants.B2ModifiedTimeMetadata, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(key, S3Constants.B2ModifiedTimeMetadata, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (long.TryParse(metadata[key], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long milliseconds)
                    && milliseconds >= -62_135_596_800_000L && milliseconds <= 253_402_300_799_999L)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                }

                break;
            }
        }

        string? text = null;
        foreach (string key in metadata.Keys)
        {
            if (string.Equals(key, "x-amz-meta-" + S3Constants.ModifiedTimeMetadata, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, S3Constants.ModifiedTimeMetadata, StringComparison.OrdinalIgnoreCase))
            {
                text = metadata[key];
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds) && seconds >= 0 && seconds < 253_402_300_800m)
        {
            long ticks = (long)(seconds * TimeSpan.TicksPerSecond);
            return ToSeconds(DateTimeOffset.UnixEpoch.AddTicks(ticks));
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? ToSeconds(parsed)
            : null;
    }

    /// <summary>The text written to the modification-time metadata entry.</summary>
    internal static string FormatModifiedTime(DateTimeOffset value)
    {
        long ticks = value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        decimal seconds = (decimal)ticks / TimeSpan.TicksPerSecond;
        return seconds.ToString("0.#########", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset? ToSeconds(DateTimeOffset? value) => value is { } time ? TruncateToSeconds(time) : null;

    private static string EncodeToken(string token) => TokenPrefix + token;

    private static string? DecodeToken(string? token, ItemId folder)
    {
        if (token is null)
        {
            return null;
        }

        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal) || token.Length == TokenPrefix.Length)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The listing token does not belong to this listing; start again from the first page.")
            {
                ItemId = folder,
            };
        }

        return token[TokenPrefix.Length..];
    }
}

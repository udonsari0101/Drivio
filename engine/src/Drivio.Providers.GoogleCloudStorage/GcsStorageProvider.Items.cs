using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The version of an object as the provider reports it: <c>{generation}.{metageneration}</c>. The generation
/// changes with the content, the metageneration with the metadata, so the pair changes whenever either does;
/// the generation alone is the content version.
/// </summary>
/// <param name="Generation">The object's generation.</param>
/// <param name="Metageneration">The object's metageneration; <c>null</c> when a precondition names the content only.</param>
internal readonly record struct GcsVersion(long Generation, long? Metageneration)
{
    public override string ToString() =>
        Metageneration is { } meta
            ? string.Create(CultureInfo.InvariantCulture, $"{Generation}.{meta}")
            : Generation.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a version this provider reported (<c>g.m</c>), or a content version (<c>g</c>); <c>null</c> for anything else.</summary>
    public static GcsVersion? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        int dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long content) ? new GcsVersion(content, null) : null;
        }

        return long.TryParse(text.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out long generation)
            && long.TryParse(text.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long metageneration)
            ? new GcsVersion(generation, metageneration)
            : null;
    }

    /// <summary>Adds the preconditions that make a request apply only to this version.</summary>
    public GcsQuery AddPreconditions(GcsQuery query, bool source = false)
    {
        query.Add(source ? "ifSourceGenerationMatch" : "ifGenerationMatch", Generation);
        query.Add(source ? "ifSourceMetagenerationMatch" : "ifMetagenerationMatch", Metageneration);
        return query;
    }

    /// <summary>Whether an object currently has this version.</summary>
    public bool Matches(GcsObject current) =>
        current.Generation == Generation && (Metageneration is null || current.Metageneration == Metageneration);
}

internal sealed partial class GcsStorageProvider
{
    private const string TokenPrefix = "gcs:";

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
        GcsKeys.Validate(id, nameof(id));
        GcsSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (GcsKeys.IsRoot(id))
        {
            return RootItem();
        }

        if (!GcsKeys.IsFolder(id))
        {
            GcsObject? entry = await GetObjectAsync(session, id, cancellationToken).ConfigureAwait(false);
            return entry is null ? null : FileItem(session, entry, id);
        }

        return await ProbeFolderAsync(session, id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        GcsSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (!GcsKeys.IsFolder(folder) || !GcsKeys.IsListableName(name))
        {
            return null;
        }

        // A file and a folder of the same name can both exist in a flat bucket; the folder wins, deterministically.
        Task<StorageItem?> folderProbe = ProbeFolderAsync(session, GcsKeys.Child(folder, name, isFolder: true), cancellationToken);
        Task<GcsObject?> fileProbe = GetObjectAsync(session, GcsKeys.Child(folder, name, isFolder: false), cancellationToken);
        await Task.WhenAll(folderProbe, fileProbe).ConfigureAwait(false);
        if (await folderProbe.ConfigureAwait(false) is { } found)
        {
            return found;
        }

        return await fileProbe.ConfigureAwait(false) is { } entry
            ? FileItem(session, entry, GcsKeys.Child(folder, name, isFolder: false))
            : null;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder,
        ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        GcsKeys.Validate(folder, nameof(folder));
        GcsSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;

        if (!GcsKeys.IsFolder(folder))
        {
            GcsObject? file = await GetObjectAsync(session, folder, cancellationToken).ConfigureAwait(false);
            throw file is null ? StorageException.NotFound(folder) : StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        string prefix = GcsKeys.ToName(folder);
        int pageSize = Math.Clamp(options.PageSize ?? GcsConstants.MaxListResults, 1, GcsConstants.MaxListResults);
        string? token = DecodeToken(options.ContinuationToken, folder);
        bool first = options.ContinuationToken is null;
        bool isRoot = GcsKeys.IsRoot(folder);
        GcsLog.Request(_logger, "List", prefix);

        while (true)
        {
            string? current = token;
            GcsObjectList page = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(
                    session.ObjectsPath,
                    new GcsQuery()
                        .Add("prefix", prefix.Length == 0 ? null : prefix)
                        .Add("delimiter", "/")
                        .AddFlag("includeFoldersAsPrefixes", session.Hierarchical)
                        .Add("maxResults", pageSize)
                        .Add("pageToken", current))),
                GcsJsonContext.Default.GcsObjectList,
                new GcsRequest
                {
                    Operation = "Listing a folder",
                    Context = current is null ? GcsErrorContext.Item : GcsErrorContext.ContinuedListing,
                    Item = folder,
                    Idempotent = true,
                },
                cancellationToken).ConfigureAwait(false);

            var items = new List<StorageItem>((page.Items?.Count ?? 0) + (page.Prefixes?.Count ?? 0));
            bool anything = false;
            foreach (string childPrefix in page.Prefixes ?? [])
            {
                anything = true;
                if (!childPrefix.StartsWith(prefix, StringComparison.Ordinal) || !childPrefix.EndsWith('/'))
                {
                    continue;
                }

                string name = childPrefix[prefix.Length..^1];
                if (GcsKeys.IsListableName(name))
                {
                    items.Add(StorageItem.Folder(GcsKeys.Child(folder, name, isFolder: true), name, folder));
                }
            }

            foreach (GcsObject entry in page.Items ?? [])
            {
                anything = true;
                if (options.FoldersOnly || entry.Name is not { } objectName || !objectName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string name = objectName[prefix.Length..];
                if (GcsKeys.IsListableName(name))
                {
                    items.Add(FileItem(session, entry, GcsKeys.Child(folder, name, isFolder: false), folder));
                }
            }

            if (first && !anything && !isRoot)
            {
                // A flat bucket has nothing at all under the prefix: the folder does not exist. A bucket with
                // hierarchical namespace keeps empty folders; ask for the folder itself.
                if (!session.Hierarchical || await GetFolderAsync(session, prefix, folder, cancellationToken).ConfigureAwait(false) is null)
                {
                    throw StorageException.NotFound(folder);
                }
            }

            first = false;
            string? next = string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
            yield return new ItemPage(items, next is null ? null : TokenPrefix + next);
            if (next is null)
            {
                yield break;
            }

            token = next;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Lookups

    /// <summary>The object behind a file handle, or <c>null</c> when it does not exist.</summary>
    internal Task<GcsObject?> GetObjectAsync(GcsSession session, ItemId id, CancellationToken cancellationToken, long? generation = null) =>
        GetObjectByNameAsync(session, GcsKeys.ToName(id), id, cancellationToken, generation);

    /// <summary>The object of a name (or one of its generations), or <c>null</c> when it does not exist.</summary>
    internal Task<GcsObject?> GetObjectByNameAsync(GcsSession session, string name, ItemId item, CancellationToken cancellationToken, long? generation = null) =>
        session.Client.TryGetJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(session.ObjectPath(name), new GcsQuery().Add("generation", generation))),
            GcsJsonContext.Default.GcsObject,
            new GcsRequest { Operation = "Reading object metadata", Item = item },
            cancellationToken);

    /// <summary>The folder resource of a bucket with hierarchical namespace, or <c>null</c>.</summary>
    internal Task<GcsFolder?> GetFolderAsync(GcsSession session, string name, ItemId item, CancellationToken cancellationToken) =>
        session.Client.TryGetJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(session.FolderPath(name))),
            GcsJsonContext.Default.GcsFolder,
            new GcsRequest { Operation = "Reading a folder", Item = item },
            cancellationToken);

    /// <summary>
    /// Whether a folder exists - as a folder resource, as a marker object, or because objects live below its
    /// prefix - and its item; <c>null</c> when it does not.
    /// </summary>
    internal async Task<StorageItem?> ProbeFolderAsync(GcsSession session, ItemId id, CancellationToken cancellationToken)
    {
        if (GcsKeys.IsRoot(id))
        {
            return RootItem();
        }

        string prefix = GcsKeys.ToName(id);
        if (session.Hierarchical)
        {
            GcsFolder? folder = await GetFolderAsync(session, prefix, id, cancellationToken).ConfigureAwait(false);
            return folder is null
                ? null
                : new StorageItem
                {
                    Id = id,
                    ParentId = GcsKeys.ParentOf(id),
                    Name = GcsKeys.NameOf(id),
                    Kind = ItemKind.Folder,
                    ModifiedUtc = folder.UpdateTime is { } updated ? TruncateToSeconds(updated) : null,
                    CreatedUtc = folder.CreateTime is { } created ? TruncateToSeconds(created) : null,
                };
        }

        GcsObjectList list = await ListPrefixAsync(session, prefix, 1, id, cancellationToken).ConfigureAwait(false);
        if (list.Items is not [{ } firstObject, ..])
        {
            return null;
        }

        // The marker is the smallest name with the prefix, so it comes first when it exists.
        bool explicitFolder = string.Equals(firstObject.Name, prefix, StringComparison.Ordinal);
        return new StorageItem
        {
            Id = id,
            ParentId = GcsKeys.ParentOf(id),
            Name = GcsKeys.NameOf(id),
            Kind = ItemKind.Folder,
            ModifiedUtc = explicitFolder ? ModifiedTimeOf(firstObject) : null,
            Flags = explicitFolder ? ItemFlags.None : ItemFlags.Implicit,
        };
    }

    /// <summary>Whether anything lives below a folder (its own marker does not count).</summary>
    internal async Task<bool> HasChildrenAsync(GcsSession session, ItemId folder, CancellationToken cancellationToken)
    {
        string prefix = GcsKeys.ToName(folder);
        if (session.Hierarchical)
        {
            GcsObjectList children = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(
                    session.ObjectsPath,
                    new GcsQuery().Add("prefix", prefix).Add("delimiter", "/").Add("includeFoldersAsPrefixes", "true").Add("maxResults", 1))),
                GcsJsonContext.Default.GcsObjectList,
                new GcsRequest { Operation = "Looking into a folder", Item = folder, Idempotent = true },
                cancellationToken).ConfigureAwait(false);
            return children.Items is { Count: > 0 } || children.Prefixes is { Count: > 0 };
        }

        GcsObjectList list = await ListPrefixAsync(session, prefix, 2, folder, cancellationToken).ConfigureAwait(false);
        return list.Items?.Any(entry => !string.Equals(entry.Name, prefix, StringComparison.Ordinal)) ?? false;
    }

    /// <summary>Whether a folder exists (the root always does).</summary>
    internal async Task<bool> FolderExistsAsync(GcsSession session, ItemId folder, CancellationToken cancellationToken) =>
        GcsKeys.IsRoot(folder) || await ProbeFolderAsync(session, folder, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>The first objects whose names start with a prefix, without delimiter.</summary>
    private Task<GcsObjectList> ListPrefixAsync(GcsSession session, string prefix, int count, ItemId item, CancellationToken cancellationToken) =>
        session.Client.SendJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(session.ObjectsPath, new GcsQuery().Add("prefix", prefix).Add("maxResults", count))),
            GcsJsonContext.Default.GcsObjectList,
            new GcsRequest { Operation = "Looking up a folder", Item = item, Idempotent = true },
            cancellationToken);

    // ------------------------------------------------------------------------------------------------------
    // Items

    /// <summary>The item of an object.</summary>
    internal StorageItem FileItem(GcsSession session, GcsObject entry, ItemId id, ItemId? parent = null) => new()
    {
        Id = id,
        ParentId = parent ?? GcsKeys.ParentOf(id),
        Name = GcsKeys.NameOf(id),
        Kind = ItemKind.File,
        Size = entry.Size,
        ModifiedUtc = ModifiedTimeOf(entry),
        Version = VersionOf(entry),
        ContentVersion = entry.Generation?.ToString(CultureInfo.InvariantCulture),
        Hashes = HashesOf(entry),
        MimeType = string.IsNullOrEmpty(entry.ContentType) ? null : entry.ContentType,
        Flags = session.Versioning ? ItemFlags.Versioned : ItemFlags.None,
    };

    /// <summary>The version text of an object, or <c>null</c> when the service did not report its generations.</summary>
    internal static string? VersionOf(GcsObject entry) =>
        entry.Generation is { } generation && entry.Metageneration is { } metageneration
            ? new GcsVersion(generation, metageneration).ToString()
            : null;

    /// <summary>The digests the service reports for an object, in the notation of <see cref="ContentHash"/>.</summary>
    internal static IReadOnlyList<ContentHash> HashesOf(GcsObject entry)
    {
        var hashes = new List<ContentHash>(2);
        if (!string.IsNullOrEmpty(entry.Md5Hash))
        {
            byte[]? md5 = TryBase64(entry.Md5Hash);
            if (md5 is { Length: 16 })
            {
                hashes.Add(new ContentHash(HashAlgorithms.Md5, Convert.ToHexStringLower(md5)));
            }
        }

        if (Crc32C.FromBase64(entry.Crc32C) is { } crc)
        {
            hashes.Add(new ContentHash(HashAlgorithms.Crc32C, Crc32C.ToHex(crc)));
        }

        return hashes;
    }

    /// <summary>The modification time of an object: the kept time of its metadata, else when its content was written.</summary>
    internal static DateTimeOffset? ModifiedTimeOf(GcsObject entry)
    {
        if (ReadModifiedTime(entry.Metadata) is { } kept)
        {
            return kept;
        }

        return (entry.TimeCreated ?? entry.Updated) is { } written ? TruncateToSeconds(written) : null;
    }

    /// <summary>The modification time kept in custom metadata, when there is one.</summary>
    internal static DateTimeOffset? ReadModifiedTime(IReadOnlyDictionary<string, string?>? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        if (metadata.TryGetValue(GcsConstants.ModifiedTimeMetadata, out string? seconds) && ParseSeconds(seconds) is { } kept)
        {
            return kept;
        }

        if (metadata.TryGetValue(GcsConstants.AlternateModifiedTimeMetadata, out string? other) && !string.IsNullOrWhiteSpace(other))
        {
            if (ParseSeconds(other) is { } numeric)
            {
                return numeric;
            }

            if (DateTimeOffset.TryParse(LimitFraction(other.Trim()), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed))
            {
                return TruncateToSeconds(parsed);
            }
        }

        return null;
    }

    /// <summary>The text written to the modification-time metadata entry: whole seconds since 1970-01-01 UTC.</summary>
    internal static string FormatModifiedTime(DateTimeOffset value) =>
        TruncateToSeconds(value).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal seconds)
            || seconds < -62_135_596_800m
            || seconds >= 253_402_300_800m)
        {
            return null;
        }

        long ticks = (long)(seconds * TimeSpan.TicksPerSecond);
        return TruncateToSeconds(DateTimeOffset.UnixEpoch.AddTicks(ticks));
    }

    /// <summary>RFC 3339 allows any number of fractional digits; the parser takes at most seven.</summary>
    private static string LimitFraction(string text)
    {
        int separator = text.IndexOf('T', StringComparison.OrdinalIgnoreCase);
        int dot = separator < 0 ? -1 : text.IndexOf('.', separator);
        if (dot < 0)
        {
            return text;
        }

        int end = dot + 1;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        return end - dot - 1 <= 7 ? text : text[..(dot + 8)] + text[end..];
    }

    private static byte[]? TryBase64(string text)
    {
        Span<byte> buffer = stackalloc byte[64];
        return Convert.TryFromBase64String(text, buffer, out int written) ? buffer[..written].ToArray() : null;
    }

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

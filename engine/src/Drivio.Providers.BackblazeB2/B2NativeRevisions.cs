using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>Native B2 version history, including hide markers and per-version permanent deletion.</summary>
internal sealed class B2NativeRevisions : IRevisionOperations
{
    private readonly B2NativeStorageProvider _provider;

    public B2NativeRevisions(B2NativeStorageProvider provider)
    {
        _provider = provider;
        Support = new RevisionSupport
        {
            Actions = provider.CanWrite
                ? RevisionActions.Download | RevisionActions.Restore | RevisionActions.Delete | RevisionActions.DeleteAll
                : RevisionActions.Download,
        };
    }

    /// <inheritdoc />
    public RevisionSupport Support { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string key = _provider.Key(item);
        (string? startName, string? startId) = ParseCursor(continuationToken);
        bool first = continuationToken is null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            B2FilePage page = await _provider.Client.CallAsync<B2FilePage>("b2_list_file_versions", new
            {
                bucketId = _provider.BucketId,
                prefix = key,
                startFileName = startName,
                startFileId = startId,
                maxFileCount = 1000,
            }, cancellationToken).ConfigureAwait(false);
            var revisions = new List<Revision>();
            foreach (B2File file in page.Files)
            {
                if (!string.Equals(file.FileName, key, StringComparison.Ordinal) || file.FileId is null)
                {
                    continue;
                }

                bool hidden = file.Action == "hide";
                bool current = first && revisions.Count == 0 && !hidden;
                revisions.Add(new Revision
                {
                    Id = file.FileId,
                    ModifiedUtc = hidden ? DateTimeOffset.FromUnixTimeMilliseconds(file.UploadTimestamp) : file.ModifiedUtc,
                    Size = hidden ? null : file.ContentLength,
                    Version = file.FileId,
                    State = hidden ? RevisionState.Deleted : current ? RevisionState.Current : RevisionState.None,
                    Actions = !_provider.CanWrite ? hidden ? RevisionActions.None : RevisionActions.Download
                        : hidden ? RevisionActions.Delete : current
                        ? RevisionActions.Download
                        : RevisionActions.Download | RevisionActions.Restore | RevisionActions.Delete,
                });
            }

            string? next = page.NextFileName is { } nextName
                && string.Equals(nextName, key, StringComparison.Ordinal) && page.NextFileId is { } nextId
                ? Cursor(nextName, nextId) : null;
            yield return new RevisionPage(revisions, next);
            if (next is null)
            {
                yield break;
            }

            first = false;
            startName = page.NextFileName;
            startId = page.NextFileId;
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
        }

        if (length == 0)
        {
            return Stream.Null;
        }

        B2File version = await FindVersionAsync(item, revisionId, cancellationToken).ConfigureAwait(false);
        if (version.Action == "hide")
        {
            throw StorageException.NotSupported("downloading a hide marker");
        }

        if (offset >= version.ContentLength)
        {
            return Stream.Null;
        }

        return await _provider.OpenVersionAsync(revisionId, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        _provider.EnsureWritable();
        B2File version = await FindVersionAsync(item, revisionId, cancellationToken).ConfigureAwait(false);
        if (version.Action == "hide")
        {
            throw StorageException.NotSupported("restoring a hide marker");
        }

        B2File restored = await _provider.CopyFileAsync(version, _provider.Key(item), cancellationToken)
            .ConfigureAwait(false);
        return _provider.FileItem(restored);
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        _provider.EnsureWritable();
        B2File version = await FindVersionAsync(item, revisionId, cancellationToken).ConfigureAwait(false);
        if (await _provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) is { Version: { } current }
            && string.Equals(current, revisionId, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await _provider.Client.CallAsync<B2File>("b2_delete_file_version",
            new { fileName = version.FileName, fileId = revisionId }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        _provider.EnsureWritable();
        string? current = (await _provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false))?.Version;
        var previous = new List<B2File>();
        await foreach (B2File version in EnumerateAsync(item, cancellationToken).ConfigureAwait(false))
        {
            if (version.FileId is { } id && !string.Equals(id, current, StringComparison.Ordinal))
            {
                previous.Add(version);
            }
        }

        foreach (B2File version in previous)
        {
            await _provider.Client.CallAsync<B2File>("b2_delete_file_version",
                new { fileName = version.FileName, fileId = version.FileId }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey,
        CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported(actionKey));

    internal async IAsyncEnumerable<B2File> EnumerateAsync(ItemId item,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string key = _provider.Key(item);
        string? name = null;
        string? id = null;
        while (true)
        {
            B2FilePage page = await _provider.Client.CallAsync<B2FilePage>("b2_list_file_versions", new
            {
                bucketId = _provider.BucketId,
                prefix = key,
                startFileName = name,
                startFileId = id,
                maxFileCount = 1000,
            }, cancellationToken).ConfigureAwait(false);
            foreach (B2File file in page.Files)
            {
                if (string.Equals(file.FileName, key, StringComparison.Ordinal))
                {
                    yield return file;
                }
            }

            if (!string.Equals(page.NextFileName, key, StringComparison.Ordinal) || page.NextFileId is null)
            {
                yield break;
            }

            name = page.NextFileName;
            id = page.NextFileId;
        }
    }

    internal async Task<B2File> FindVersionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        await foreach (B2File file in EnumerateAsync(item, cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(file.FileId, revisionId, StringComparison.Ordinal))
            {
                return file;
            }
        }

        throw StorageException.NotFound(item);
    }

    private static string Cursor(string name, string id) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { name, id }));

    private static (string?, string?) ParseCursor(string? token)
    {
        if (token is null)
        {
            return (null, null);
        }

        try
        {
            string[]? parts = JsonSerializer.Deserialize<string[]>(Convert.FromBase64String(token));
            return parts is { Length: 2 } ? (parts[0], parts[1])
                : throw new FormatException("The cursor has the wrong number of fields.");
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The B2 version cursor is invalid.", exception);
        }
    }
}

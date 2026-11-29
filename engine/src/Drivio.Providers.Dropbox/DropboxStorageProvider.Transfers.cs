using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox;

internal sealed partial class DropboxStorageProvider
{
    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ReadOptions.Default;
        string path = DropboxPaths.ToApi(file);
        if (path.Length == 0)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (options.ExportMimeType is { Length: > 0 } mime)
        {
            StorageItem item = await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            if (item.Kind == ItemKind.NativeDocument)
            {
                CheckVersion(file, options.IfVersion, item.Version);
                return await OpenExportAsync(item, mime, offset, length, cancellationToken).ConfigureAwait(false);
            }

            if (item.IsFolder)
            {
                throw StorageException.WrongItemType(file, ItemKind.File);
            }
        }

        if (length == 0)
        {
            // Nothing to transfer; the item must still exist as a file of the expected version.
            StorageItem item = await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            if (item.IsFolder)
            {
                throw StorageException.WrongItemType(file, ItemKind.File);
            }

            CheckVersion(file, options.IfVersion, item.Version);
            return new MemoryStream([], writable: false);
        }

        DropboxLog.Request(_logger, "files/download", path);
        DropboxDownload download;
        try
        {
            download = await Api.DownloadAsync("files/download", DropboxJson.Object("path", path), offset, length, "Reading a file", file, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("unsupported_file"))
        {
            StorageItem? item = await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false);
            if (item?.Kind == ItemKind.NativeDocument)
            {
                CheckVersion(file, options.IfVersion, item.Version);
                return await OpenExportAsync(item, mime: null, offset, length, cancellationToken).ConfigureAwait(false);
            }

            throw new StorageException(StorageErrorKind.NotSupported, "The item is a cloud document that can only be exported.", exception)
            {
                ItemId = file,
                ProviderCode = exception.ProviderCode,
            };
        }

        if (download.Response is null)
        {
            // The range starts at or after the end of the file.
            return new MemoryStream([], writable: false);
        }

        try
        {
            if (options.IfVersion is not null && download.Result is { } result)
            {
                CheckVersion(file, options.IfVersion, DropboxJson.String(result, "rev"));
            }

            Stream body = await download.Response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            long skip = 0;
            if ((offset > 0 || length is not null) && !download.Partial)
            {
                DropboxLog.RangeIgnored(_logger, path);
                skip = offset;
            }

            return new DownloadStream(download, body, skip, length);
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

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
        target.Validate();
        ArgumentNullException.ThrowIfNull(content);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length > DropboxConstants.MaxFileSize)
        {
            throw StorageException.TooLarge(length, DropboxConstants.MaxFileSize);
        }

        DropboxCommit commit = await PrepareCommitAsync(target, options, cancellationToken).ConfigureAwait(false);
        if (length is not { } known || known > _tuning.MaxRequestBody)
        {
            // More than one request can carry, or an unknown length: a session the provider drives itself.
            return await DropboxUploadSession.UploadAllAsync(this, commit, content, length, progress, cancellationToken).ConfigureAwait(false);
        }

        DropboxLog.Request(_logger, "files/upload", commit.Path);
        JsonElement result;
        string? sent;
        try
        {
            (result, sent) = await Api.UploadAsync("files/upload", commit.UploadArgs(), content, known, progress, computeHash: true, "Uploading a file", commit.Item, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception)
        {
            throw commit.MapWriteFailure(exception);
        }

        StorageItem item = DropboxItems.ReadItem(result, "Uploading a file");
        VerifyHash(sent, item, "Uploading a file");
        Observe(item);
        return item;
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

        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        if (totalLength > DropboxConstants.MaxFileSize)
        {
            throw StorageException.TooLarge(totalLength, DropboxConstants.MaxFileSize);
        }

        DropboxCommit commit = await PrepareCommitAsync(target, options ?? UploadOptions.Default, cancellationToken).ConfigureAwait(false);
        return await DropboxUploadSession.StartAsync(this, commit, totalLength, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        return await DropboxUploadSession.ResumeAsync(this, resumeToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fails when the content the service reports differs from what was sent.</summary>
    internal void VerifyHash(string? sent, StorageItem item, string operation)
    {
        if (sent is null || item.GetHash(DropboxConstants.HashAlgorithm) is not { } reported)
        {
            return;
        }

        if (!string.Equals(reported.Value, sent, StringComparison.OrdinalIgnoreCase))
        {
            DropboxLog.HashMismatch(_logger, operation);
            throw StorageException.Integrity("the content hash the service reports does not match the bytes that were sent", item.Id);
        }
    }

    /// <summary>Resolves an upload target to the commit rule of the service.</summary>
    private async Task<DropboxCommit> PrepareCommitAsync(UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        DateTimeOffset? modified = options.ModifiedUtc is { } time ? TruncateToSeconds(time) : null;
        string? expected = options.ExpectedHash is { Algorithm: DropboxConstants.HashAlgorithm } hash ? hash.Value.ToLowerInvariant() : null;

        if (target.Existing is { } existing)
        {
            string path = DropboxPaths.ToApi(existing);
            if (path.Length == 0)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            if (options.IfVersion is { } version)
            {
                CheckRevisionShape(existing, version);
                return new DropboxCommit(path, DropboxWriteMode.Update, version, false, modified, expected);
            }

            // The service would recreate a deleted file; the contract wants it reported.
            StorageItem current = await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(existing);
            if (current.IsFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            return new DropboxCommit(path, DropboxWriteMode.Overwrite, null, false, modified, expected);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        DropboxPaths.CheckName(name);
        string child = DropboxPaths.Child(parent, name);
        await EnsureFolderAsync(parent, cancellationToken).ConfigureAwait(false);
        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                return new DropboxCommit(child, DropboxWriteMode.Add, null, false, modified, expected);
            case ConflictPolicy.Rename:
                return new DropboxCommit(child, DropboxWriteMode.Add, null, true, modified, expected);
            default:
                if (options.IfVersion is { } replaced)
                {
                    CheckRevisionShape(DropboxPaths.FromApi(DropboxPaths.Lower(child)), replaced);
                    return new DropboxCommit(child, DropboxWriteMode.Update, replaced, false, modified, expected);
                }

                return new DropboxCommit(child, DropboxWriteMode.Overwrite, null, false, modified, expected);
        }
    }

    private async Task<Stream> OpenExportAsync(StorageItem item, string? mime, long offset, long? length, CancellationToken cancellationToken)
    {
        if (offset != 0 || length is not null)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "An exported document is read from the start, without a length.") { ItemId = item.Id };
        }

        string selectedMime = mime ?? item.ExportFormats.FirstOrDefault()?.MimeType ?? string.Empty;
        string format = DropboxItems.FormatForMime(selectedMime, item)
            ?? throw new StorageException(StorageErrorKind.NotSupported, "The document cannot be exported to the requested format.") { ItemId = item.Id };
        string path = DropboxPaths.ToApi(item.Id);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteString("export_format", format);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_logger, "files/export", path);
        DropboxDownload download = await Api.DownloadAsync("files/export", args, 0, null, "Exporting a document", item.Id, cancellationToken).ConfigureAwait(false);
        if (download.Response is null)
        {
            return new MemoryStream([], writable: false);
        }

        try
        {
            Stream body = await download.Response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new DownloadStream(download, body, 0, null);
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    private static void CheckVersion(ItemId item, string? expected, string? actual)
    {
        if (expected is not null && !string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(item, "the file has another version now");
        }
    }

    /// <summary>A precondition with a value that is not a revision can never hold.</summary>
    private static void CheckRevisionShape(ItemId item, string version)
    {
        if (!DropboxCommit.IsRevision(version))
        {
            throw StorageException.Conflict(item, "the expected version is not a version of this store");
        }
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        DateTimeOffset utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }
}

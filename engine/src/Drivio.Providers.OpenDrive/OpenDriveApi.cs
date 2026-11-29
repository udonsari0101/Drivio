using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>The outcome of sending one upload chunk.</summary>
internal enum ChunkOutcome
{
    /// <summary>The chunk was stored.</summary>
    Stored = 0,

    /// <summary>The service refused the chunk as too large and named the largest size it accepts.</summary>
    TooLarge,

    /// <summary>The service already has more of the file than the chunk's offset (the answer of an earlier attempt was lost).</summary>
    AlreadyHave,
}

/// <summary>
/// The calls of the OpenDrive REST API v1 the provider uses, one method each, with the parameter names and
/// types of the public API guide (sections in the comments). Addresses carry the session id where the guide
/// puts it in the path; POST and PUT parameters travel as a JSON object.
/// </summary>
internal sealed class OpenDriveApi
{
    public OpenDriveApi(OpenDriveClient client)
    {
        Client = client;
    }

    public OpenDriveClient Client { get; }

    private static string S(string value) => OpenDriveClient.Segment(value);

    private static string N(long value) => OpenDriveClient.Number(value);

    // ------------------------------------------------------------------ folders (5)

    /// <summary>5.6 <c>GET folder/list.json/{session_id}/{folder_id}</c>; with an offset at most 100 entries.</summary>
    public async Task<OdFolderPage> ListFolderAsync(string folderId, long? offset, long lastRequestTime, bool foldersOnly, ItemId? item, CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "folder/list.json/" + S(sid) + "/" + S(folderId) + OpenDriveClient.Query(
                    ("offset", offset is { } value ? N(value) : null),
                    ("last_request_time", offset is null && lastRequestTime == 0 ? null : N(lastRequestTime)),
                    ("only_subfolders", foldersOnly ? "1" : null)),
                Operation = "Listing a folder",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return Parse(json, OdFolderPage.Parse, "Listing a folder");
    }

    /// <summary>5.4 <c>GET folder/info.json/{session_id}/{folder_id}</c>; <c>null</c> when the folder does not exist.</summary>
    public async Task<OdFolder?> FolderInfoAsync(string folderId, ItemId? item, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await Client.SendAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "folder/info.json/" + S(sid) + "/" + S(folderId),
                Operation = "Reading a folder",
                Item = item,
                Accept = [400, 404],
            },
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return null;
        }

        JsonElement json = await Client.ReadJsonAsync(response, "Reading a folder", cancellationToken).ConfigureAwait(false);
        return Parse(json, OdFolder.Parse, "Reading a folder");
    }

    /// <summary>4.4 <c>GET file/info.json/{file_id}?session_id=</c>; <c>null</c> when the file does not exist.</summary>
    public async Task<OdFile?> FileInfoAsync(string fileId, ItemId? item, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await Client.SendAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "file/info.json/" + S(fileId) + OpenDriveClient.Query(("session_id", sid)),
                Operation = "Reading a file",
                Item = item,
                Accept = [400, 404],
            },
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return null;
        }

        JsonElement json = await Client.ReadJsonAsync(response, "Reading a file", cancellationToken).ConfigureAwait(false);
        return Parse(json, OdFile.Parse, "Reading a file");
    }

    /// <summary>
    /// 5.5 <c>GET folder/itembyname.json/{session_id}/{folder_id}?name=</c>: the folder or file with that name.
    /// <c>FolderMissing</c> when the folder itself does not exist.
    /// </summary>
    public async Task<(OdFolder? Folder, OdFile? File, bool FolderMissing)> ItemByNameAsync(string folderId, string name, ItemId? item, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await Client.SendAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "folder/itembyname.json/" + S(sid) + "/" + S(folderId) + OpenDriveClient.Query(("name", name)),
                Operation = "Looking up a name",
                Item = item,
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode == 404)
        {
            response.Dispose();
            return (null, null, true);
        }

        JsonElement json = await Client.ReadJsonAsync(response, "Looking up a name", cancellationToken).ConfigureAwait(false);
        OdFolder? folder = json.Items("Folders").Select(OdFolder.Parse).FirstOrDefault();
        OdFile? file = json.Items("Files").Select(OdFile.Parse).FirstOrDefault();
        return (folder, file, false);
    }

    /// <summary>5.10 <c>POST folder.json</c>: a private folder.</summary>
    public async Task<OdFolder> CreateFolderAsync(string parentId, string name, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "folder.json",
                    Json = sid => new JsonBody()
                        .Add("session_id", sid)
                        .Add("folder_name", name)
                        .Add("folder_sub_parent", parentId)
                        .Add("folder_is_public", 0),
                    Operation = "Creating a folder",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFolder.Parse,
            "Creating a folder");

    /// <summary>5.14 <c>POST folder/rename.json</c>.</summary>
    public async Task<OdFolder> RenameFolderAsync(string folderId, string name, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "folder/rename.json",
                    Json = sid => new JsonBody().Add("session_id", sid).Add("folder_id", folderId).Add("folder_name", name),
                    Operation = "Renaming a folder",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFolder.Parse,
            "Renaming a folder");

    /// <summary>5.12 <c>POST folder/move_copy.json</c>.</summary>
    public async Task<OdFolder> MoveCopyFolderAsync(string folderId, string destinationId, bool move, string newName, ItemId? item, CancellationToken cancellationToken)
    {
        string operation = move ? "Moving a folder" : "Copying a folder";
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "folder/move_copy.json",
                Json = sid =>
                {
                    JsonBody body = new JsonBody()
                        .Add("session_id", sid)
                        .Add("folder_id", folderId)
                        .Add("dst_folder_id", destinationId)
                        .Add("move", move)
                        .Add("new_folder_name", newName);
                    return move ? body : body.Add("copy_recursive", true);
                },
                Operation = operation,
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return Parse(json, OdFolder.Parse, operation);
    }

    /// <summary>
    /// 5.18 <c>POST folder/trash.json</c>. A folder that is gone or in the trash already fails with
    /// <see cref="StorageErrorKind.NotFound"/>.
    /// </summary>
    public Task<int> TrashFolderAsync(string folderId, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAndCloseAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "folder/trash.json",
                Json = sid => new JsonBody().Add("session_id", sid).Add("folder_id", folderId),
                Operation = "Moving a folder to the trash",
                Item = item,
            },
            cancellationToken);

    /// <summary>5.13 <c>POST folder/remove.json</c>: permanently, with everything below. A folder that is gone fails with <see cref="StorageErrorKind.NotFound"/>.</summary>
    public Task<int> RemoveFolderAsync(string folderId, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAndCloseAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "folder/remove.json",
                Json = sid => new JsonBody().Add("session_id", sid).Add("folder_id", folderId),
                Operation = "Deleting a folder",
                Item = item,
            },
            cancellationToken);

    /// <summary>5.15 <c>POST folder/restore.json</c>.</summary>
    public async Task<OdFolder> RestoreFolderAsync(string folderId, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "folder/restore.json",
                    Json = sid => new JsonBody().Add("session_id", sid).Add("folder_id", folderId),
                    Operation = "Restoring a folder",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFolder.Parse,
            "Restoring a folder");

    /// <summary>5.8 <c>GET folder/trashlist.json/{session_id}</c>.</summary>
    public async Task<(IReadOnlyList<OdFolder> Folders, IReadOnlyList<OdFile> Files, long Total)> TrashListAsync(long offset, CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "folder/trashlist.json/" + S(sid) + OpenDriveClient.Query(("offset", N(offset))),
                Operation = "Listing the trash",
            },
            cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<OdFolder> folders = [.. json.Items("Folders").Select(OdFolder.Parse)];
            IReadOnlyList<OdFile> files = [.. json.Items("Files").Select(OdFile.Parse)];
            long total = (json.Int64("TotalFiles") ?? -1) + (json.Int64("TotalFolders") ?? -1);
            return (folders, files, json.Int64("TotalFiles") is null || json.Int64("TotalFolders") is null ? -1 : total);
        }
        catch (JsonException exception)
        {
            throw Unreadable("Listing the trash", exception);
        }
    }

    /// <summary>5.20 <c>DELETE folder/trash.json/{session_id}</c>.</summary>
    public Task<int> EmptyTrashAsync(CancellationToken cancellationToken) =>
        Client.SendAndCloseAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Delete,
                Address = sid => "folder/trash.json/" + S(sid),
                Operation = "Emptying the trash",
            },
            cancellationToken);

    /// <summary>5.17 <c>POST folder/setaccess.json</c>.</summary>
    public async Task<OdFolder> SetFolderAccessAsync(string folderId, int access, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "folder/setaccess.json",
                    Json = sid => new JsonBody().Add("session_id", sid).Add("folder_id", folderId).Add("folder_is_public", access),
                    Operation = "Changing the access of a folder",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFolder.Parse,
            "Changing the access of a folder");

    /// <summary>5.2 <c>GET folder/expiringlink.json/{session_id}/{date}/{counter}/{folder_id}/{enable}</c>.</summary>
    public async Task<OdExpiringLink> FolderExpiringLinkAsync(string folderId, string date, long counter, bool enforce, ItemId? item, CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "folder/expiringlink.json/" + S(sid) + "/" + S(date) + "/" + N(counter) + "/" + S(folderId) + "/" + (enforce ? "1" : "0"),
                Operation = "Creating an expiring link",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return OdExpiringLink.Parse(json) is { } link
            ? link with { Date = date, CounterMax = counter, CounterEnforced = enforce }
            : throw Unreadable("Creating an expiring link", null);
    }

    /// <summary>5.3 <c>GET folder/folderexpiringlinks.json/{session_id}/{folder_id}</c>; <c>null</c> when there is none.</summary>
    public async Task<OdExpiringLink?> FolderExpiringLinkInfoAsync(string folderId, ItemId? item, CancellationToken cancellationToken) =>
        OdExpiringLink.Parse(await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "folder/folderexpiringlinks.json/" + S(sid) + "/" + S(folderId),
                Operation = "Reading an expiring link",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false));

    // ------------------------------------------------------------------ files (4)

    /// <summary>4.10 <c>POST file/move_copy.json</c>.</summary>
    public async Task<OdFile> MoveCopyFileAsync(string fileId, string destinationId, bool move, bool overwrite, string newName, ItemId? item, CancellationToken cancellationToken)
    {
        string operation = move ? "Moving a file" : "Copying a file";
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "file/move_copy.json",
                Json = sid => new JsonBody()
                    .Add("session_id", sid)
                    .Add("src_file_id", fileId)
                    .Add("dst_folder_id", destinationId)
                    .Add("move", move ? "true" : "false")
                    .Add("overwrite_if_exists", overwrite ? "true" : "false")
                    .Add("new_file_name", newName),
                Operation = operation,
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return Parse(json, OdFile.Parse, operation);
    }

    /// <summary>4.11 <c>POST file/rename.json</c>.</summary>
    public async Task<OdFile> RenameFileAsync(string fileId, string newName, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "file/rename.json",
                    Json = sid => new JsonBody().Add("session_id", sid).Add("new_file_name", newName).Add("file_id", fileId),
                    Operation = "Renaming a file",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFile.Parse,
            "Renaming a file");

    /// <summary>
    /// 4.14 <c>POST file/trash.json</c>. A file that is gone or in the trash already ("File is already deleted")
    /// fails with <see cref="StorageErrorKind.NotFound"/>.
    /// </summary>
    public Task<int> TrashFileAsync(string fileId, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAndCloseAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "file/trash.json",
                Json = sid => new JsonBody().Add("session_id", sid).Add("file_id", fileId),
                Operation = "Moving a file to the trash",
                Item = item,
            },
            cancellationToken);

    /// <summary>4.17 <c>DELETE file.json/{session_id}/{file_id}</c>: permanently, in the trash or not. A file that is gone fails with <see cref="StorageErrorKind.NotFound"/>.</summary>
    public Task<int> DeleteFileAsync(string fileId, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAndCloseAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Delete,
                Address = sid => "file.json/" + S(sid) + "/" + S(fileId),
                Operation = "Deleting a file",
                Item = item,
            },
            cancellationToken);

    /// <summary>4.12 <c>POST file/restore.json</c>.</summary>
    public async Task<OdFile> RestoreFileAsync(string fileId, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "file/restore.json",
                    Json = sid => new JsonBody().Add("session_id", sid).Add("file_id", fileId),
                    Operation = "Restoring a file",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFile.Parse,
            "Restoring a file");

    /// <summary>4.16 <c>PUT file/filesettings.json</c> with <c>file_modification_time</c>.</summary>
    public async Task<OdFile> SetFileModifiedAsync(string fileId, DateTimeOffset modified, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Put,
                    Address = _ => "file/filesettings.json",
                    Json = sid => new JsonBody()
                        .Add("session_id", sid)
                        .Add("file_id", fileId)
                        .Add("file_modification_time", modified.ToUnixTimeSeconds()),
                    Operation = "Setting the modification time",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFile.Parse,
            "Setting the modification time");

    /// <summary>4.8 <c>POST file/access.json</c>.</summary>
    public async Task<OdFile> SetFileAccessAsync(string fileId, int access, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "file/access.json",
                    Json = sid => new JsonBody().Add("session_id", sid).Add("file_id", fileId).Add("file_ispublic", access),
                    Operation = "Changing the access of a file",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFile.Parse,
            "Changing the access of a file");

    /// <summary>4.1 <c>GET file/expiringlink.json/{session_id}/{date}/{counter}/{file_id}/{enable}</c>.</summary>
    public async Task<OdExpiringLink> FileExpiringLinkAsync(string fileId, string date, long counter, bool enforce, ItemId? item, CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "file/expiringlink.json/" + S(sid) + "/" + S(date) + "/" + N(counter) + "/" + S(fileId) + "/" + (enforce ? "1" : "0"),
                Operation = "Creating an expiring link",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return OdExpiringLink.Parse(json) is { } link
            ? link with { Date = date, CounterMax = counter, CounterEnforced = enforce }
            : throw Unreadable("Creating an expiring link", null);
    }

    /// <summary>4.2 <c>GET file/fileexpiringlinks.json/{session_id}/{file_id}</c>; <c>null</c> when there is none.</summary>
    public async Task<OdExpiringLink?> FileExpiringLinkInfoAsync(string fileId, ItemId? item, CancellationToken cancellationToken) =>
        OdExpiringLink.Parse(await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "file/fileexpiringlinks.json/" + S(sid) + "/" + S(fileId),
                Operation = "Reading an expiring link",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false));

    /// <summary>4.3 <c>GET file/fileversions.json/{session_id}/{file_group_id}</c>.</summary>
    public async Task<IReadOnlyList<OdVersion>> FileVersionsAsync(long groupId, ItemId? item, CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "file/fileversions.json/" + S(sid) + "/" + N(groupId),
                Operation = "Listing versions",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return OdVersion.ParseList(json);
    }

    /// <summary>4.18 <c>DELETE file/removefileversion.json/{session_id}/{file_id}</c>.</summary>
    public Task<int> RemoveFileVersionAsync(string versionId, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAndCloseAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Delete,
                Address = sid => "file/removefileversion.json/" + S(sid) + "/" + S(versionId),
                Operation = "Deleting a version",
                Item = item,
            },
            cancellationToken);

    /// <summary>4.6 <c>GET file/thumb.json/{file_id}?session_id=</c>; the response is returned unread.</summary>
    public Task<HttpResponseMessage> ThumbnailAsync(string fileId, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "file/thumb.json/" + S(fileId) + OpenDriveClient.Query(("session_id", sid)),
                Operation = "Reading a thumbnail",
                Item = item,
                Configure = message =>
                {
                    message.Headers.Accept.Clear();
                    message.Headers.Accept.ParseAdd("image/*");
                },
            },
            cancellationToken);

    // ------------------------------------------------------------------ download (3)

    /// <summary>3.1 <c>GET download/file.json/{file_id}?session_id=</c> with a byte range; 416 is returned to the caller.</summary>
    public Task<HttpResponseMessage> DownloadAsync(string fileId, long offset, long? length, ItemId? item, CancellationToken cancellationToken) =>
        Client.SendAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Get,
                Address = sid => "download/file.json/" + S(fileId) + OpenDriveClient.Query(("session_id", sid)),
                Operation = "Downloading a file",
                Item = item,
                Accept = [416],
                ErrorContext = OpenDriveErrorContext.Download,
                Configure = message =>
                {
                    message.Headers.Accept.Clear();
                    if (offset > 0 || length is not null)
                    {
                        message.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
                    }
                },
            },
            cancellationToken);

    // ------------------------------------------------------------------ upload (12)

    /// <summary>
    /// 12.3 <c>POST upload/create_file.json</c>. With <paramref name="openIfExists"/> an existing file of the
    /// name is returned instead of a 409.
    /// </summary>
    public async Task<(OdFile File, OdUploadTicket Ticket)> CreateFileAsync(
        string folderId,
        string name,
        long size,
        string? md5,
        bool openIfExists,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "upload/create_file.json",
                Json = sid => new JsonBody()
                    .Add("session_id", sid)
                    .Add("folder_id", folderId)
                    .Add("file_name", name)
                    .Add("file_size", size)
                    .AddIf("file_hash", md5)
                    .Add("open_if_exists", openIfExists ? 1L : 0L),
                Operation = "Creating a file",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        try
        {
            return (OdFile.Parse(json), OdUploadTicket.Parse(json));
        }
        catch (JsonException exception)
        {
            throw Unreadable("Creating a file", exception);
        }
    }

    /// <summary>12.4 <c>POST upload/open_file_upload.json</c>.</summary>
    public async Task<OdUploadTicket> OpenUploadAsync(string fileId, long size, string? md5, ItemId? item, CancellationToken cancellationToken)
    {
        JsonElement json = await Client.SendJsonAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = _ => "upload/open_file_upload.json",
                Json = sid => new JsonBody()
                    .Add("session_id", sid)
                    .Add("file_id", fileId)
                    .Add("file_size", size)
                    .AddIf("file_hash", md5),
                Operation = "Opening an upload",
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return OdUploadTicket.Parse(json);
    }

    /// <summary>
    /// 12.6 <c>POST upload/upload_file_chunk2.json/{session_id}/{file_id}?temp_location=&amp;chunk_offset=&amp;chunk_size=</c>
    /// with the data in the multipart field <c>file_data</c>. A refused size and an offset the service is
    /// already past are outcomes, not failures.
    /// </summary>
    public async Task<(ChunkOutcome Outcome, long Value)> UploadChunkAsync(
        string fileId,
        string tempLocation,
        long offset,
        ReadOnlyMemory<byte> data,
        TransferProgress? progress,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await Client.SendAsync(
            new OpenDriveRequest
            {
                Method = HttpMethod.Post,
                Address = sid => "upload/upload_file_chunk2.json/" + S(sid) + "/" + S(fileId) + OpenDriveClient.Query(
                    ("temp_location", tempLocation),
                    ("chunk_offset", N(offset)),
                    ("chunk_size", N(data.Length))),
                Content = _ =>
                {
                    var multipart = new MultipartFormDataContent();
                    var part = new ChunkContent(data, progress);
                    part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    multipart.Add(part, "file_data", "chunk");
                    return multipart;
                },
                Operation = "Uploading a chunk",
                Item = item,
                Accept = [400, 413],
            },
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            int status = (int)response.StatusCode;
            if (status == 413)
            {
                long? limit = response.Headers.TryGetValues(OpenDriveConstants.MaxChunkSizeHeader, out IEnumerable<string>? values)
                    && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) && parsed > 0
                        ? parsed
                        : null;
                if (limit is { } max && max < data.Length)
                {
                    return (ChunkOutcome.TooLarge, max);
                }

                throw await OpenDriveErrors.FromResponseAsync(response, "Uploading a chunk", item, OpenDriveErrorContext.General, cancellationToken).ConfigureAwait(false);
            }

            if (status == 400)
            {
                OdError error = await OpenDriveErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
                if (error.UploadedOffset is { } uploaded && uploaded > offset && uploaded <= offset + data.Length)
                {
                    return (ChunkOutcome.AlreadyHave, uploaded);
                }

                throw OpenDriveErrors.ToException(error, null, "Uploading a chunk", item);
            }

            JsonElement json = await Client.ReadJsonAsync(response, "Uploading a chunk", cancellationToken).ConfigureAwait(false);
            long written = json.Int64("TotalWritten") ?? data.Length;
            if (written != data.Length)
            {
                throw StorageException.Integrity(
                    string.Create(CultureInfo.InvariantCulture, $"the service stored {written} of the {data.Length} bytes of a chunk"),
                    item);
            }

            return (ChunkOutcome.Stored, written);
        }
    }

    /// <summary>12.2 <c>POST upload/close_file_upload.json</c>.</summary>
    public async Task<OdFile> CloseUploadAsync(string fileId, long size, string? tempLocation, string? md5, ItemId? item, CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Post,
                    Address = _ => "upload/close_file_upload.json",
                    Json = sid => new JsonBody()
                        .Add("session_id", sid)
                        .Add("file_id", fileId)
                        .Add("file_size", size)
                        .AddIf("temp_location", tempLocation)
                        .AddIf("file_hash", md5),
                    Operation = "Closing an upload",
                    Item = item,
                },
                cancellationToken).ConfigureAwait(false),
            OdFile.Parse,
            "Closing an upload");

    // ------------------------------------------------------------------ users (13)

    /// <summary>13.1 <c>GET users/info.json/{session_id}</c>.</summary>
    public async Task<OdUser> UserInfoAsync(CancellationToken cancellationToken) =>
        Parse(
            await Client.SendJsonAsync(
                new OpenDriveRequest
                {
                    Method = HttpMethod.Get,
                    Address = sid => "users/info.json/" + S(sid),
                    Operation = "Reading the account",
                },
                cancellationToken).ConfigureAwait(false),
            OdUser.Parse,
            "Reading the account");

    // ------------------------------------------------------------------

    private static T Parse<T>(JsonElement json, Func<JsonElement, T> parse, string operation)
    {
        try
        {
            return parse(json);
        }
        catch (JsonException exception)
        {
            throw Unreadable(operation, exception);
        }
        catch (InvalidOperationException exception)
        {
            throw Unreadable(operation, exception);
        }
    }

    private static StorageException Unreadable(string operation, Exception? inner) =>
        new(StorageErrorKind.Unknown, $"{operation}: the service's answer lacks a field the provider needs.", inner);
}

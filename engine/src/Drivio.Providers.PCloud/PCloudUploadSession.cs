using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

internal sealed partial class PCloudStorageProvider
{
    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        PCloudConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (totalLength is not { } total)
        {
            throw StorageException.NotSupported("upload session without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total);
        PCloudApi api = connection.Api;
        (long parentId, string name, _) = await ResolveDestinationAsync(api, target, cancellationToken).ConfigureAwait(false);
        ConflictPolicy conflict = target.IsReplace ? ConflictPolicy.Replace : options.Conflict;
        if (conflict == ConflictPolicy.Fail && await FindChildAsync(api, parentId, name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(PCloudIds.Folder(parentId), name);
        }

        // The content collects in a hidden file next to the target, under a name no listing shows. It is
        // copied to the target in one step at the end, so the target never holds a partial file.
        string sessionName = PCloudConstants.NewSessionFileName();
        long sessionFileId;
        using (HttpClient single = connection.CreateSingleConnectionClient())
        {
            (long fd, long fileId) = await PCloudUploadSession.OpenAsync(
                api,
                single,
                new PCloudQuery().Add("flags", PCloudConstants.OpenCreateWrite).Add("folderid", parentId).Add("name", sessionName),
                PCloudErrorContext.Item,
                cancellationToken).ConfigureAwait(false);
            sessionFileId = fileId;
            await PCloudUploadSession.CloseAsync(api, single, fd, sessionFileId, cancellationToken).ConfigureAwait(false);
        }

        var state = new PCloudSessionState
        {
            Region = api.Region.Code,
            SessionFileId = sessionFileId,
            ParentId = parentId,
            Name = name,
            Conflict = conflict,
            TotalLength = total,
            ModifiedUtc = options.ModifiedUtc,
            CreatedUtc = options.CreatedUtc,
            ExpectedHash = options.ExpectedHash,
        };

        return new PCloudUploadSession(this, connection, state, committed: 0);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        PCloudConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (PCloudSessionState.TryParse(resumeToken) is not { } state
            || !string.Equals(state.Region, connection.Region.Code, StringComparison.Ordinal))
        {
            return null;
        }

        PCloudEntry file;
        try
        {
            file = await StatAsync(connection.Api, state.SessionFileId, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        if (!PCloudConstants.IsSessionFile(file.Name) || file.ParentFolderId != state.ParentId)
        {
            return null;
        }

        long committed = Math.Min(file.Size ?? 0, state.TotalLength);
        return new PCloudUploadSession(this, connection, state, committed);
    }
}

/// <summary>What an upload session needs to be re-attached to after a restart; the resume token is its encoded form.</summary>
internal sealed record PCloudSessionState
{
    private const string Prefix = "pcloud1.";

    public required string Region { get; init; }

    public required long SessionFileId { get; init; }

    public required long ParentId { get; init; }

    public required string Name { get; init; }

    public required ConflictPolicy Conflict { get; init; }

    public required long TotalLength { get; init; }

    public DateTimeOffset? ModifiedUtc { get; init; }

    public DateTimeOffset? CreatedUtc { get; init; }

    public ContentHash? ExpectedHash { get; init; }

    /// <summary>The token: a prefix and the state as URL-safe Base64 JSON. It holds no credential.</summary>
    public string ToToken()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("r", Region);
            writer.WriteNumber("f", SessionFileId);
            writer.WriteNumber("p", ParentId);
            writer.WriteString("n", Name);
            writer.WriteNumber("c", (int)Conflict);
            writer.WriteNumber("l", TotalLength);
            if (ModifiedUtc is { } modified)
            {
                writer.WriteNumber("m", modified.ToUnixTimeSeconds());
            }

            if (CreatedUtc is { } created)
            {
                writer.WriteNumber("k", created.ToUnixTimeSeconds());
            }

            if (ExpectedHash is { } hash)
            {
                writer.WriteString("ha", hash.Algorithm);
                writer.WriteString("hv", hash.Value);
            }

            writer.WriteEndObject();
        }

        return Prefix + Base64Url.EncodeToString(buffer.ToArray());
    }

    /// <summary>Reads a token; <c>null</c> when it is not one of this provider's.</summary>
    public static PCloudSessionState? TryParse(string token)
    {
        if (!token.StartsWith(Prefix, StringComparison.Ordinal) || !Base64Url.IsValid(token.AsSpan(Prefix.Length)))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(Base64Url.DecodeFromChars(token.AsSpan(Prefix.Length)));
            JsonElement root = document.RootElement;
            if (PCloudJson.GetString(root, "r") is not { } region
                || PCloudJson.GetInt64(root, "f") is not { } file
                || PCloudJson.GetInt64(root, "p") is not { } parent
                || PCloudJson.GetString(root, "n") is not { Length: > 0 } name
                || PCloudJson.GetInt64(root, "c") is not { } conflict
                || !Enum.IsDefined((ConflictPolicy)conflict)
                || PCloudJson.GetInt64(root, "l") is not { } length
                || length < 0)
            {
                return null;
            }

            string? algorithm = PCloudJson.GetString(root, "ha");
            string? value = PCloudJson.GetString(root, "hv");
            return new PCloudSessionState
            {
                Region = region,
                SessionFileId = file,
                ParentId = parent,
                Name = name,
                Conflict = (ConflictPolicy)conflict,
                TotalLength = length,
                ModifiedUtc = PCloudJson.GetInt64(root, "m") is { } modified ? PCloudJson.FromUnix(modified) : null,
                CreatedUtc = PCloudJson.GetInt64(root, "k") is { } created ? PCloudJson.FromUnix(created) : null,
                ExpectedHash = algorithm is not null && value is not null ? new ContentHash(algorithm, value) : null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Hides nothing confidential (the state has none) but keeps the target name out of logs.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"PCloudSessionState {{ Region = {Region}, SessionFileId = {SessionFileId}, TotalLength = {TotalLength} }}");
}

/// <summary>
/// An upload session over the service's file-descriptor interface (<c>file_open</c>, <c>file_pwrite</c>,
/// <c>file_close</c>): the content is written part by part into a hidden file next to the target, and
/// copied to the target name in one step when it is complete (<c>copyfile</c>, which applies the conflict
/// rule with <c>noover</c> and keeps the modification time with <c>mtime</c>); the hidden file is removed
/// afterwards. A descriptor is valid only on the connection that opened it, so every part opens, writes
/// and closes on a connection of its own. A lost part leaves the session usable: the hidden file's size is
/// what the service has. The session survives a restart through its resume token.
/// </summary>
internal sealed class PCloudUploadSession : IUploadSession
{
    private readonly PCloudStorageProvider _provider;
    private readonly PCloudConnection _connection;
    private readonly PCloudSessionState _state;
    private long _committed;
    private int _busy;
    private int _finished;

    public PCloudUploadSession(PCloudStorageProvider provider, PCloudConnection connection, PCloudSessionState state, long committed)
    {
        _provider = provider;
        _connection = connection;
        _state = state;
        _committed = committed;
    }

    /// <inheritdoc />
    public string? ResumeToken => _state.ToToken();

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    private ItemId SessionItem => PCloudIds.File(_state.SessionFileId);

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        cancellationToken.ThrowIfCancellationRequested();
        using Guard guard = Enter();
        if (offset != CommittedBytes)
        {
            throw StorageException.Conflict(SessionItem, string.Create(CultureInfo.InvariantCulture, $"the part starts at {offset}, the service has {CommittedBytes} bytes"));
        }

        if (offset + length > _state.TotalLength || (length == 0 && _state.TotalLength != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The part does not fit the length the session was started with.");
        }

        if (length == 0)
        {
            return;
        }

        PCloudApi api = _connection.Api;
        PCloudLog.SessionPart(_provider.Logger, SessionItem.Value, offset, length);
        using HttpClient single = _connection.CreateSingleConnectionClient();
        (long fd, _) = await OpenAsync(
            api,
            single,
            new PCloudQuery().Add("flags", PCloudConstants.OpenWrite).Add("fileid", _state.SessionFileId),
            PCloudErrorContext.Session,
            cancellationToken).ConfigureAwait(false);

        var body = new UploadBodyContent(content, length, new ProgressThrottle(progress, api.Clock));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var watch = new RequestWatch(api.RequestTimeout, api.Clock, cancellationToken);
        body.Attach(watch);
        var request = new HttpRequestMessage(HttpMethod.Put, api.MethodUri("file_pwrite", new PCloudQuery().Add("fd", fd).Add("offset", offset)))
        {
            Content = body,
        };

        JsonElement answer = await api.SendAsync(single, request, "file_pwrite", SessionItem, PCloudErrorContext.Session, watch, body, cancellationToken).ConfigureAwait(false);
        long written = PCloudJson.GetInt64(answer, "bytes") ?? -1;
        await CloseAsync(api, single, fd, _state.SessionFileId, cancellationToken).ConfigureAwait(false);
        if (written != length)
        {
            throw new StorageException(
                StorageErrorKind.Transient,
                string.Create(CultureInfo.InvariantCulture, $"The service stored {written} of {length} bytes of the part."))
            {
                ItemId = SessionItem,
            };
        }

        Interlocked.Exchange(ref _committed, offset + length);
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Guard guard = Enter();
        PCloudEntry file = await PCloudStorageProvider.StatAsync(_connection.Api, _state.SessionFileId, cancellationToken, PCloudErrorContext.Session).ConfigureAwait(false);
        long size = Math.Min(file.Size ?? 0, _state.TotalLength);
        Interlocked.Exchange(ref _committed, size);
        return size;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Guard guard = Enter();
        PCloudApi api = _connection.Api;
        PCloudEntry file = await PCloudStorageProvider.StatAsync(api, _state.SessionFileId, cancellationToken, PCloudErrorContext.Session).ConfigureAwait(false);
        if (file.Size != _state.TotalLength || CommittedBytes != _state.TotalLength)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"The session holds {file.Size} of {_state.TotalLength} bytes; every part has to be sent before the upload is completed."));
        }

        PCloudEntry result;
        try
        {
            result = await CopyToTargetAsync(api, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (!exception.IsTransient && exception.Kind != StorageErrorKind.SessionExpired)
        {
            // The rule of the target refused the content: the session is over.
            Interlocked.Exchange(ref _finished, 1);
            await RemoveSessionFileAsync().ConfigureAwait(false);
            throw;
        }

        Interlocked.Exchange(ref _finished, 1);
        await RemoveSessionFileAsync().ConfigureAwait(false);
        return await PCloudStorageProvider.VerifyAsync(api, result, _state.ExpectedHash, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await PCloudStorageProvider.PurgeAsync(_connection.Api, isFolder: false, _state.SessionFileId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Opens a file descriptor on the given single-connection client.</summary>
    internal static async Task<(long Fd, long FileId)> OpenAsync(PCloudApi api, HttpClient single, PCloudQuery query, PCloudErrorContext context, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, api.MethodUri("file_open", query)) { Content = new ByteArrayContent([]) };
        JsonElement answer = await api.SendAsync(single, request, "file_open", null, context, null, null, cancellationToken).ConfigureAwait(false);
        if (PCloudJson.GetInt64(answer, "fd") is not { } fd || PCloudJson.GetInt64(answer, "fileid") is not { } fileId)
        {
            throw new StorageException(StorageErrorKind.Transient, "pCloud file_open: the answer has no file descriptor.") { ProviderCode = "invalid.response" };
        }

        return (fd, fileId);
    }

    /// <summary>Closes a file descriptor on the client that opened it.</summary>
    internal static async Task CloseAsync(PCloudApi api, HttpClient single, long fd, long fileId, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, api.MethodUri("file_close", new PCloudQuery().Add("fd", fd))) { Content = new ByteArrayContent([]) };
        await api.SendAsync(single, request, "file_close", PCloudIds.File(fileId), PCloudErrorContext.Session, null, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PCloudEntry> CopyToTargetAsync(PCloudApi api, CancellationToken cancellationToken)
    {
        string name = _state.Name;
        for (int attempt = 0; ; attempt++)
        {
            var query = new PCloudQuery()
                .Add("fileid", _state.SessionFileId)
                .Add("tofolderid", _state.ParentId)
                .Add("toname", name);
            if (_state.Conflict != ConflictPolicy.Replace)
            {
                query.Flag("noover");
            }

            if (_state.ModifiedUtc is { } modified)
            {
                query.Add("mtime", PCloudJson.ToUnix(modified));
                if (_state.CreatedUtc is { } created)
                {
                    query.Add("ctime", PCloudJson.ToUnix(created));
                }
            }

            try
            {
                JsonElement answer = await api.CallAsync(
                    "copyfile",
                    query,
                    cancellationToken,
                    PCloudIds.Folder(_state.ParentId),
                    _state.Conflict == ConflictPolicy.Replace ? PCloudErrorContext.Replace : PCloudErrorContext.Item).ConfigureAwait(false);
                return PCloudStorageProvider.ReadMetadata(answer, "copyfile", withContents: false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound
                && exception.ItemId == PCloudIds.Folder(_state.ParentId)
                && exception.ProviderCode == "2009")
            {
                // The hidden file is gone (another client aborted the session).
                throw StorageException.SessionExpired(exception);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists
                && _state.Conflict == ConflictPolicy.Rename && attempt < PCloudConstants.MaxRenameAttempts)
            {
                PCloudEntry target = await PCloudStorageProvider.ListFolderAsync(api, _state.ParentId, foldersOnly: false, withContents: true, cancellationToken).ConfigureAwait(false);
                name = PCloudStorageProvider.FreeName(_state.Name, target);
            }
        }
    }

    private async Task RemoveSessionFileAsync()
    {
        try
        {
            await PCloudStorageProvider.PurgeAsync(_connection.Api, isFolder: false, _state.SessionFileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            PCloudLog.SessionCleanupFailed(_provider.Logger, exception.Kind, exception);
        }
    }

    private Guard Enter()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session was completed or aborted.");
        }

        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            throw new InvalidOperationException("The parts of this upload session are sent one at a time.");
        }

        return new Guard(this);
    }

    private readonly struct Guard(PCloudUploadSession session) : IDisposable
    {
        public void Dispose() => Interlocked.Exchange(ref session._busy, 0);
    }
}

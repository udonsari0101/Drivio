using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// An upload session of the service (<c>files/upload_session/start</c>, <c>append_v2</c>, <c>finish</c>):
/// parts are appended in order, the file appears when the session is finished, and an unfinished session is
/// kept by the service for seven days, so that it can be resumed from another process through its token.
/// </summary>
/// <remarks>
/// <para>
/// The service has no request that tells how many bytes a session holds; appending nothing at the locally
/// known offset does the same: it succeeds when the offset is right and otherwise answers
/// <c>incorrect_offset</c> with the correct one (<see cref="QueryCommittedAsync"/>).
/// </para>
/// <para>
/// The service has no request that discards a session either: <see cref="AbortAsync"/> forgets it, nothing
/// becomes visible, and the service drops it when it expires.
/// </para>
/// </remarks>
internal sealed class DropboxUploadSession : IUploadSession
{
    private const int TokenVersion = 1;

    private readonly DropboxStorageProvider _provider;
    private readonly DropboxCommit _commit;
    private readonly string _sessionId;
    private readonly long? _total;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _committed;
    private bool _closed;
    private int _finished;
    private long _expiresTicks;

    private DropboxUploadSession(DropboxStorageProvider provider, DropboxCommit commit, string sessionId, long? total, long committed, bool closed, DateTimeOffset? expires)
    {
        _provider = provider;
        _commit = commit;
        _sessionId = sessionId;
        _total = total;
        _committed = committed;
        _closed = closed;
        _expiresTicks = expires?.UtcTicks ?? 0;
    }

    /// <inheritdoc />
    public string? ResumeToken => Encoding.UTF8.GetString(DropboxJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteNumber("v", TokenVersion);
        writer.WriteString("session", _sessionId);
        if (_total is { } total)
        {
            writer.WriteNumber("total", total);
        }

        writer.WriteNumber("committed", Interlocked.Read(ref _committed));
        writer.WriteString("path", _commit.Path);
        writer.WriteString("mode", _commit.Mode.ToString());
        if (_commit.Rev is { } rev)
        {
            writer.WriteString("rev", rev);
        }

        writer.WriteBoolean("autorename", _commit.Autorename);
        if (_commit.ClientModified is { } modified)
        {
            writer.WriteNumber("modified", modified.ToUnixTimeSeconds());
        }

        if (_commit.ExpectedHash is { } hash)
        {
            writer.WriteString("hash", hash);
        }

        writer.WriteEndObject();
    }));

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => Interlocked.Read(ref _expiresTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>Opens a session on the service.</summary>
    public static async Task<DropboxUploadSession> StartAsync(DropboxStorageProvider provider, DropboxCommit commit, long? total, CancellationToken cancellationToken)
    {
        DropboxLog.SessionStarted(provider.Logger, commit.Path, total);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("close", false);
            writer.WriteEndObject();
        });

        (JsonElement result, _) = await provider.Api.UploadAsync(
            "files/upload_session/start", args, null, 0, null, computeHash: false, "Starting an upload session", commit.Item, cancellationToken).ConfigureAwait(false);
        string sessionId = DropboxJson.String(result, "session_id")
            ?? throw new StorageException(StorageErrorKind.Transient, "Starting an upload session: the service answered without a session.");
        return new DropboxUploadSession(provider, commit, sessionId, total, 0, false, provider.Clock.GetUtcNow() + DropboxConstants.UploadSessionLifetime);
    }

    /// <summary>Re-attaches to a session through its token; <c>null</c> when the token is not usable or the session is gone.</summary>
    public static async Task<IUploadSession?> ResumeAsync(DropboxStorageProvider provider, string token, CancellationToken cancellationToken)
    {
        if (Parse(provider, token) is not { } session)
        {
            return null;
        }

        try
        {
            await session.QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            return null;
        }

        return session;
    }

    /// <summary>
    /// Uploads a whole stream through a session the provider drives itself: for a length one request cannot
    /// carry, or an unknown length (read one chunk at a time).
    /// </summary>
    public static async Task<StorageItem> UploadAllAsync(
        DropboxStorageProvider provider,
        DropboxCommit commit,
        Stream content,
        long? length,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        DropboxUploadSession session = await StartAsync(provider, commit, length, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            DropboxTuning tuning = provider.Tuning;
            if (length is { } total)
            {
                long partSize = Math.Min(tuning.MaxRequestBody, Math.Max(1, tuning.PreferredPartSize));
                foreach (UploadPart part in UploadPlan.Create(total, partSize))
                {
                    long before = part.Offset;
                    var partProgress = progress is null ? null : new OffsetProgress(progress, before);
                    await session.WritePartAsync(part.Offset, content, part.Length, part.IsLast, partProgress, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                int chunkSize = (int)Math.Min(tuning.StreamChunkSize, tuning.MaxRequestBody);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    while (true)
                    {
                        int filled = 0;
                        while (filled < chunkSize)
                        {
                            int read = await content.ReadAsync(buffer.AsMemory(filled, chunkSize - filled), cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            filled += read;
                        }

                        bool last = filled < chunkSize;
                        long offset = session.CommittedBytes;
                        using var chunk = new MemoryStream(buffer, 0, filled, writable: false);
                        var partProgress = progress is null ? null : new OffsetProgress(progress, offset);
                        await session.WritePartAsync(offset, chunk, filled, last, partProgress, cancellationToken).ConfigureAwait(false);
                        if (last)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            return await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ThrowIfFinished();
        cancellationToken.ThrowIfCancellationRequested();
        if (length > _provider.Tuning.MaxRequestBody)
        {
            throw StorageException.TooLarge(length, _provider.Tuning.MaxRequestBody);
        }

        if (_total is { } total && offset + length > total)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The part reaches beyond the announced length of the file.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long committed = Interlocked.Read(ref _committed);
            if (offset != committed)
            {
                throw new StorageException(StorageErrorKind.Conflict, string.Create(CultureInfo.InvariantCulture, $"The session holds {committed} bytes; a part at {offset} cannot follow."))
                {
                    ItemId = _commit.Item,
                };
            }

            if (_closed)
            {
                throw new StorageException(StorageErrorKind.Conflict, "The session already received its last part.") { ItemId = _commit.Item };
            }

            byte[] args = AppendArgs(offset, isLast);
            try
            {
                await _provider.Api.UploadAsync(
                    "files/upload_session/append_v2", args, content, length, progress, computeHash: false, "Uploading a part", _commit.Item, cancellationToken).ConfigureAwait(false);
            }
            catch (DropboxApiException exception) when (exception.Error.FindPayload("incorrect_offset") is { } payload)
            {
                // The service holds another amount (a part whose answer was lost); the caller asks and resends.
                if (DropboxJson.Int64(payload, "correct_offset") is { } correct)
                {
                    Interlocked.Exchange(ref _committed, correct);
                }

                throw;
            }

            Interlocked.Exchange(ref _committed, offset + length);
            _closed = isLast;
            Interlocked.Exchange(ref _expiresTicks, (_provider.Clock.GetUtcNow() + DropboxConstants.UploadSessionLifetime).UtcTicks);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_closed)
            {
                return Interlocked.Read(ref _committed);
            }

            long known = Interlocked.Read(ref _committed);
            try
            {
                // Appending nothing at the known offset: accepted when it is right, otherwise corrected by the service.
                await _provider.Api.UploadAsync(
                    "files/upload_session/append_v2", AppendArgs(known, close: false), null, 0, null, computeHash: false, "Asking for the size of an upload session", _commit.Item, cancellationToken).ConfigureAwait(false);
            }
            catch (DropboxApiException exception) when (exception.Error.FindPayload("incorrect_offset") is { } payload
                && DropboxJson.Int64(payload, "correct_offset") is { } correct)
            {
                Interlocked.Exchange(ref _committed, correct);
            }
            catch (DropboxApiException exception) when (exception.Error.Has("closed"))
            {
                // The last part arrived (its answer was lost): the session holds the whole file.
                _closed = true;
                if (_total is { } total)
                {
                    Interlocked.Exchange(ref _committed, total);
                }
            }

            Interlocked.Exchange(ref _expiresTicks, (_provider.Clock.GetUtcNow() + DropboxConstants.UploadSessionLifetime).UtcTicks);
            return Interlocked.Read(ref _committed);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long committed = Interlocked.Read(ref _committed);
            if (_total is { } total && committed != total)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The session holds {committed} of {total} bytes; send the remaining parts first."));
            }

            byte[] args = DropboxJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartObject("cursor");
                writer.WriteString("session_id", _sessionId);
                writer.WriteNumber("offset", committed);
                writer.WriteEndObject();
                writer.WriteStartObject("commit");
                _commit.WriteMembers(writer);
                writer.WriteEndObject();
                if (_commit.ExpectedHash is { } hash)
                {
                    writer.WriteString("content_hash", hash);
                }

                writer.WriteEndObject();
            });

            JsonElement result;
            try
            {
                (result, _) = await _provider.Api.UploadAsync(
                    "files/upload_session/finish", args, null, 0, null, computeHash: false, "Finishing an upload session", _commit.Item, cancellationToken).ConfigureAwait(false);
            }
            catch (DropboxApiException exception)
            {
                StorageException mapped = _commit.MapWriteFailure(exception);
                if (!mapped.IsTransient && mapped.Kind != StorageErrorKind.Conflict)
                {
                    Interlocked.Exchange(ref _finished, 1);
                }

                throw mapped;
            }

            Interlocked.Exchange(ref _finished, 1);
            StorageItem item = DropboxItems.ReadItem(result, "Finishing an upload session");
            _provider.Observe(item);
            return item;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task AbortAsync(CancellationToken cancellationToken)
    {
        // Nothing was committed; the service drops the unfinished session when it expires.
        Interlocked.Exchange(ref _finished, 1);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // The service keeps the session for a resume; only local resources go.
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private void ThrowIfFinished()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session is finished.");
        }
    }

    private byte[] AppendArgs(long offset, bool close) => DropboxJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("cursor");
        writer.WriteString("session_id", _sessionId);
        writer.WriteNumber("offset", offset);
        writer.WriteEndObject();
        writer.WriteBoolean("close", close);
        writer.WriteEndObject();
    });

    private static DropboxUploadSession? Parse(DropboxStorageProvider provider, string token)
    {
        try
        {
            JsonElement root = DropboxJson.Parse(Encoding.UTF8.GetBytes(token));
            if (DropboxJson.Int64(root, "v") != TokenVersion
                || DropboxJson.String(root, "session") is not { Length: > 0 } session
                || DropboxJson.String(root, "path") is not { Length: > 1 } path || path[0] != '/'
                || !Enum.TryParse(DropboxJson.String(root, "mode"), ignoreCase: false, out DropboxWriteMode mode)
                || DropboxJson.Int64(root, "committed") is not { } committed || committed < 0)
            {
                return null;
            }

            string? rev = DropboxJson.String(root, "rev");
            if (mode == DropboxWriteMode.Update && !DropboxCommit.IsRevision(rev))
            {
                return null;
            }

            long? total = DropboxJson.Int64(root, "total");
            DateTimeOffset? modified = DropboxJson.Int64(root, "modified") is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
            var commit = new DropboxCommit(path, mode, rev, DropboxJson.Boolean(root, "autorename"), modified, DropboxJson.String(root, "hash"));
            return new DropboxUploadSession(provider, commit, session, total, committed, closed: false, expires: null);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Reports the progress of one part as progress of the whole file.</summary>
    private sealed class OffsetProgress(IProgress<long> inner, long offset) : IProgress<long>
    {
        public void Report(long value) => inner.Report(offset + value);
    }
}

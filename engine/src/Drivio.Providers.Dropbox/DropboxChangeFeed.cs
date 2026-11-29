using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The change feed of a drive: a recursive listing cursor of the drive's root, with deleted entries
/// (<c>files/list_folder/get_latest_cursor</c>, <c>files/list_folder/continue</c>), and the long poll of the
/// change notification host (<c>files/list_folder/longpoll</c>).
/// </summary>
/// <remarks>
/// Deletions are reported by lower-case path, which is the provider's handle. A moved folder appears as the
/// deletion of its old path and the new entries below its new path. The long poll asks the service for at
/// least 30 seconds; a shorter wait of the caller ends the request locally. A <c>backoff</c> the service
/// asks for is honoured before the next long poll.
/// </remarks>
internal sealed class DropboxChangeFeed : IChangeFeed
{
    private readonly DropboxStorageProvider _provider;
    private long _notBeforeTimestamp;

    public DropboxChangeFeed(DropboxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", string.Empty);
            writer.WriteBoolean("recursive", true);
            writer.WriteBoolean("include_deleted", true);
            writer.WriteBoolean("include_mounted_folders", true);
            writer.WriteBoolean("include_non_downloadable_files", true);
            writer.WriteEndObject();
        });

        JsonElement result = await _provider.Api.CallAsync("files/list_folder/get_latest_cursor", args, "Reading the change cursor", null, cancellationToken).ConfigureAwait(false);
        return DropboxJson.String(result, "cursor")
            ?? throw new StorageException(StorageErrorKind.Transient, "Reading the change cursor: the service answered without a cursor.");
    }

    /// <inheritdoc />
    public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement result;
        try
        {
            result = await _provider.Api.CallAsync("files/list_folder/continue", DropboxJson.Object("cursor", cursor), "Reading changes", null, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("reset") || exception.Error.Status == 400)
        {
            // The cursor expired (or is not a cursor of this account): start again from now.
            string fresh = await GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false);
            return new ChangeBatch([], fresh, HasMore: false, ResetRequired: true);
        }

        var changes = new List<Change>();
        foreach (JsonElement entry in DropboxJson.Array(result, "entries"))
        {
            if (DropboxItems.ReadEntry(entry) is not { } read)
            {
                continue;
            }

            ItemId id = DropboxPaths.FromApi(read.PathLower);
            if (read.Item is { } item)
            {
                _provider.Observe(item);
                changes.Add(new Change(ChangeKind.Upserted, id, item));
            }
            else
            {
                _provider.ForgetFolders(read.PathLower);
                changes.Add(new Change(ChangeKind.Deleted, id, null));
            }
        }

        string next = DropboxJson.String(result, "cursor") ?? cursor;
        return new ChangeBatch(changes, next, DropboxJson.Boolean(result, "has_more"));
    }

    /// <inheritdoc />
    public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero)
        {
            return false;
        }

        TimeProvider clock = _provider.Clock;
        long started = clock.GetTimestamp();

        // A backoff the service asked for comes first.
        long notBefore = Interlocked.Read(ref _notBeforeTimestamp);
        if (notBefore > started)
        {
            TimeSpan pause = TimeSpan.FromSeconds((notBefore - started) / (double)clock.TimestampFrequency);
            if (pause >= timeout)
            {
                await Task.Delay(timeout, clock, cancellationToken).ConfigureAwait(false);
                return false;
            }

            await Task.Delay(pause, clock, cancellationToken).ConfigureAwait(false);
        }

        TimeSpan left = timeout - clock.GetElapsedTime(started);
        if (left <= TimeSpan.Zero)
        {
            return false;
        }

        long seconds = (long)Math.Clamp(Math.Ceiling(left.TotalSeconds), DropboxConstants.LongpollMinimum.TotalSeconds, DropboxConstants.LongpollMaximum.TotalSeconds);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("cursor", cursor);
            writer.WriteNumber("timeout", seconds);
            writer.WriteEndObject();
        });

        using var limit = new CancellationTokenSource(left, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        JsonElement result;
        try
        {
            result = await _provider.Api.LongpollAsync(args, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limit.IsCancellationRequested)
        {
            return false;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Timeout && !cancellationToken.IsCancellationRequested && limit.IsCancellationRequested)
        {
            return false;
        }
        catch (DropboxApiException exception) when (exception.Error.Has("reset") || exception.Error.Status == 400)
        {
            // The cursor is no longer valid: the next GetChangesAsync reports the reset.
            return true;
        }

        if (DropboxJson.Int64(result, "backoff") is long backoff && backoff > 0)
        {
            DropboxLog.LongpollBackoff(_provider.Logger, backoff);
            Interlocked.Exchange(ref _notBeforeTimestamp, clock.GetTimestamp() + (backoff * clock.TimestampFrequency));
        }

        return DropboxJson.Boolean(result, "changes");
    }
}

using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>
/// The account's change feed through <c>diff</c>: the cursor is the service's <c>diffid</c>. <c>last=0</c>
/// gives the current position; <c>diffid</c> with <c>block</c> holds the request until something happens
/// (the service answers after about a minute at the latest). A <c>reset</c> event tells the client to drop
/// its state.
/// </summary>
internal sealed class PCloudChangeFeed : IChangeFeed
{
    private readonly PCloudStorageProvider _provider;

    public PCloudChangeFeed(PCloudStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement answer = await api.CallAsync("diff", new PCloudQuery().Add("last", 0), cancellationToken).ConfigureAwait(false);
        return ReadDiffId(answer);
    }

    /// <inheritdoc />
    public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParseCursor(cursor, out long diffId))
        {
            return await ResetAsync(api, cancellationToken).ConfigureAwait(false);
        }

        JsonElement answer = await api.CallAsync(
            "diff",
            new PCloudQuery().Add("diffid", diffId).Add("limit", PCloudConstants.DiffLimit),
            cancellationToken).ConfigureAwait(false);
        var changes = new List<Change>();
        int count = 0;
        if (PCloudJson.Get(answer, "entries") is { ValueKind: JsonValueKind.Array } entries)
        {
            foreach (JsonElement entry in entries.EnumerateArray())
            {
                count++;
                string? kind = PCloudJson.GetString(entry, "event");
                if (string.Equals(kind, "reset", StringComparison.Ordinal))
                {
                    return await ResetAsync(api, cancellationToken).ConfigureAwait(false);
                }

                AddChange(changes, kind, entry);
            }
        }

        string next = ReadDiffId(answer, fallback: diffId);
        return new ChangeBatch(changes, next, HasMore: count >= PCloudConstants.DiffLimit);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParseCursor(cursor, out long diffId))
        {
            // An unusable cursor: the next GetChangesAsync reports the reset at once.
            return true;
        }

        TimeProvider clock = api.Clock;
        long started = clock.GetTimestamp();
        TimeSpan longest = api.RequestTimeout > PCloudConstants.LongPollMargin * 2
            ? api.RequestTimeout - PCloudConstants.LongPollMargin
            : api.RequestTimeout;
        while (true)
        {
            TimeSpan remaining = timeout - clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            TimeSpan wait = remaining < longest ? remaining : longest;
            using var limit = new CancellationTokenSource(wait, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            JsonElement answer;
            try
            {
                answer = await api.CallAsync(
                    "diff",
                    new PCloudQuery().Add("diffid", diffId).Add("block", 1).Add("limit", 1),
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // The wait ran out without a change.
                continue;
            }

            if (PCloudJson.Get(answer, "entries") is { ValueKind: JsonValueKind.Array } entries && entries.GetArrayLength() > 0)
            {
                return true;
            }
        }
    }

    private async Task<ChangeBatch> ResetAsync(PCloudApi api, CancellationToken cancellationToken)
    {
        PCloudLog.FeedReset(_provider.Logger);
        JsonElement answer = await api.CallAsync("diff", new PCloudQuery().Add("last", 0), cancellationToken).ConfigureAwait(false);
        return new ChangeBatch([], ReadDiffId(answer), HasMore: false, ResetRequired: true);
    }

    private static void AddChange(List<Change> changes, string? kind, JsonElement entry)
    {
        if (PCloudJson.Get(entry, "metadata") is not { } metadata || PCloudEntry.Parse(metadata) is not { } item)
        {
            // Share requests and account events carry no item: they change nothing in the tree.
            return;
        }

        if (!item.IsFolder && PCloudConstants.IsSessionFile(item.Name))
        {
            return;
        }

        switch (kind)
        {
            case "createfolder" or "modifyfolder" or "createfile" or "modifyfile":
                if (item.DeletedFileId is { } replaced && replaced != item.Id)
                {
                    // One file atomically replaced another.
                    changes.Add(new Change(ChangeKind.Deleted, PCloudIds.File(replaced), null));
                }

                changes.Add(new Change(ChangeKind.Upserted, item.ItemId, item.IsDeleted ? null : item.ToItem()));
                break;

            case "deletefolder" or "deletefile":
                changes.Add(new Change(ChangeKind.Deleted, item.ItemId, null));
                break;

            default:
                // "Clients should ignore event types they don't recognize."
                break;
        }
    }

    private static bool TryParseCursor(string cursor, out long diffId) =>
        long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out diffId) && diffId >= 0;

    private static string ReadDiffId(JsonElement answer, long? fallback = null)
    {
        long? diffId = PCloudJson.GetInt64(answer, "diffid") ?? fallback;
        return diffId is { } value
            ? value.ToString(CultureInfo.InvariantCulture)
            : throw new StorageException(StorageErrorKind.Transient, "pCloud diff: the answer has no diffid.") { ProviderCode = "invalid.response" };
    }
}

using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

/// <summary>
/// The change feed over the account's action-packet stream (<c>sc</c>). The cursor is the service's
/// position in the stream (<c>sn</c>). Asked from a position, the stream answers with the packets after it
/// and the next position, or - when nothing is pending - with the address of a server-held wait, which
/// answers as soon as something happens (the long poll). A position the stream no longer serves
/// (<c>ETOOMANY</c>) makes the provider fetch the whole tree again and the feed report a reset.
/// </summary>
/// <remarks>
/// The provider's copy of the tree follows the same stream: a batch read from the copy's own position is
/// applied to it as well; a caller behind the copy is answered from the stream after the copy was brought
/// up to date, so that every reported item carries its current state. Changes outside the cloud drive (the
/// rubbish bin, incoming shares) are reported as deletions of the items concerned.
/// </remarks>
internal sealed class MegaChangeFeed : IChangeFeed
{
    private readonly MegaStorageProvider _provider;

    public MegaChangeFeed(MegaStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        await _provider.SyncTreeAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection.Tree.Sequence;
    }

    /// <inheritdoc />
    public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        MegaTree tree = connection.Tree;
        if (cursor.Length == 0)
        {
            return await ResetAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        await connection.SyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<string>? touched;
        string next;
        try
        {
            bool own = string.Equals(cursor, tree.Sequence, StringComparison.Ordinal);
            if (!own)
            {
                await _provider.SyncTreeLockedAsync(connection, cancellationToken).ConfigureAwait(false);
                own = string.Equals(cursor, tree.Sequence, StringComparison.Ordinal);
            }

            (touched, next) = await connection.Api.PollChangesAsync(
                cursor,
                answer =>
                {
                    string after = MegaJson.GetString(answer, "sn") ?? cursor;
                    if (MegaJson.Get(answer, "a") is not { } packets)
                    {
                        if (MegaJson.GetString(answer, "w") is { Length: > 0 } wait && Uri.TryCreate(wait, UriKind.Absolute, out Uri? address))
                        {
                            connection.SetWaitAddress(cursor, address);
                        }

                        return ((List<string>?)null, cursor);
                    }

                    List<string> handles = own ? tree.Apply(packets, cursor, after) ?? tree.Touched(packets) : tree.Touched(packets);
                    return (handles, after);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            connection.SyncGate.Release();
            return await ResetAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            connection.SyncGate.Release();
            throw;
        }

        connection.SyncGate.Release();
        if (touched is null)
        {
            return new ChangeBatch([], cursor, HasMore: false);
        }

        return new ChangeBatch(ToChanges(tree, touched), next, HasMore: true);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (cursor.Length == 0 || timeout <= TimeSpan.Zero)
        {
            return true;
        }

        Uri? address = connection.GetWaitAddress(cursor);
        if (address is null)
        {
            bool pending;
            try
            {
                pending = await connection.Api.PollChangesAsync(
                    cursor,
                    answer =>
                    {
                        if (MegaJson.Get(answer, "a") is not null)
                        {
                            return true;
                        }

                        if (MegaJson.GetString(answer, "w") is { Length: > 0 } wait && Uri.TryCreate(wait, UriKind.Absolute, out Uri? named))
                        {
                            connection.SetWaitAddress(cursor, named);
                        }

                        return false;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
            {
                // The position is no longer served: the next GetChangesAsync reports the reset at once.
                return true;
            }

            if (pending)
            {
                return true;
            }

            address = connection.GetWaitAddress(cursor);
            if (address is null)
            {
                return true;
            }
        }

        TimeSpan wait = timeout < MegaConstants.MaxWaitRequest ? timeout : MegaConstants.MaxWaitRequest;
        // A wait address serves one wait: the next one asks the stream for a new address.
        connection.SetWaitAddress(cursor, null);
        return await connection.Api.WaitAsync(address, wait, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChangeBatch> ResetAsync(MegaConnection connection, CancellationToken cancellationToken)
    {
        await connection.SyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _provider.ReloadTreeAsync(connection, cancellationToken).ConfigureAwait(false);
            return new ChangeBatch([], connection.Tree.Sequence, HasMore: false, ResetRequired: true);
        }
        finally
        {
            connection.SyncGate.Release();
        }
    }

    /// <summary>One change per touched handle, in the order of each handle's last appearance, with the current state.</summary>
    private static List<Change> ToChanges(MegaTree tree, List<string> touched)
    {
        var last = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < touched.Count; index++)
        {
            last[touched[index]] = index;
        }

        var changes = new List<Change>(last.Count);
        foreach ((string handle, _) in last.OrderBy(pair => pair.Value))
        {
            if (string.Equals(handle, tree.RootHandle, StringComparison.Ordinal))
            {
                continue;
            }

            StorageItem? item = tree.TryGetItem(handle);
            changes.Add(item is null ? new Change(ChangeKind.Deleted, new ItemId(handle), null) : new Change(ChangeKind.Upserted, item.Id, item));
        }

        return changes;
    }
}

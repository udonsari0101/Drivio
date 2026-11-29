namespace Drivio.Core.Storage;

/// <summary>
/// One chunked, multi-part or resumable upload in progress. Obtained from
/// <see cref="IStorageProvider.BeginUploadAsync"/> or <see cref="IStorageProvider.ResumeUploadAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// Life cycle: any number of <see cref="WritePartAsync"/> calls, then exactly one <see cref="CompleteAsync"/>
/// or <see cref="AbortAsync"/>. Disposing a session that was neither completed nor aborted releases local
/// resources only; the server-side session stays alive so that it can be resumed through
/// <see cref="ResumeToken"/> (or expires on the service). Call <see cref="AbortAsync"/> to discard it for good.
/// </para>
/// <para>
/// Threading: without <see cref="ProviderCapabilities.ParallelParts"/> the caller sends parts one at a time
/// in ascending offset order. With it, up to <see cref="ProviderLimits.MaxParallelParts"/> calls of
/// <see cref="WritePartAsync"/> may run concurrently. <see cref="CompleteAsync"/>, <see cref="AbortAsync"/>
/// and <see cref="QueryCommittedAsync"/> are never called while a part is in flight.
/// </para>
/// <para>
/// Failures are <see cref="StorageException"/>s. <see cref="StorageErrorKind.SessionExpired"/> means the
/// server forgot the session: the caller starts a new one from byte 0. A transient failure of one part
/// leaves the session usable; the caller asks <see cref="QueryCommittedAsync"/> and sends that part again.
/// </para>
/// </remarks>
public interface IUploadSession : IAsyncDisposable
{
    /// <summary>
    /// A token that re-attaches to this session after a process restart, or <c>null</c> when the session
    /// cannot outlive this object (no <see cref="ProviderCapabilities.PersistentUploadSession"/>). The token
    /// may embed a pre-authorised upload address: it is stored like a secret and never logged.
    /// </summary>
    /// <remarks>
    /// The token may change after every <see cref="WritePartAsync"/> (a provider may carry state in it, such
    /// as a running checksum, so that a resumed session can still verify the whole content). A caller that
    /// persists the token reads it again after each part and stores the latest value.
    /// </remarks>
    string? ResumeToken { get; }

    /// <summary>
    /// The part size this session requires for every part except the last, in bytes, when the service
    /// dictates one; <c>null</c> when the caller may choose within <see cref="ProviderLimits"/>.
    /// </summary>
    long? PartSize { get; }

    /// <summary>
    /// Number of bytes from the start of the file that are durably stored on the service, as last known
    /// locally. For parallel-part sessions this is the length of the contiguous prefix. Updated by
    /// <see cref="WritePartAsync"/> and <see cref="QueryCommittedAsync"/>.
    /// </summary>
    long CommittedBytes { get; }

    /// <summary>When the service will discard the session if it stays idle (UTC); <c>null</c> when unknown.</summary>
    DateTimeOffset? ExpiresUtc { get; }

    /// <summary>
    /// Sends one part.
    /// </summary>
    /// <param name="offset">
    /// Position of the part in the file. Sequential sessions require <c>offset == CommittedBytes</c>;
    /// parallel-part sessions accept any offset that is a multiple of the part size.
    /// </param>
    /// <param name="content">
    /// The bytes of the part. Exactly <paramref name="length"/> bytes are read, starting at the stream's
    /// current position. The stream is not disposed. It need not be seekable, but when it is the provider may
    /// rewind it to retry internally.
    /// </param>
    /// <param name="length">Size of the part in bytes; greater than zero unless the whole file is empty.</param>
    /// <param name="isLast">
    /// <c>true</c> for the part that ends the file. Every other part must respect
    /// <see cref="ProviderLimits.MinPartSize"/>, <see cref="ProviderLimits.PartAlignment"/> and <see cref="PartSize"/>.
    /// Services that finish the upload on the final range still need <see cref="CompleteAsync"/> afterwards.
    /// </param>
    /// <param name="progress">Receives the cumulative number of bytes of this part that were sent; may be <c>null</c>. Called on arbitrary threads.</param>
    /// <param name="cancellationToken">Cancels the transfer of this part; the session stays usable.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.SessionExpired"/>, <see cref="StorageErrorKind.QuotaExceeded"/>,
    /// <see cref="StorageErrorKind.TooLarge"/>, <see cref="StorageErrorKind.Conflict"/> (offset not accepted),
    /// or any connection-level kind. On services that create the object with the final range, the call with
    /// <paramref name="isLast"/> true may also fail as <see cref="CompleteAsync"/> does:
    /// <see cref="StorageErrorKind.AlreadyExists"/> or <see cref="StorageErrorKind.Conflict"/> (conflict rule or
    /// version precondition) and <see cref="StorageErrorKind.Integrity"/> (checksum rejected).
    /// </exception>
    Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the service how many contiguous bytes it has, updates <see cref="CommittedBytes"/> and returns it.
    /// Used after a failed part and after resuming. Sessions that cannot ask return the locally known value.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.SessionExpired"/> or a connection-level kind.</exception>
    Task<long> QueryCommittedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Finishes the upload and returns the item as the store now reports it. May only be called after all
    /// parts were sent. After it returned or threw a non-transient failure the session is finished.
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AlreadyExists"/> or <see cref="StorageErrorKind.Conflict"/> when the
    /// target's conflict rule or version precondition fails at commit time, <see cref="StorageErrorKind.Integrity"/>
    /// when the service rejects the assembled content, <see cref="StorageErrorKind.SessionExpired"/>, or a
    /// connection-level kind (the call may then be repeated).
    /// </exception>
    Task<StorageItem> CompleteAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Discards the session and everything uploaded so far, best effort. Never throws for a session that is
    /// already gone. After it returns the session is finished.
    /// </summary>
    /// <remarks>
    /// On some services the abort is local only: they offer no request that drops uploaded parts without
    /// touching the target, and expire them on their own (for example after a week). A later
    /// <see cref="IStorageProvider.ResumeUploadAsync"/> with the token of an aborted session may then still
    /// re-attach within that time; a caller that aborted forgets the token.
    /// </remarks>
    Task AbortAsync(CancellationToken cancellationToken);
}

/// <summary>One part of a chunked upload, as laid out by <see cref="UploadPlan"/>.</summary>
/// <param name="Index">Zero-based position of the part in the file.</param>
/// <param name="Offset">First byte of the part.</param>
/// <param name="Length">Number of bytes in the part; zero only for the single part of an empty file.</param>
/// <param name="IsLast"><c>true</c> for the part that ends the file.</param>
public readonly record struct UploadPart(int Index, long Offset, long Length, bool IsLast);

/// <summary>
/// Splits a file of known length into the parts of an upload session. Pure; the result only depends on the
/// arguments, so a part can be planned again for a retry or after a restart.
/// </summary>
public static class UploadPlan
{
    /// <summary>
    /// Splits <paramref name="totalLength"/> bytes into consecutive parts of <paramref name="partSize"/> bytes;
    /// the last part takes the remainder. An empty file gives one empty part.
    /// </summary>
    /// <param name="totalLength">Size of the file in bytes; not negative.</param>
    /// <param name="partSize">Size of every part except the last, in bytes; greater than zero.</param>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range, or the file would need more than <see cref="int.MaxValue"/> parts.</exception>
    public static IReadOnlyList<UploadPart> Create(long totalLength, long partSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(totalLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partSize);

        if (totalLength == 0)
        {
            return [new UploadPart(0, 0, 0, IsLast: true)];
        }

        long count = ((totalLength - 1) / partSize) + 1;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, int.MaxValue, nameof(partSize));

        var parts = new UploadPart[count];
        long offset = 0;
        for (int index = 0; index < parts.Length; index++)
        {
            long length = Math.Min(partSize, totalLength - offset);
            parts[index] = new UploadPart(index, offset, length, IsLast: index == parts.Length - 1);
            offset += length;
        }

        return parts;
    }

    /// <summary>
    /// Chooses a part size that satisfies a provider's limits and splits the file with it.
    /// </summary>
    /// <remarks>
    /// The part size is the session's own size when it dictates one (<see cref="IUploadSession.PartSize"/>),
    /// otherwise <paramref name="wantedPartSize"/> passed through <see cref="ProviderLimits.ClampPartSize"/>.
    /// When that would need more than <see cref="ProviderLimits.MaxParts"/> parts, the size is raised to the
    /// smallest aligned size that fits (a size dictated by the session is never changed).
    /// </remarks>
    /// <param name="totalLength">Size of the file in bytes; not negative.</param>
    /// <param name="wantedPartSize">The size the caller would like, in bytes; greater than zero.</param>
    /// <param name="limits">The provider's limits.</param>
    /// <param name="sessionPartSize">The size the session requires, when it requires one.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.TooLarge"/> when the file exceeds <see cref="ProviderLimits.MaxFileSize"/>
    /// or cannot be split within <see cref="ProviderLimits.MaxParts"/> and <see cref="ProviderLimits.MaxPartSize"/>.
    /// </exception>
    public static IReadOnlyList<UploadPart> Create(long totalLength, long wantedPartSize, ProviderLimits limits, long? sessionPartSize = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfNegative(totalLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wantedPartSize);

        if (limits.MaxFileSize is { } maxFileSize && totalLength > maxFileSize)
        {
            throw StorageException.TooLarge(totalLength, maxFileSize);
        }

        long partSize = sessionPartSize is > 0 ? sessionPartSize.Value : limits.ClampPartSize(wantedPartSize);
        if (limits.MaxParts is > 0 && totalLength > 0)
        {
            long maxParts = limits.MaxParts.Value;
            if (((totalLength - 1) / partSize) + 1 > maxParts)
            {
                if (sessionPartSize is > 0)
                {
                    throw StorageException.TooLarge(totalLength, Capacity(partSize, maxParts));
                }

                long alignment = Math.Max(1, limits.PartAlignment);
                long needed = ((totalLength - 1) / maxParts) + 1;
                partSize = ((needed + alignment - 1) / alignment) * alignment;
                if (limits.MaxPartSize is { } maxPartSize && partSize > maxPartSize)
                {
                    throw StorageException.TooLarge(totalLength, Capacity(maxPartSize, maxParts));
                }
            }
        }

        return Create(totalLength, partSize);
    }

    private static long Capacity(long partSize, long parts) =>
        partSize > long.MaxValue / parts ? long.MaxValue : partSize * parts;
}

/// <summary>Whether a changed item still exists.</summary>
public enum ChangeKind
{
    /// <summary>The item was created, modified, renamed, moved or restored. <see cref="Change.Item"/> carries its current state when the feed delivers it.</summary>
    Upserted = 0,

    /// <summary>The item was deleted, trashed, or moved out of the part of the store this drive shows.</summary>
    Deleted = 1,
}

/// <summary>One entry of a change feed.</summary>
/// <param name="Kind">Whether the item still exists.</param>
/// <param name="Id">The handle of the item concerned.</param>
/// <param name="Item">
/// The item's current state for <see cref="ChangeKind.Upserted"/> when the feed includes it; <c>null</c> for
/// deletions and for feeds that only name the item (the caller then fetches it, or re-lists its parent).
/// </param>
public sealed record Change(ChangeKind Kind, ItemId Id, StorageItem? Item);

/// <summary>One batch of a change feed.</summary>
/// <param name="Changes">The changes in the order the service reported them; several entries for one item are possible and the last one wins.</param>
/// <param name="NextCursor">The cursor to continue from; never <c>null</c>. Equals the input cursor when nothing changed.</param>
/// <param name="HasMore">More changes are immediately available: call again without waiting.</param>
/// <param name="ResetRequired">
/// The input cursor was too old or invalid. The caller drops all cached metadata of the drive, re-enumerates
/// on demand and continues from <paramref name="NextCursor"/>. <paramref name="Changes"/> is empty in that case.
/// </param>
public sealed record ChangeBatch(IReadOnlyList<Change> Changes, string NextCursor, bool HasMore, bool ResetRequired = false);

/// <summary>
/// Cursor-based change feed covering everything below the provider's root. Available through
/// <see cref="IStorageProvider.Changes"/> when the provider has <see cref="ProviderCapabilities.ChangeFeed"/>.
/// </summary>
/// <remarks>
/// Cursors are opaque strings that the caller persists per drive; they stay valid across reconnects and
/// process restarts until the service expires them (<see cref="ChangeBatch.ResetRequired"/>). All members are
/// safe to call concurrently with every other provider operation; the caller runs at most one
/// <see cref="GetChangesAsync"/> / <see cref="WaitForChangesAsync"/> loop per provider instance. Failures are
/// <see cref="StorageException"/>s and never disturb the mounted drive: the caller retries later.
/// </remarks>
public interface IChangeFeed
{
    /// <summary>Returns a cursor that means "now": changes made after this call are reported from it.</summary>
    Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken);

    /// <summary>Returns the changes since <paramref name="cursor"/>. Returns promptly, with an empty batch when nothing changed.</summary>
    /// <param name="cursor">A cursor from <see cref="GetCurrentCursorAsync"/> or <see cref="ChangeBatch.NextCursor"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken);

    /// <summary>
    /// Waits until something changed after <paramref name="cursor"/> or <paramref name="timeout"/> elapsed.
    /// </summary>
    /// <returns>
    /// <c>true</c> when changes are (probably) available, <c>false</c> on time-out. With
    /// <see cref="ProviderCapabilities.ChangeLongPoll"/> the server holds the request; without it the method
    /// merely waits for <paramref name="timeout"/> and returns <c>true</c>, so that the caller polls
    /// <see cref="GetChangesAsync"/> at that pace.
    /// </returns>
    /// <param name="cursor">The cursor to watch from.</param>
    /// <param name="timeout">Longest time to wait; the provider may return earlier.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken);
}

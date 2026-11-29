using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

internal sealed partial class FtpStorageProvider
{
    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "The length must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        ConnectedState state = RequireConnected();
        ProviderInfo info = Info;
        UploadPlacement placement = await WithConnectionAsync(
            "Starting an upload",
            (lease, token) => PlaceUploadAsync(lease, state, info, target, options.Conflict, token),
            cancellationToken).ConfigureAwait(false);

        // The target is fixed now except for a new child: its conflict rule is applied again at completion.
        StoragePath intended = target.IsReplace ? placement.Target : RelativePath(target.Parent!.Value).Child(target.Name!);
        var ticket = new FtpUploadTicket
        {
            Temporary = intended.Parent.Child(TemporaryName("part")).Value,
            Target = intended.Value,
            ReplacesExisting = target.IsReplace,
            Conflict = options.Conflict,
            TotalLength = totalLength ?? -1,
            ModifiedTicks = options.ModifiedUtc?.UtcTicks ?? 0,
            CreatedTicks = options.CreatedUtc?.UtcTicks ?? 0,
        };
        return new FtpUploadSession(this, ticket, committed: 0);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(resumeToken);
        cancellationToken.ThrowIfCancellationRequested();
        FtpUploadTicket? ticket = FtpUploadTicket.FromToken(resumeToken);
        if (ticket is null)
        {
            return null;
        }

        long? committed = await QuerySessionLengthAsync(ticket, cancellationToken).ConfigureAwait(false);
        return committed is null ? null : new FtpUploadSession(this, ticket, committed.Value);
    }

    /// <summary>Sends one part of a session: <c>STOR</c> for the first bytes, <c>APPE</c> for every later part.</summary>
    internal async Task WriteSessionPartAsync(FtpUploadTicket ticket, Stream content, long length, bool append, IProgress<long>? progress, long progressBase, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ConnectedState state = RequireConnected();
        StoragePath temporary = ServerPath(state, StoragePath.Parse(ticket.Temporary));
        await WithConnectionAsync(
            "Uploading a part",
            (lease, token) => StoreAsync(lease, state, temporary, content, length, append, progress, progressBase, token),
            cancellationToken,
            idempotent: false).ConfigureAwait(false);
    }

    /// <summary>The number of bytes the session's hidden file holds; <c>null</c> when it does not exist.</summary>
    internal async Task<long?> QuerySessionLengthAsync(FtpUploadTicket ticket, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ConnectedState state = RequireConnected();
        StoragePath relative = StoragePath.Parse(ticket.Temporary);
        return await WithConnectionAsync(
            "Reading an upload's progress",
            async (lease, token) =>
            {
                StorageItem? item = await StatAsync(lease, state, relative, token).ConfigureAwait(false);
                return item is { IsFile: true } ? item.Size ?? 0 : (long?)null;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves the session's hidden file over its target, applying the conflict rule and the times.</summary>
    internal async Task<StorageItem> CompleteSessionAsync(FtpUploadTicket ticket, long committed, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ConnectedState state = RequireConnected();
        ProviderInfo info = Info;
        StoragePath temporaryRelative = StoragePath.Parse(ticket.Temporary);
        StoragePath targetRelative = StoragePath.Parse(ticket.Target);
        return await WithConnectionAsync(
            "Completing an upload",
            async (lease, token) =>
            {
                StoragePath temporary = ServerPath(state, temporaryRelative);
                StorageItem? collected = await StatAsync(lease, state, temporaryRelative, token).ConfigureAwait(false);
                if (collected is null)
                {
                    if (committed > 0)
                    {
                        throw StorageException.SessionExpired();
                    }

                    // An empty file: nothing was sent, so the hidden file does not exist yet.
                    await StoreAsync(lease, state, temporary, Stream.Null, 0, append: false, null, 0, token).ConfigureAwait(false);
                }
                else if (collected.Size is { } size && size != committed)
                {
                    throw StorageException.Integrity(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{committed} bytes were sent, the server holds {size}"));
                }

                UploadTarget target = ticket.ReplacesExisting
                    ? UploadTarget.Replace(targetRelative.ToItemId())
                    : UploadTarget.NewChild(targetRelative.Parent.ToItemId(), targetRelative.Name);
                UploadPlacement placement = await PlaceUploadAsync(lease, state, info, target, ticket.Conflict, token).ConfigureAwait(false);
                await RenameOverAsync(lease, temporary, ServerPath(state, placement.Target), replace: true, token).ConfigureAwait(false);
                StoragePath final = ServerPath(state, placement.Target);
                await ApplyTimesAsync(lease, state, final, ticket.Modified, ticket.Created, token).ConfigureAwait(false);
                StorageItem stored = await StatAsync(lease, state, placement.Target, token).ConfigureAwait(false)
                    ?? StorageItem.File(placement.Target.ToItemId(), placement.Target.Name, committed, placement.Target.Parent.ToItemId());
                return stored with { Name = placement.Target.Name };
            },
            cancellationToken,
            idempotent: false).ConfigureAwait(false);
    }

    /// <summary>Removes the session's hidden file; a file that is already gone is fine.</summary>
    internal async Task AbortSessionAsync(FtpUploadTicket ticket, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ConnectedState state = RequireConnected();
        StoragePath relative = StoragePath.Parse(ticket.Temporary);
        await WithConnectionAsync(
            "Discarding an upload",
            async (lease, token) =>
            {
                StoragePath temporary = ServerPath(state, relative);
                FluentFTP.FtpReply reply = await lease.Client.Execute("DELE " + Command(temporary), token).ConfigureAwait(false);
                if (!reply.Success && await StatAsync(lease, state, relative, token).ConfigureAwait(false) is not null)
                {
                    throw FtpErrors.FromReply(reply, "Discarding an upload");
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }
}

using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;

namespace Drivio.Vfs.Volume;

/// <summary>Automatic collaboration check-out for providers without expiring file locks.</summary>
internal sealed partial class VfsVolume
{
    private async ValueTask<VfsStatus> AcquireCheckOutAsync(VfsNode node, FileState state, ItemId id, CallerInfo who, CancellationToken cancellationToken)
    {
        if (!ProviderInfo.Can(ProviderCapabilities.CheckOut))
            return VfsStatus.Success;

        string path = GetPath(node);
        await state.CheckOutGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (state.Gate)
            {
                if (state.OwnedCheckOut is not null)
                {
                    // The same check-out covers all writers of this file. A new staged change, rather
                    // than an open with write access, invalidates a previous completed upload.
                    return VfsStatus.Success;
                }
            }

            ICheckOutOperations? checkOut = _provider.Current.GetFeature<ICheckOutOperations>();
            if (checkOut is null)
                return VfsStatus.NotSupported;

            CheckOutState existing = await CallAsync((_, ct) => checkOut.GetCheckOutStateAsync(id, ct), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
            if (existing.IsCheckedOut)
            {
                // A check-out already held by the account may belong to another client. An account-level
                // owner flag cannot prove this volume owns it, so refuse the write as well as check-in.
                ReportCheckOutConflict(path, who, existing.CheckedOutBy);
                return VfsStatus.SharingViolation;
            }

            try
            {
                _checkOutJournal.RecordPending(id, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportCheckOutFailure(path, VfsStatus.IoDeviceError, "checkout");
                _logger.LogError(ex, "A collaboration check-out could not be recorded locally.");
                return VfsStatus.IoDeviceError;
            }

            StorageItem acquired = await CallAsync((_, ct) => checkOut.CheckOutAsync(id, ct), StorageContext.Lock, cancellationToken, retries: 0).ConfigureAwait(false);
            try
            {
                _checkOutJournal.RecordOwned(acquired.Id, path);
                if (acquired.Id != id)
                    _checkOutJournal.Forget(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No application write has been allowed yet. Release the newly acquired check-out;
                // if the service cannot be reached, the pending marker remains for manual recovery.
                try
                {
                    await CallAsync((_, ct) => checkOut.CheckInAsync(acquired.Id, null, ct), StorageContext.Lock, cancellationToken, retries: 0).ConfigureAwait(false);
                    _checkOutJournal.Forget(id);
                }
                catch (Exception releaseError) when (releaseError is StorageException or VfsException or OperationCanceledException)
                {
                    _logger.LogWarning("A check-out without a durable record could not be released ({Type}).", releaseError.GetType().Name);
                }

                ReportCheckOutFailure(path, VfsStatus.IoDeviceError, "checkout");
                _logger.LogError(ex, "A collaboration check-out could not be committed to the local record.");
                return VfsStatus.IoDeviceError;
            }
            lock (state.Gate)
            {
                state.OwnedCheckOut = acquired.Id;
                state.CheckOutBaseContentVersion = acquired.EffectiveContentVersion;
                state.CheckOutUploadCompleted = false;
                state.CheckOutUploadedContentVersion = null;
            }

            lock (_tree)
            {
                ApplyRemoteMetadata(node, acquired, keepLocalTimes: HasPendingUpload(node));
                node.Flags = (node.Flags | NodeFlags.LockedByThisDrive) & ~NodeFlags.LockedByOther;
            }

            return VfsStatus.Success;
        }
        catch (StorageException ex) when (ex.Kind is StorageErrorKind.Locked or StorageErrorKind.CheckedOut)
        {
            ForgetPendingCheckOut(id);
            ReportCheckOutConflict(path, who, ex.ProviderMessage);
            return VfsStatus.SharingViolation;
        }
        catch (StorageException ex)
        {
            ForgetPendingCheckOut(id);
            VfsStatus status = StatusMapper.Map(ex.Kind, StorageContext.Lock);
            ReportCheckOutFailure(path, status, "checkout");
            _logger.LogWarning("A collaboration check-out could not be taken ({Kind}).", ex.Kind);
            return status;
        }
        finally
        {
            state.CheckOutGate.Release();
        }
    }

    private void ForgetPendingCheckOut(ItemId item)
    {
        if (_checkOutJournal.Get(item) is { Owned: false })
            _checkOutJournal.Forget(item);
    }

    private void ReleaseCheckOutIfIdle(VfsNode node, FileState state)
    {
        lock (state.Gate)
        {
            if (state.OwnedCheckOut is null || state.PendingWriteOpens > 0 || state.Writers > 0 || state.Upload is not null)
                return;
        }

        RunBackground(async cancellationToken =>
        {
            await state.CheckOutGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ItemId id;
                string? baseContentVersion;
                string? uploadedContentVersion;
                bool uploaded;
                lock (state.Gate)
                {
                    if (state.OwnedCheckOut is not { } owned || state.PendingWriteOpens > 0 || state.Writers > 0 || state.Upload is not null)
                        return;
                    id = owned;
                    baseContentVersion = state.CheckOutBaseContentVersion;
                    uploadedContentVersion = state.CheckOutUploadedContentVersion;
                    uploaded = state.CheckOutUploadCompleted;
                }

                ICheckOutOperations? checkOut = _provider.Current.GetFeature<ICheckOutOperations>();
                if (checkOut is null)
                    return;

                string path = GetPath(node);
                try
                {
                    CheckOutState remoteState = await CallAsync((_, ct) => checkOut.GetCheckOutStateAsync(id, ct), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
                    if (!remoteState.IsCheckedOutByCaller)
                    {
                        // The check-out was removed or transferred since this volume acquired it.
                        if (!remoteState.IsCheckedOut)
                            ForgetOwnedCheckOut(node, state, id);
                        else
                            ReportCheckOutFailure(path, VfsStatus.SharingViolation, "checkin");
                        return;
                    }

                    string? expectedContentVersion = uploaded ? uploadedContentVersion : baseContentVersion;
                    if (expectedContentVersion is null)
                    {
                        // An account-level holder flag alone cannot prove whose draft would be published.
                        ReportCheckOutFailure(path, VfsStatus.SharingViolation, "checkin");
                        return;
                    }

                    StorageItem? current = await CallAsync((p, ct) => p.TryGetItemAsync(id, ct).AsTask(), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
                    if (current?.EffectiveContentVersion != expectedContentVersion)
                    {
                        // Another client of the same account changed the draft after our last verified
                        // content state. Leave the check-out unpublished for explicit resolution.
                        ReportCheckOutFailure(path, VfsStatus.SharingViolation, "checkin");
                        return;
                    }

                    StorageItem checkedIn = await CallAsync((_, ct) => checkOut.CheckInAsync(id, null, ct), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
                    ForgetOwnedCheckOut(node, state, id);
                    lock (_tree)
                    {
                        if (!node.Removed && node.Kind == NodeKind.Remote && node.Id == id)
                            ApplyRemoteMetadata(node, checkedIn, keepLocalTimes: false);
                    }
                }
                catch (Exception ex) when (ex is StorageException or VfsException or IOException or UnauthorizedAccessException)
                {
                    ReportCheckOutFailure(path, StatusMapper.Map(ex, StorageContext.Lock), "checkin");
                    _logger.LogWarning("A collaboration check-in could not be completed ({Type}).", ex.GetType().Name);
                }
            }
            finally
            {
                state.CheckOutGate.Release();
            }
        });
    }

    /// <summary>Reattempts check-ins that failed while the storage was unavailable.</summary>
    private void RetryIdleCheckOuts()
    {
        foreach ((VfsNode node, FileState state) in OpenNodes())
            ReleaseCheckOutIfIdle(node, state);
    }

    /// <summary>Reports check-outs left by an earlier session without assuming that the same account still owns the same check-out.</summary>
    private async Task RestoreCheckOutsAsync(CancellationToken cancellationToken)
    {
        ICheckOutOperations? checkOut = _provider.Current.GetFeature<ICheckOutOperations>();
        if (checkOut is null)
            return;

        foreach (CheckOutRecord record in _checkOutJournal.Snapshot())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = new ItemId(record.ItemId);
            try
            {
                CheckOutState remoteState = await CallAsync((_, ct) => checkOut.GetCheckOutStateAsync(id, ct), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
                if (!remoteState.IsCheckedOut)
                    _checkOutJournal.Forget(id);
                else
                    ReportCheckOutFailure(record.Path, VfsStatus.SharingViolation, "checkin");
            }
            catch (Exception ex) when (ex is StorageException or VfsException)
            {
                _logger.LogWarning("A check-out left by an earlier session could not be verified ({Type}); it is left on the server.", ex.GetType().Name);
            }
        }
    }

    private void ForgetOwnedCheckOut(VfsNode node, FileState state, ItemId id)
    {
        _checkOutJournal.Forget(id);
        lock (state.Gate)
        {
            if (state.OwnedCheckOut != id)
                return;
            state.OwnedCheckOut = null;
            state.CheckOutBaseContentVersion = null;
            state.CheckOutUploadCompleted = false;
            state.CheckOutUploadedContentVersion = null;
        }

        lock (_tree)
            node.Flags &= ~NodeFlags.LockedByThisDrive;
    }

    private void ReportCheckOutConflict(string path, CallerInfo who, string? owner)
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(owner))
            arguments[FileSystemStringKeys.Arguments.Owner] = owner;
        _hub.Notification(EngineNotification.Create(EngineNotificationKind.FileLockedByOther, _driveId, _time) with
        {
            Path = path,
            Status = VfsStatus.SharingViolation,
            ProcessId = who.ProcessId,
            ProcessName = who.ImageName,
            Arguments = arguments,
        });
    }

    private void ReportCheckOutFailure(string path, VfsStatus status, string operation)
    {
        _hub.Notification(EngineNotification.Create(operation == "checkout" ? EngineNotificationKind.FileLockFailed : EngineNotificationKind.FileLockReleaseFailed, _driveId, _time) with
        {
            Path = path,
            Status = status,
            Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Operation] = operation },
        });
    }
}

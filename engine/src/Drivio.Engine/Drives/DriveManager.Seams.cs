using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Security;
using Drivio.Engine.Settings;
using Drivio.Engine.Transfer;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The drive manager as the settings, lock and configuration-transfer services of the engine see it: the
/// drive side of a settings change, of the application lock and of an import.
/// </summary>
internal sealed partial class DriveManager : ISettingsSideEffects, IAppLockDriveController, IConfigTransferHost
{
    private Func<IReadOnlyList<Guid>, CancellationToken, ValueTask<bool>>? _deferConnections;

    /// <summary>Lets the lock hold back the connects at program start until it is unlocked.</summary>
    public void SetConnectionDeferral(Func<IReadOnlyList<Guid>, CancellationToken, ValueTask<bool>>? defer) => _deferConnections = defer;

    // ------------------------------------------------------------------ ISettingsSideEffects

    ValueTask ISettingsSideEffects.ApplyAsync(AppSettings previous, AppSettings current, SettingsSections changedSections, CancellationToken cancellationToken)
    {
        OnSettingsChanged(new AppSettingsChangedEventArgs(previous, current, changedSections));
        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ IAppLockDriveController

    async ValueTask<LockDisconnectResult> IAppLockDriveController.DisconnectForLockAsync(CancellationToken cancellationToken)
    {
        DriveBatchResult result = await DisconnectAllAsync(
            new DriveDisconnectOptions
            {
                Force = true,
                PendingUploads = PendingUploadHandling.LeaveForLater,
                Origin = DriveCommandOrigin.Automatic,
            },
            SaveReason.Lock,
            cancellationToken).ConfigureAwait(false);
        return new LockDisconnectResult
        {
            Disconnected = [.. result.Results.Where(item => item.Succeeded).Select(item => item.DriveId)],
            StillConnected = [.. result.Results.Where(item => !item.Succeeded).Select(item => item.DriveId)],
        };
    }

    void IAppLockDriveController.ConnectAfterUnlock(IReadOnlyList<Guid> driveIds)
    {
        ArgumentNullException.ThrowIfNull(driveIds);
        List<DriveRuntime> drives = [.. GetOrderedRuntimes().Where(runtime => driveIds.Contains(runtime.Id) && runtime.Status.State == DriveState.Disconnected)];
        if (drives.Count > 0)
        {
            _ = ConnectAutomaticallyAsync(drives, CancellationToken.None).ContinueWith(
                task => _logger.LogError(task.Exception, "Connecting drives after the unlock failed."),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }

    // ------------------------------------------------------------------ IConfigTransferHost

    ICapabilityProfile? IConfigTransferHost.Capabilities => _engine.Profile;

    async ValueTask<IReadOnlyList<DriveDefinition>> IConfigTransferHost.GetDriveDefinitionsAsync(CancellationToken cancellationToken)
    {
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        return [.. GetOrderedRuntimes().Select(runtime => runtime.Definition)];
    }

    async ValueTask<IReadOnlyList<DriveLetterInfo>?> IConfigTransferHost.GetDriveLettersAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _engine.Mounter.GetDriveLettersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The drive letters could not be read for an import.");
            return null;
        }
    }

    ValueTask<IReadOnlyList<string>> IConfigTransferHost.GetMountedRootsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var roots = new List<string>();
        foreach (DriveRuntime runtime in GetOrderedRuntimes())
        {
            if (runtime.Status.Mount is { } mount)
            {
                roots.Add(mount.RootPath);
                if (mount.UncPath is { } unc)
                {
                    roots.Add(unc);
                }

                if (mount.FolderPath is { } folder)
                {
                    roots.Add(folder);
                }
            }
        }

        return ValueTask.FromResult<IReadOnlyList<string>>(roots);
    }

    async ValueTask<ImportRemovalResult> IConfigTransferHost.RemoveDrivesAsync(IReadOnlyList<Guid> driveIds, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(driveIds);
        var removed = new List<Guid>();
        var failed = new List<Guid>();
        int handled = 0;
        foreach (Guid id in driveIds)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                failed.AddRange(driveIds.Skip(handled));
                break;
            }

            DriveOperationResult result = await RemoveAsync(
                id,
                new DriveRemoveOptions { DisconnectFirst = true, Force = true, DiscardPendingUploads = true },
                CancellationToken.None).ConfigureAwait(false);
            if (result.Succeeded || result.Error?.Kind == EngineErrorKind.DriveNotFound)
            {
                removed.Add(id);
            }
            else
            {
                failed.Add(id);
            }

            progress?.Report(++handled);
        }

        if (removed.Count > 0)
        {
            RaiseReset();
        }

        return new ImportRemovalResult { Removed = removed, Failed = failed };
    }

    async ValueTask<EngineError?> IConfigTransferHost.AddImportedDriveAsync(DriveDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        DriveDefinition normalized = DriveDefinitionNormalizer.Normalize(definition, machinePolicy: _engine.Facts.Policy);
        if (Find(normalized.Id) is not null)
        {
            return EngineError.Create(EngineErrorKind.DriveAlreadyExists, "A drive with this id already exists.", normalized.Id);
        }

        await _storeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _engine.Time.GetUtcNow();
            normalized = normalized with
            {
                SchemaVersion = DriveSchema.CurrentVersion,
                Order = _drives.IsEmpty ? 0 : _drives.Values.Max(drive => drive.Definition.Order) + 1,
                CreatedUtc = normalized.CreatedUtc == default ? now : normalized.CreatedUtc,
                ModifiedUtc = now,
            };

            DriveValidationResult validation = DriveDefinitionValidator.Validate(normalized, new DriveValidationContext
            {
                Drives = [.. _drives.Values.Select(runtime => runtime.Definition)],
                Descriptor = FindDescriptor(normalized.StorageKey),
                ValidateProviderSettings = false,
                AllowUnknownStorage = true,
                Policy = _engine.Facts.Policy,
            });
            if (!validation.IsValid)
            {
                return InvalidDefinition(normalized, validation).Error;
            }

            try
            {
                _engine.Secrets.ApplyDrivePersistence(normalized.Id, normalized.Behavior.SignInOnEachConnection);
            }
            catch (SecretStoreException exception)
            {
                _logger.LogWarning(exception, "The secret mode of an imported drive could not be applied.");
            }

            var runtime = new DriveRuntime(this, _engine, normalized, isNewerSchema: false);
            _drives[normalized.Id] = runtime;
            if (await SaveListAsync(cancellationToken).ConfigureAwait(false) is { } error)
            {
                _drives.TryRemove(normalized.Id, out _);
                return error;
            }

            RaiseListChange(DriveChangeKind.Added, runtime, runtime.Snapshot(), null);
            _logger.LogInformation("Drive {DriveId} ({StorageKey}) was imported.", normalized.Id, normalized.StorageKey);
            return null;
        }
        finally
        {
            _storeLock.Release();
        }
    }
}

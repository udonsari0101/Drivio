using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Engine.Stores;

namespace Drivio.Engine.Runtime;

internal sealed partial class DriveItemService
{
    private string SpeedTestRecoveryDirectory => Path.Combine(_engine.Paths.SecretsDirectory, "speed-tests");

    public async ValueTask<DriveSpeedTestResult> RetrySpeedTestCleanupAsync(DriveSpeedTestControlRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CheckLock() is { } locked)
        {
            return new DriveSpeedTestResult { CleanupError = locked };
        }
        using var active = new SpeedTestRun(Guid.Empty);
        if (!_speedTests.TryAdd(request.DriveId, active))
        {
            return new DriveSpeedTestResult { CleanupError = SpeedTestBusy(request.DriveId) };
        }

        SpeedTestRecovery? saved = null;
        try
        {
            saved = await ReadSpeedTestRecoveryAsync(SpeedTestRecoveryPath(request.DriveId, request.RunId), cancellationToken).ConfigureAwait(false);
            if (saved is null)
            {
                return new DriveSpeedTestResult();
            }
            if (saved.DriveId != request.DriveId || saved.RunId != request.RunId)
            {
                throw new IOException("The speed test recovery record does not match the requested drive.");
            }
            (DriveRuntime? drive, DriveConnection? connection, EngineError? unavailable) =
                GetSpeedTestConnection(request.DriveId, request.ServerTrashDisabled);
            if (unavailable is not null)
            {
                return NeedsSpeedTestCleanup(saved, unavailable);
            }
            using var cleanupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection!.Lifetime.Token);
            cleanupTimeout.CancelAfter(TimeSpan.FromMinutes(5));
            IStorageProvider provider = connection.Provider;
            StorageItem folder = await ResolveSpeedTestFolderAsync(connection, saved.FolderPath, cleanupTimeout.Token).ConfigureAwait(false);
            return await CompleteSpeedTestCleanupAsync(saved, drive!, connection, provider, folder.Id, cleanupTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EngineError error = ToError(exception, request.DriveId, cancellationToken);
            return saved is null ? new DriveSpeedTestResult { CleanupError = error } : NeedsSpeedTestCleanup(saved, error);
        }
        finally
        {
            _speedTests.TryRemove(request.DriveId, out _);
        }
    }

    private async Task<DriveSpeedTestResult> CompleteSpeedTestCleanupAsync(SpeedTestRecovery record, DriveRuntime drive,
        DriveConnection connection, IStorageProvider provider, ItemId root, CancellationToken token)
    {
        if (!ReferenceEquals(drive.Connection, connection) || !ReferenceEquals(connection.Provider, provider)
            || record.Destination != SpeedTestDestination(drive, connection, provider, root))
        {
            return NeedsSpeedTestCleanup(record, ToError(
                new StorageException(StorageErrorKind.Conflict, "The drive's storage location changed since the test."), record.DriveId));
        }
        EngineError? error = null;
        for (int index = 0; index < record.Attempts; index++)
        {
            if (token.IsCancellationRequested)
            {
                error ??= EngineError.Create(EngineErrorKind.Cancelled, "Speed test cleanup did not finish.", record.DriveId);
                break;
            }
            try
            {
                await DeleteOwnedSpeedTestFileAsync(provider, root, record, index, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                error ??= ToError(exception, record.DriveId, token);
            }
        }
        if (error is not null)
        {
            return NeedsSpeedTestCleanup(record, error);
        }

        string path = SpeedTestRecoveryPath(record.DriveId, record.RunId);
        if (!AtomicFile.TryDelete(path))
        {
            return NeedsSpeedTestCleanup(record, EngineError.Create(EngineErrorKind.StoreWriteFailed,
                "The files are gone but the speed test recovery record could not be removed.", record.DriveId));
        }
        connection.Session.MarkStale(record.FolderPath.Replace('/', '\\'), recursive: false);
        // Quotas may lag or include another device's activity. They are reported for comparison, not used
        // to prove deletion. The completed per-item deletes and independent lookups prove namespace cleanup.
        using var quotaTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SpaceInfo? after = await ReadSpeedTestSpaceAsync(provider, quotaTimeout.Token, allowCancelled: true).ConfigureAwait(false);
        return new DriveSpeedTestResult { SpaceBefore = record.SpaceBefore, SpaceAfter = after };
    }

    private static async Task DeleteOwnedSpeedTestFileAsync(IStorageProvider provider, ItemId root, SpeedTestRecovery record,
        int index, CancellationToken cancellationToken)
    {
        string name = record.GetFileName(index);
        StorageItem? item = await provider.TryGetChildAsync(root, name, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }
        if (item.Kind != ItemKind.File || item.Name != name || item.TargetId is not null || item.LinkTarget is not null
            || item.ParentId is { } parent && parent != root
            || item.Size is { } size && (size < SpeedTestDataStream.MarkerSize || size > record.FileSizeBytes))
        {
            throw UnidentifiedSpeedTestFile();
        }
        byte[] marker = record.GetFileMarker(index);
        byte[] observed = new byte[marker.Length];
        await using (Stream content = await provider.OpenReadAsync(item.Id, 0, marker.Length,
            new ReadOptions { IfVersion = item.Version }, cancellationToken).ConfigureAwait(false))
        {
            int read = await content.ReadAtLeastAsync(observed, observed.Length, false, cancellationToken).ConfigureAwait(false);
            if (read != marker.Length || !CryptographicOperations.FixedTimeEquals(observed, marker))
            {
                throw UnidentifiedSpeedTestFile();
            }
        }
        // Delete no path except the item just checked. Where the provider supports an if-version guard,
        // another edit between the read and the delete makes the delete fail.
        await provider.DeleteAsync(item.Id, new DeleteOptions { Mode = DeleteMode.Permanent, IfVersion = item.Version },
            cancellationToken).ConfigureAwait(false);
        if (await provider.TryGetChildAsync(root, name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The server still lists the test file after deletion.");
        }
    }

    private static StorageException UnidentifiedSpeedTestFile() =>
        new(StorageErrorKind.Conflict, "A file with a test name could not be identified as a speed test file. It was left in place.");

    private static async Task<SpaceInfo?> ReadSpeedTestSpaceAsync(IStorageProvider provider, CancellationToken token, bool allowCancelled = false)
    {
        if (!provider.Can(ProviderCapabilities.SpaceInfo))
        {
            return null;
        }
        try
        {
            SpaceInfo? space = await provider.GetSpaceAsync(token).ConfigureAwait(false);
            return space is { IsUnknown: false } or { TrashBytes: not null } ? space : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && (allowCancelled || !token.IsCancellationRequested))
        {
            // Some servers omit their quota or refuse access while all file operations still work.
            return null;
        }
    }

    private static string SpeedTestDestination(DriveRuntime drive, DriveConnection connection, IStorageProvider provider, ItemId root)
    {
        // A recorded handle only belongs to the provider, account and endpoint that issued it.
        // Keep a digest instead of storing the address, account or settings in the journal.
        var identity = new
        {
            drive.Definition.StorageKey,
            drive.Definition.Network.ProxyMode,
            Settings = drive.Definition.Settings.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            Account = connection.Account?.Id ?? connection.Account?.DisplayName,
            provider.Info.Address,
            Root = root.Value,
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
    }

    private string SpeedTestRecoveryPath(Guid drive, Guid run) => Path.Combine(SpeedTestRecoveryDirectory, $"{drive:N}-{run:N}.json");

    private async Task<SpeedTestRecovery?> FindPendingSpeedTestAsync(Guid drive, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(SpeedTestRecoveryDirectory))
        {
            return null;
        }
        foreach (string path in Directory.EnumerateFiles(SpeedTestRecoveryDirectory, $"{drive:N}-*.json"))
        {
            SpeedTestRecovery? saved = await ReadSpeedTestRecoveryAsync(path, cancellationToken).ConfigureAwait(false);
            if (saved is not null)
            {
                if (saved.DriveId != drive || !string.Equals(path, SpeedTestRecoveryPath(drive, saved.RunId), StringComparison.Ordinal))
                {
                    throw new IOException("The speed test recovery record does not match its name.");
                }
                return saved;
            }
        }
        return null;
    }

    private async Task WriteSpeedTestRecoveryAsync(SpeedTestRecovery record, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(SpeedTestRecoveryDirectory);
        string path = SpeedTestRecoveryPath(record.DriveId, record.RunId);
        await AtomicFile.WriteAsync(path, _engine.Paths.GetTemporaryFile(path), null,
            JsonSerializer.SerializeToUtf8Bytes(record), keepCurrentAsBackup: false, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SpeedTestRecovery?> ReadSpeedTestRecoveryAsync(string path, CancellationToken cancellationToken)
    {
        byte[]? bytes = await AtomicFile.ReadAsync(path, 32 * 1024, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }
        SpeedTestRecovery? record = JsonSerializer.Deserialize<SpeedTestRecovery>(bytes);
        if (record is null || record.Seed is not { Length: 32 } || record.Destination is not { Length: 64 }
            || !DriveSpeedTestRequest.IsValidFolderPath(record.FolderPath) || record.DriveId == Guid.Empty || record.RunId == Guid.Empty
            || record.Attempts is < 1 or > DriveSpeedTestRequest.MaxFileCount
            || record.FileSizeBytes is < DriveSpeedTestRequest.MinFileSizeBytes or > DriveSpeedTestRequest.MaxFileSizeBytes)
        {
            throw new IOException("The speed test recovery record is invalid.");
        }
        return record;
    }

    private static DriveSpeedTestResult NeedsSpeedTestCleanup(SpeedTestRecovery record, EngineError error) => new()
    {
        SpaceBefore = record.SpaceBefore,
        CleanupError = error,
        CleanupRunId = record.RunId,
        TemporaryLocation = StoragePath.Parse(record.FolderPath).Child(record.FilePrefix).Value,
        CleanupFolderPath = record.FolderPath,
    };

    private sealed record SpeedTestRecovery(Guid DriveId, Guid RunId, string Destination, byte[] Seed,
        int Attempts, long FileSizeBytes, SpaceInfo? SpaceBefore)
    {
        public string FolderPath { get; init; } = "/";

        [System.Text.Json.Serialization.JsonIgnore]
        public string FilePrefix => "Drivio-speed-test-" + Convert.ToHexStringLower(Seed.AsSpan(0, 16));

        public static SpeedTestRecovery Create(DriveSpeedTestRequest request, string destination, SpaceInfo? before) =>
            new(request.DriveId, request.RunId, destination, RandomNumberGenerator.GetBytes(32), 0, request.FileSizeBytes, before)
            { FolderPath = request.FolderPath };

        public string GetFileName(int index) => string.Create(CultureInfo.InvariantCulture, $"{FilePrefix}-{index + 1:D3}.bin");

        public byte[] GetFileKey(int index)
        {
            Span<byte> indexBytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(indexBytes, index);
            return HMACSHA256.HashData(Seed, indexBytes);
        }

        public byte[] GetFileMarker(int index) => SpeedTestDataStream.GetMarker(GetFileKey(index));
    }
}

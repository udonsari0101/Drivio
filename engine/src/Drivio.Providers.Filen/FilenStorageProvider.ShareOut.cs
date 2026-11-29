using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;

namespace Drivio.Providers.Filen;

internal sealed partial class FilenStorageProvider
{
    private const string PendingShareOutKey = "filen.pendingShareOut.v1";
    private readonly Lock _pendingShareGate = new();
    private readonly Dictionary<string, PendingShareOut> _pendingShareOut = new(StringComparer.Ordinal);

    internal sealed record PreparedShare(string Email, string EncryptedMetadata);

    /// <summary>Checks all recipient keys before any owner item is made visible.</summary>
    internal async Task<IReadOnlyList<PreparedShare>> PrepareShareOutAsync(
        string parent, string metadata, CancellationToken cancellationToken, FilenFileMetadata? fileMetadata = null)
    {
        DirSharedResponse sharing = await Api.PostAsync(
            "/v3/dir/shared", new UuidRequest(parent), FilenJsonContext.Default.UuidRequest,
            FilenJsonContext.Default.DirSharedResponse, cancellationToken, FilenHandle.Folder(parent)).ConfigureAwait(false);
        if (!sharing.Sharing)
        {
            return [];
        }

        if (sharing.Users is not { Count: > 0 })
        {
            throw new StorageException(StorageErrorKind.Integrity,
                "The shared folder did not report its recipients.");
        }

        var result = new List<PreparedShare>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DirSharedUser user in sharing.Users)
        {
            if (string.IsNullOrWhiteSpace(user.Email) || string.IsNullOrWhiteSpace(user.PublicKey) || !seen.Add(user.Email))
            {
                throw new StorageException(StorageErrorKind.Integrity, "The shared folder has an invalid recipient list.");
            }

            try
            {
                using RSA rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(user.PublicKey), out _);
                string[] candidates = fileMetadata is null
                    ? [metadata]
                    : [metadata, FilenEntries.FileMetadataJson(fileMetadata with { Hash = null }),
                        FilenEntries.FileMetadataJson(fileMetadata with { Hash = null, Creation = null })];
                int maximum = (rsa.KeySize / 8) - (2 * 64) - 2; // OAEP with SHA-512.
                string? chosen = candidates.FirstOrDefault(value => Encoding.UTF8.GetByteCount(value) <= maximum);
                if (chosen is null)
                {
                    throw new CryptographicException("The metadata exceeds the recipient key's OAEP limit.");
                }

                byte[] plain = Encoding.UTF8.GetBytes(chosen);
                try
                {
                    result.Add(new PreparedShare(user.Email, Convert.ToBase64String(rsa.Encrypt(plain, RSAEncryptionPadding.OaepSHA512))));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException)
            {
                throw new StorageException(StorageErrorKind.Integrity,
                    "The shared folder has an invalid recipient key or metadata exceeds its encryption limit.", exception);
            }
        }

        return result;
    }

    internal void RecordPendingShareOut(string uuid, string parent, string type, IReadOnlyList<PreparedShare> prepared)
    {
        if (prepared.Count == 0)
        {
            return;
        }

        lock (_pendingShareGate)
        {
            AccountInfo account = Volatile.Read(ref _connection)?.Account
                ?? throw new StorageException(StorageErrorKind.Conflict, "No verified account is connected for sharing.");
            if (string.IsNullOrWhiteSpace(account.Id) || string.IsNullOrWhiteSpace(account.Email))
            {
                throw new StorageException(StorageErrorKind.Integrity,
                    "The account did not report a stable identity for pending share recovery.");
            }

            _pendingShareOut[uuid] = new PendingShareOut(uuid, parent, type,
                [.. prepared.Select(entry => entry.Email)], account.Id, account.Email);
            try
            {
                PersistPendingShareOut();
            }
            catch
            {
                _pendingShareOut.Remove(uuid);
                throw;
            }
        }
    }

    internal void RekeyPendingShareOut(string requestedUuid, string actualUuid)
    {
        if (string.Equals(requestedUuid, actualUuid, StringComparison.Ordinal))
        {
            return;
        }

        lock (_pendingShareGate)
        {
            if (!_pendingShareOut.TryGetValue(requestedUuid, out PendingShareOut? pending))
            {
                return;
            }

            if (_pendingShareOut.ContainsKey(actualUuid))
            {
                throw new StorageException(StorageErrorKind.Integrity, "The service reused a pending shared item identifier.");
            }

            _pendingShareOut.Remove(requestedUuid);
            _pendingShareOut[actualUuid] = pending with { Uuid = actualUuid };
            try
            {
                PersistPendingShareOut();
            }
            catch
            {
                _pendingShareOut.Remove(actualUuid);
                _pendingShareOut[requestedUuid] = pending;
                throw;
            }
        }
    }

    internal async Task DeliverShareOutAsync(string uuid, string parent, string type, IReadOnlyList<PreparedShare> prepared, CancellationToken cancellationToken)
    {
        foreach (PreparedShare entry in prepared)
        {
            try
            {
                await Api.PostAsync("/v3/item/share",
                    new ShareOutRequest(uuid, parent, entry.Email, type, entry.EncryptedMetadata),
                    FilenJsonContext.Default.ShareOutRequest, cancellationToken, FilenHandle.File(uuid)).ConfigureAwait(false);
                CompletePendingRecipient(uuid, entry.Email);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                throw new StorageException(StorageErrorKind.Conflict,
                    "The item was created, but sharing to its recipients did not finish. Reconnect this drive to retry the pending share.", exception)
                {
                    ItemId = type == "folder" ? FilenHandle.Folder(uuid) : FilenHandle.File(uuid),
                    ProviderCode = "share_delivery_pending",
                    IsTransient = false,
                };
            }
        }
    }

    private void CompletePendingRecipient(string uuid, string email)
    {
        lock (_pendingShareGate)
        {
            if (!_pendingShareOut.TryGetValue(uuid, out PendingShareOut? pending))
            {
                return;
            }

            string[] remaining = [.. pending.Remaining.Where(value => !string.Equals(value, email, StringComparison.OrdinalIgnoreCase))];
            if (remaining.Length == 0)
            {
                _pendingShareOut.Remove(uuid);
            }
            else
            {
                _pendingShareOut[uuid] = pending with { Remaining = remaining };
            }

            try
            {
                PersistPendingShareOut();
            }
            catch
            {
                _pendingShareOut[uuid] = pending;
                throw;
            }
        }
    }

    /// <summary>Forgets a write-ahead entry only after the service definitively rejected creation.</summary>
    internal void ForgetRejectedShareOut(string uuid)
    {
        lock (_pendingShareGate)
        {
            if (!_pendingShareOut.Remove(uuid, out PendingShareOut? pending))
            {
                return;
            }

            try
            {
                PersistPendingShareOut();
            }
            catch
            {
                _pendingShareOut[uuid] = pending;
                throw;
            }
        }
    }

    /// <summary>Only named service rejections known to precede creation can discard the journal.</summary>
    internal static bool IsDefiniteCreationRejection(StorageException exception) => exception.ProviderCode is
        "folder_exists" or "folder_not_found" or "upload_not_found" or "invalid_params"
        or "invalid_name" or "permission_denied" or "access_denied" or "quota_exceeded" or "storage_limit_reached";

    private void PersistPendingShareOut() => _context.Secrets.Set(PendingShareOutKey,
        _pendingShareOut.Count == 0 ? null : JsonSerializer.Serialize([.. _pendingShareOut.Values], FilenJsonContext.Default.PendingShareOutArray));

    private void LoadPendingShareOut()
    {
        string? json = _context.Secrets.Get(PendingShareOutKey);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        PendingShareOut[] entries;
        try
        {
            entries = JsonSerializer.Deserialize(json, FilenJsonContext.Default.PendingShareOutArray) ?? [];
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.InvalidConfiguration, "The pending share recovery record is invalid.", exception)
            {
                SettingKey = PendingShareOutKey,
            };
        }

        lock (_pendingShareGate)
        {
            foreach (PendingShareOut entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Uuid) || string.IsNullOrWhiteSpace(entry.Parent)
                    || entry.Type is not ("file" or "folder") || entry.Remaining is null
                    || string.IsNullOrWhiteSpace(entry.OwnerId) || string.IsNullOrWhiteSpace(entry.OwnerEmail))
                {
                    throw new StorageException(StorageErrorKind.InvalidConfiguration, "The pending share recovery record is invalid.")
                    {
                        SettingKey = PendingShareOutKey,
                    };
                }

                _pendingShareOut[entry.Uuid] = entry;
            }
        }
    }

    private async Task RecoverPendingShareOutAsync(Connection connection, CancellationToken cancellationToken)
    {
        PendingShareOut[] pending;
        lock (_pendingShareGate)
        {
            pending = [.. _pendingShareOut.Values];
        }

        foreach (PendingShareOut entry in pending)
        {
            if (!string.Equals(entry.OwnerId, connection.Account.Id, StringComparison.Ordinal)
                || !string.Equals(entry.OwnerEmail, connection.Account.Email, StringComparison.OrdinalIgnoreCase))
            {
                throw new StorageException(StorageErrorKind.Conflict,
                    "Pending shared items belong to a different account. Reconnect the original account before recovery.")
                {
                    ProviderCode = "pending_share_account_mismatch",
                    IsTransient = false,
                };
            }
        }

        foreach (PendingShareOut entry in pending)
        {
            try
            {
                FilenFile? ownedFile = null;
                string? metadata;
                if (entry.Type == "folder")
                {
                    FilenFolder? folder = await GetFolderAsync(connection, entry.Uuid, includeTrashed: false, cancellationToken).ConfigureAwait(false);
                    if (folder is not null && !string.Equals(folder.Parent, entry.Parent, StringComparison.Ordinal))
                    {
                        throw StorageException.Conflict(FilenHandle.Folder(entry.Uuid),
                            "the pending item's parent changed; delivery requires manual review");
                    }

                    metadata = folder is null ? null : FilenEntries.FolderNameJson(folder.Name);
                }
                else
                {
                    ownedFile = await GetFileAsync(connection, entry.Uuid, includeHidden: false, cancellationToken).ConfigureAwait(false);
                    if (ownedFile is not null && !string.Equals(ownedFile.Parent, entry.Parent, StringComparison.Ordinal))
                    {
                        throw StorageException.Conflict(FilenHandle.File(entry.Uuid),
                            "the pending item's parent changed; delivery requires manual review");
                    }

                    metadata = ownedFile is null ? null : FilenEntries.FileMetadataJson(ownedFile.Metadata);
                }
                if (metadata is null)
                {
                    // An absent item may still be a delayed commit. Never discard an ambiguous journal entry.
                    throw new StorageException(StorageErrorKind.Conflict,
                        "The pending shared item is not currently visible; delivery requires manual review.");
                }

                SharedOutResponse delivered = await Api.PostAsync("/v3/shared/out",
                    new SharedOutListRequest(entry.Parent, 0), FilenJsonContext.Default.SharedOutListRequest,
                    FilenJsonContext.Default.SharedOutResponse, cancellationToken).ConfigureAwait(false);
                if (delivered.Folders is null || delivered.Uploads is null)
                {
                    throw new StorageException(StorageErrorKind.Integrity,
                        "The outgoing share listing is incomplete; pending delivery was not repeated.");
                }

                foreach (SharedOutItem item in (delivered.Folders ?? []).Concat(delivered.Uploads ?? []))
                {
                    if (item.Uuid == entry.Uuid && item.ReceiverEmail is { } email)
                    {
                        CompletePendingRecipient(entry.Uuid, email);
                    }
                }

                IReadOnlyList<PreparedShare> prepared = await PrepareShareOutAsync(
                    entry.Parent, metadata, cancellationToken, ownedFile?.Metadata).ConfigureAwait(false);
                var current = prepared.ToDictionary(value => value.Email, StringComparer.OrdinalIgnoreCase);
                string[] remaining;
                lock (_pendingShareGate)
                {
                    remaining = _pendingShareOut.TryGetValue(entry.Uuid, out PendingShareOut? latest) ? latest.Remaining : [];
                }

                foreach (string email in remaining)
                {
                    if (current.TryGetValue(email, out PreparedShare? share))
                    {
                        await DeliverShareOutAsync(entry.Uuid, entry.Parent, entry.Type, [share], cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        // The owner has revoked this recipient's access to the parent.
                        CompletePendingRecipient(entry.Uuid, email);
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Pending share delivery for item {ItemId} remains unresolved.", entry.Uuid);
            }
        }

        lock (_pendingShareGate)
        {
            if (_pendingShareOut.Count > 0)
            {
                throw new StorageException(StorageErrorKind.Conflict,
                    "Some pending shared items could not be delivered to their recipients. Reconnect this drive to retry.")
                {
                    ProviderCode = "share_delivery_pending",
                    IsTransient = false,
                };
            }
        }
    }
}

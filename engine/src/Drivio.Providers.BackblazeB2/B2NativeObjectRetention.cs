using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>Reads native file-version retention and legal-hold values without changing them.</summary>
internal sealed class B2NativeObjectRetention(B2NativeStorageProvider provider) : IObjectRetentionOperations
{
    public async Task<ObjectRetentionInfo> GetRetentionAsync(ItemId item, string? versionId,
        CancellationToken cancellationToken)
    {
        string fileId;
        if (versionId is null)
        {
            StorageItem current = await provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            if (current.IsFolder)
            {
                throw StorageException.WrongItemType(item, ItemKind.File);
            }

            fileId = current.Version ?? throw StorageException.NotFound(item);
        }
        else
        {
            B2File previous = await new B2NativeRevisions(provider).FindVersionAsync(item, versionId,
                cancellationToken).ConfigureAwait(false);
            if (previous.Action != "upload")
            {
                throw StorageException.WrongItemType(item, ItemKind.File);
            }

            fileId = previous.FileId ?? throw StorageException.NotFound(item);
        }

        B2File info = await provider.Client.CallAsync<B2File>("b2_get_file_info", new { fileId },
            cancellationToken).ConfigureAwait(false);
        if (info.Action != "upload" || !string.Equals(info.FileName, provider.Key(item), StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Integrity,
                "The B2 file-info response did not match the requested version.");
        }

        (ObjectRetentionReadStatus retentionStatus, ObjectRetentionMode? mode, DateTimeOffset? until) =
            ReadRetention(info.FileRetention);
        (ObjectRetentionReadStatus holdStatus, bool? legalHold) = ReadLegalHold(info.LegalHold);
        return new ObjectRetentionInfo
        {
            RetentionStatus = retentionStatus,
            Mode = mode,
            RetainUntilUtc = until,
            LegalHoldStatus = holdStatus,
            LegalHold = legalHold,
        };
    }

    private static (ObjectRetentionReadStatus, ObjectRetentionMode?, DateTimeOffset?) ReadRetention(
        B2RetentionEntry? entry)
    {
        if (entry is null)
        {
            return (ObjectRetentionReadStatus.Unsupported, null, null);
        }

        if (!entry.IsClientAuthorizedToRead)
        {
            return (ObjectRetentionReadStatus.AccessDenied, null, null);
        }

        if (entry.Value?.Mode is null)
        {
            return (ObjectRetentionReadStatus.NotConfigured, null, null);
        }

        ObjectRetentionMode mode = entry.Value.Mode switch
        {
            "governance" => ObjectRetentionMode.Governance,
            "compliance" => ObjectRetentionMode.Compliance,
            _ => throw StorageException.NotSupported("an unknown B2 file-retention mode"),
        };
        if (entry.Value.RetainUntilTimestamp is not { } milliseconds)
        {
            throw new StorageException(StorageErrorKind.NotSupported,
                "The B2 file-retention response has no expiry time.");
        }

        try
        {
            return (ObjectRetentionReadStatus.Available, mode, DateTimeOffset.FromUnixTimeMilliseconds(milliseconds));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new StorageException(StorageErrorKind.NotSupported,
                "The B2 file-retention expiry is invalid.", exception);
        }
    }

    private static (ObjectRetentionReadStatus, bool?) ReadLegalHold(B2LegalHoldEntry? entry)
    {
        if (entry is null)
        {
            return (ObjectRetentionReadStatus.Unsupported, null);
        }

        if (!entry.IsClientAuthorizedToRead)
        {
            return (ObjectRetentionReadStatus.AccessDenied, null);
        }

        return entry.Value switch
        {
            "on" => (ObjectRetentionReadStatus.Available, true),
            "off" => (ObjectRetentionReadStatus.Available, false),
            null => (ObjectRetentionReadStatus.NotConfigured, null),
            _ => throw StorageException.NotSupported("an unknown B2 legal-hold value"),
        };
    }
}

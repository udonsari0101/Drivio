using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Reads S3 Object Lock metadata for a particular object version. HEAD often supplies the values without
/// another request, but missing HEAD headers are ambiguous (unset or lacking an IAM permission), so the
/// two explicit read APIs are queried separately when necessary.
/// </summary>
internal sealed class S3ObjectRetention(S3StorageProvider provider) : IObjectRetentionOperations
{
    public async Task<ObjectRetentionInfo> GetRetentionAsync(ItemId item, string? versionId, CancellationToken cancellationToken)
    {
        S3Keys.Validate(item, nameof(item));
        if (S3Keys.IsFolder(item))
        {
            throw StorageException.WrongItemType(item, ItemKind.File);
        }

        S3Session session = provider.RequireSession();
        GetObjectMetadataResponse head = await provider.HeadAsync(session, item, cancellationToken, versionId).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (session.Settings.DirectoryBucket || !session.Versioned)
        {
            return new ObjectRetentionInfo
            {
                RetentionStatus = ObjectRetentionReadStatus.Unsupported,
                LegalHoldStatus = ObjectRetentionReadStatus.Unsupported,
            };
        }

        RetentionPart retention = HeadRetention(head) ?? await ReadRetentionAsync(session, item, versionId, cancellationToken).ConfigureAwait(false);
        LegalHoldPart legal = HeadLegalHold(head) ?? await ReadLegalHoldAsync(session, item, versionId, cancellationToken).ConfigureAwait(false);
        return new ObjectRetentionInfo
        {
            RetentionStatus = retention.Status,
            Mode = retention.Mode,
            RetainUntilUtc = retention.RetainUntilUtc,
            EventHold = retention.EventHold,
            EventHoldDurationDays = retention.EventHoldDurationDays,
            EventHoldDurationYears = retention.EventHoldDurationYears,
            LegalHoldStatus = legal.Status,
            LegalHold = legal.Held,
        };
    }

    private static RetentionPart? HeadRetention(GetObjectMetadataResponse head)
    {
        ObjectRetentionMode? mode = Mode(head.ObjectLockMode?.Value);
        DateTimeOffset? until = S3StorageProvider.ToUtc(head.ObjectLockRetainUntilDate);
        bool? eventHold = OnOff(head.ObjectLockEventHold?.Value);
        if (mode is null && until is null && eventHold is null)
        {
            return null;
        }

        return new RetentionPart(ObjectRetentionReadStatus.Available, mode, until, eventHold,
            head.ObjectLockEventHoldDurationDays, head.ObjectLockEventHoldDurationYears);
    }

    private static LegalHoldPart? HeadLegalHold(GetObjectMetadataResponse head) =>
        OnOff(head.ObjectLockLegalHoldStatus?.Value) is { } held
            ? new LegalHoldPart(ObjectRetentionReadStatus.Available, held)
            : null;

    private async Task<RetentionPart> ReadRetentionAsync(S3Session session, ItemId item, string? versionId, CancellationToken cancellationToken)
    {
        try
        {
            GetObjectRetentionResponse response = await provider.CallAsync(
                session,
                "Reading object retention",
                (client, watch) => client.GetObjectRetentionAsync(new GetObjectRetentionRequest
                {
                    BucketName = session.Bucket,
                    Key = session.Keys.ToKey(item),
                    VersionId = versionId,
                }, watch.Token),
                cancellationToken,
                item).ConfigureAwait(false);
            ObjectLockRetention? value = response.Retention;
            if (value is null)
            {
                return new RetentionPart(ObjectRetentionReadStatus.NotConfigured);
            }

            ObjectRetentionMode? mode = Mode(value.Mode?.Value);
            DateTimeOffset? until = S3StorageProvider.ToUtc(value.RetainUntilDate);
            bool? eventHold = OnOff(value.EventHold?.Value);
            return mode is null && until is null && eventHold is null
                ? new RetentionPart(ObjectRetentionReadStatus.NotConfigured)
                : new RetentionPart(ObjectRetentionReadStatus.Available, mode, until, eventHold,
                    value.EventHoldDuration?.Days, value.EventHoldDuration?.Years);
        }
        catch (StorageException exception) when (Status(exception) is { } status)
        {
            return new RetentionPart(status);
        }
    }

    private async Task<LegalHoldPart> ReadLegalHoldAsync(S3Session session, ItemId item, string? versionId, CancellationToken cancellationToken)
    {
        try
        {
            GetObjectLegalHoldResponse response = await provider.CallAsync(
                session,
                "Reading object legal hold",
                (client, watch) => client.GetObjectLegalHoldAsync(new GetObjectLegalHoldRequest
                {
                    BucketName = session.Bucket,
                    Key = session.Keys.ToKey(item),
                    VersionId = versionId,
                }, watch.Token),
                cancellationToken,
                item).ConfigureAwait(false);
            bool? held = OnOff(response.LegalHold?.Status?.Value);
            return held is { } value
                ? new LegalHoldPart(ObjectRetentionReadStatus.Available, value)
                : new LegalHoldPart(ObjectRetentionReadStatus.NotConfigured);
        }
        catch (StorageException exception) when (Status(exception) is { } status)
        {
            return new LegalHoldPart(status);
        }
    }

    private static ObjectRetentionReadStatus? Status(StorageException exception)
    {
        if (exception.Kind == StorageErrorKind.AccessDenied)
        {
            return ObjectRetentionReadStatus.AccessDenied;
        }

        if (exception.Kind == StorageErrorKind.NotSupported
            || S3Errors.GetErrorCode(exception) is "InvalidRequest" or "NoSuchObjectLockConfiguration" or "ObjectLockConfigurationNotFoundError")
        {
            return ObjectRetentionReadStatus.Unsupported;
        }

        return null;
    }

    private static ObjectRetentionMode? Mode(string? value) => value switch
    {
        "GOVERNANCE" => ObjectRetentionMode.Governance,
        "COMPLIANCE" => ObjectRetentionMode.Compliance,
        _ => null,
    };

    private static bool? OnOff(string? value) => value switch
    {
        "ON" => true,
        "OFF" => false,
        _ => null,
    };

    private sealed record RetentionPart(
        ObjectRetentionReadStatus Status,
        ObjectRetentionMode? Mode = null,
        DateTimeOffset? RetainUntilUtc = null,
        bool? EventHold = null,
        int? EventHoldDurationDays = null,
        int? EventHoldDurationYears = null);

    private sealed record LegalHoldPart(ObjectRetentionReadStatus Status, bool? Held = null);
}

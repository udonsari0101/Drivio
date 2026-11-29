namespace Drivio.Core.Storage;

/// <summary>Whether one part of an object's retention metadata could be read.</summary>
public enum ObjectRetentionReadStatus
{
    /// <summary>The value was returned by the service.</summary>
    Available = 0,

    /// <summary>The service supports the query but this object has no value set.</summary>
    NotConfigured = 1,

    /// <summary>The endpoint or bucket does not support object retention.</summary>
    Unsupported = 2,

    /// <summary>The account may read the object but lacks permission to read this part of its retention metadata.</summary>
    AccessDenied = 3,
}

/// <summary>How an object version's retention period is enforced.</summary>
public enum ObjectRetentionMode
{
    /// <summary>Authorized users may bypass the retention with an explicit bypass request.</summary>
    Governance = 0,

    /// <summary>The retained version cannot be deleted before the retention expires.</summary>
    Compliance = 1,
}

/// <summary>
/// A snapshot of retention settings of one object version. Retention and legal-hold statuses are separate
/// because S3 grants their read permissions separately. A missing value never means the account may delete
/// a version: inspect its corresponding status first.
/// </summary>
public sealed record ObjectRetentionInfo
{
    /// <summary>Result of reading retention mode, expiry and event hold.</summary>
    public required ObjectRetentionReadStatus RetentionStatus { get; init; }

    /// <summary>Fixed retention mode, when returned.</summary>
    public ObjectRetentionMode? Mode { get; init; }

    /// <summary>End of the effective retention period in UTC, when returned.</summary>
    public DateTimeOffset? RetainUntilUtc { get; init; }

    /// <summary>Whether an event hold is active, when returned.</summary>
    public bool? EventHold { get; init; }

    /// <summary>Event-hold duration in days, when returned.</summary>
    public int? EventHoldDurationDays { get; init; }

    /// <summary>Event-hold duration in years, when returned.</summary>
    public int? EventHoldDurationYears { get; init; }

    /// <summary>Result of reading the legal-hold status.</summary>
    public required ObjectRetentionReadStatus LegalHoldStatus { get; init; }

    /// <summary>Whether a legal hold is active, when returned.</summary>
    public bool? LegalHold { get; init; }
}

/// <summary>Read-only retention metadata of a particular file version.</summary>
public interface IObjectRetentionOperations : IStorageFeature
{
    /// <summary>
    /// Reads the current object version by default, or the requested version. The result distinguishes a
    /// missing policy, an unsupported endpoint, and a denied read; it never modifies retention settings.
    /// </summary>
    Task<ObjectRetentionInfo> GetRetentionAsync(ItemId item, string? versionId, CancellationToken cancellationToken);
}

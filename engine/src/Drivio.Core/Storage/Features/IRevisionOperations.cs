using System.Globalization;
using System.Text.Json.Serialization;

namespace Drivio.Core.Storage;

/// <summary>What can be done with earlier versions, per connection (<see cref="RevisionSupport.Actions"/>) and per version (<see cref="Revision.Actions"/>).</summary>
[Flags]
public enum RevisionActions
{
    /// <summary>The version can only be looked at.</summary>
    None = 0,

    /// <summary>The version can be deleted.</summary>
    Delete = 1 << 0,

    /// <summary>All versions except the current one can be deleted in one call.</summary>
    DeleteAll = 1 << 1,

    /// <summary>The version can be made the current one again (roll back).</summary>
    Restore = 1 << 2,

    /// <summary>The content of the version can be downloaded.</summary>
    Download = 1 << 3,

    /// <summary>The first service-specific action of <see cref="RevisionSupport.CustomActions"/> applies.</summary>
    Custom1 = 1 << 4,

    /// <summary>The second service-specific action of <see cref="RevisionSupport.CustomActions"/> applies.</summary>
    Custom2 = 1 << 5,
}

/// <summary>Where a version stands in the history of its item.</summary>
public enum RevisionState
{
    /// <summary>An earlier version.</summary>
    None = 0,

    /// <summary>A marker that records the deletion of the item (stores that keep delete markers in the history).</summary>
    Deleted = 1,

    /// <summary>The version that is the item's current content.</summary>
    Current = 2,
}

/// <summary>A service-specific action on a version, shown as an extra button in the version history.</summary>
/// <param name="Key">Identifier passed to <see cref="IRevisionOperations.InvokeCustomActionAsync"/>.</param>
/// <param name="LabelKey">String key of the button caption.</param>
/// <param name="Flag"><see cref="RevisionActions.Custom1"/> or <see cref="RevisionActions.Custom2"/>: the flag that enables this action on a version.</param>
public sealed record RevisionCustomAction(string Key, string LabelKey, RevisionActions Flag);

/// <summary>What the version history of the connected store offers.</summary>
public sealed record RevisionSupport
{
    /// <summary>Files have versions.</summary>
    public bool Files { get; init; } = true;

    /// <summary>Folders have versions.</summary>
    public bool Folders { get; init; }

    /// <summary>The actions that exist on this connection at all. A version may allow fewer (<see cref="Revision.Actions"/>).</summary>
    public RevisionActions Actions { get; init; }

    /// <summary>Service-specific actions, at most two; empty for most stores.</summary>
    public IReadOnlyList<RevisionCustomAction> CustomActions { get; init; } = [];

    /// <summary>
    /// Template for the file name suggested when a version is saved locally, applied by
    /// <see cref="FormatDownloadName"/>. Placeholders: <c>{name}</c> (file name without extension),
    /// <c>{ext}</c> (extension with dot), <c>{date}</c> (version time as yyyyMMddHHmmss, UTC),
    /// <c>{revisionid}</c>, <c>{etag}</c>, <c>{owner}</c>, <c>{label}</c> (version label) and <c>{other}</c>
    /// (the version's comment).
    /// </summary>
    public string DownloadNameTemplate { get; init; } = "{name} ({date}){ext}";

    /// <summary>
    /// Builds the suggested local file name for a downloaded version. Pure. Unknown values are replaced by
    /// an empty string; characters that are illegal in Windows file names are replaced by '_'.
    /// </summary>
    /// <param name="itemName">Current name of the item, with extension.</param>
    /// <param name="revision">The version being saved.</param>
    public string FormatDownloadName(string itemName, Revision revision)
    {
        ArgumentNullException.ThrowIfNull(itemName);
        ArgumentNullException.ThrowIfNull(revision);

        int dot = itemName.LastIndexOf('.');
        string name = dot > 0 ? itemName[..dot] : itemName;
        string extension = dot > 0 ? itemName[dot..] : string.Empty;
        string date = revision.ModifiedUtc?.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) ?? string.Empty;

        string result = DownloadNameTemplate
            .Replace("{name}", name, StringComparison.Ordinal)
            .Replace("{ext}", extension, StringComparison.Ordinal)
            .Replace("{date}", date, StringComparison.Ordinal)
            .Replace("{revisionid}", revision.Id, StringComparison.Ordinal)
            .Replace("{etag}", revision.Version ?? string.Empty, StringComparison.Ordinal)
            .Replace("{owner}", revision.Author ?? string.Empty, StringComparison.Ordinal)
            .Replace("{label}", revision.Label ?? string.Empty, StringComparison.Ordinal)
            .Replace("{other}", revision.Comment ?? string.Empty, StringComparison.Ordinal);

        return string.Create(result.Length, result, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                span[i] = c < ' ' || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c;
            }
        });
    }
}

/// <summary>One version in the history of an item.</summary>
public sealed record Revision
{
    /// <summary>The service's identifier of the version (revision id, version id, generation); unique within the item.</summary>
    public required string Id { get; init; }

    /// <summary>When this version was written (UTC); <c>null</c> when unknown.</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>Size of this version in bytes; <c>null</c> when unknown.</summary>
    public long? Size { get; init; }

    /// <summary>Entity tag or change token of this version, when the service reports one.</summary>
    public string? Version { get; init; }

    /// <summary>Who wrote this version, when the service tells.</summary>
    public string? Author { get; init; }

    /// <summary>Human-readable version label of the service (for example "2.1"), when it has one.</summary>
    public string? Label { get; init; }

    /// <summary>Comment stored with the version (check-in comment and the like), when there is one.</summary>
    public string? Comment { get; init; }

    /// <summary>Where the version stands in the history.</summary>
    public RevisionState State { get; init; }

    /// <summary>What may be done with this particular version; a subset of <see cref="RevisionSupport.Actions"/>.</summary>
    public RevisionActions Actions { get; init; }

    /// <summary>The service keeps this version indefinitely (it is exempt from automatic pruning).</summary>
    public bool IsPinned { get; init; }

    /// <summary><c>true</c> for the version that is the item's current content.</summary>
    [JsonIgnore]
    public bool IsCurrent => State == RevisionState.Current;

    /// <summary><c>true</c> for a delete marker.</summary>
    [JsonIgnore]
    public bool IsDeleted => State == RevisionState.Deleted;
}

/// <summary>One page of a version history.</summary>
/// <param name="Revisions">Versions of this page, newest first.</param>
/// <param name="ContinuationToken">Token for the next page, or <c>null</c> on the last page.</param>
public sealed record RevisionPage(IReadOnlyList<Revision> Revisions, string? ContinuationToken);

/// <summary>Outcome of a service-specific action on a version.</summary>
/// <param name="Item">The item's current state when the action changed it; <c>null</c> otherwise.</param>
/// <param name="Message">Text returned by the service to show to the user, in the service's language; <c>null</c> when there is none.</param>
public sealed record RevisionActionResult(StorageItem? Item, string? Message);

/// <summary>
/// Version history of items: list, download, roll back, delete. Feature of providers with
/// <see cref="ProviderCapabilities.Revisions"/>; obtained through <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// On object stores the feature is only reported when versioning is enabled on the bucket or container.
/// Every member fails with <see cref="StorageErrorKind.NotSupported"/> when the action is missing from
/// <see cref="RevisionSupport.Actions"/> or from the version's own <see cref="Revision.Actions"/>, and with
/// <see cref="StorageErrorKind.NotFound"/> when the item or the version no longer exists.
/// </remarks>
public interface IRevisionOperations : IStorageFeature
{
    /// <summary>What the history offers on this connection. Constant after connect.</summary>
    RevisionSupport Support { get; }

    /// <summary>
    /// Enumerates the versions of an item, newest first, including the current one (marked
    /// <see cref="RevisionState.Current"/>) when the service lists it.
    /// </summary>
    /// <param name="item">Handle of the file (or folder, with <see cref="RevisionSupport.Folders"/>).</param>
    /// <param name="continuationToken">Resumes after the page that returned this token; <c>null</c> starts at the newest version.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the content of one version as a forward-only stream, with the semantics of
    /// <see cref="IStorageProvider.OpenReadAsync"/>. Needs <see cref="RevisionActions.Download"/>.
    /// </summary>
    /// <param name="item">Handle of the item.</param>
    /// <param name="revisionId"><see cref="Revision.Id"/> of the version.</param>
    /// <param name="offset">First byte; must be 0 when the service cannot range over versions.</param>
    /// <param name="length">Number of bytes, or <c>null</c> to the end.</param>
    /// <param name="cancellationToken">Cancels opening the stream.</param>
    Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken);

    /// <summary>
    /// Makes an earlier version the current content again and returns the item as now reported. Needs
    /// <see cref="RevisionActions.Restore"/>. Services differ in whether this adds a new version on top or
    /// removes the later ones; the history is re-listed afterwards.
    /// </summary>
    /// <exception cref="StorageException">Also <see cref="StorageErrorKind.Locked"/>, <see cref="StorageErrorKind.CheckedOut"/>, <see cref="StorageErrorKind.ReadOnly"/>, <see cref="StorageErrorKind.QuotaExceeded"/>.</exception>
    Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes one version for good. Needs <see cref="RevisionActions.Delete"/>. The current version cannot be
    /// deleted this way (<see cref="StorageErrorKind.NotSupported"/>).
    /// </summary>
    Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken);

    /// <summary>Deletes every version except the current one. Needs <see cref="RevisionActions.DeleteAll"/>.</summary>
    Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a service-specific action on a version. Needs the action's flag on the version.
    /// </summary>
    /// <param name="item">Handle of the item.</param>
    /// <param name="revisionId"><see cref="Revision.Id"/> of the version.</param>
    /// <param name="actionKey"><see cref="RevisionCustomAction.Key"/> of the action.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken);
}

namespace Drivio.Core.Storage;

/// <summary>What a single create, upload, move or copy does when the destination name is already taken.</summary>
public enum ConflictPolicy
{
    /// <summary>Fail with <see cref="StorageErrorKind.AlreadyExists"/> and change nothing.</summary>
    Fail = 0,

    /// <summary>
    /// Replace the existing item. Files replace files; replacing a folder, or replacing a file with a folder,
    /// fails with <see cref="StorageErrorKind.WrongItemType"/>. On stores with versions the old content
    /// becomes an earlier version.
    /// </summary>
    Replace = 1,

    /// <summary>
    /// Keep both: the new item gets a different name chosen by the service or the provider (for example a
    /// numeric suffix). The returned item tells the name that was used.
    /// </summary>
    Rename = 2,
}

/// <summary>Where a deleted item goes.</summary>
public enum DeleteMode
{
    /// <summary>
    /// The service's ordinary delete: into the trash on services whose normal delete does that, gone for good
    /// everywhere else.
    /// </summary>
    Default = 0,

    /// <summary>
    /// The item must end up in the trash. Fails with <see cref="StorageErrorKind.NotSupported"/> without
    /// <see cref="ProviderCapabilities.Trash"/>.
    /// </summary>
    Trash = 1,

    /// <summary>
    /// The item must not be recoverable from the trash. Fails with <see cref="StorageErrorKind.NotSupported"/>
    /// without <see cref="ProviderCapabilities.PermanentDelete"/>.
    /// </summary>
    Permanent = 2,
}

/// <summary>Options of <see cref="IStorageProvider.ListChildrenAsync"/>. <c>null</c> options mean the defaults below.</summary>
public sealed record ListOptions
{
    /// <summary>The default options: provider's native page size, from the first page, files and folders.</summary>
    public static ListOptions Default { get; } = new();

    /// <summary>
    /// Wanted number of entries per page. The provider treats it as an upper bound, caps it at
    /// <see cref="ProviderLimits.MaxListPageSize"/> and may return fewer. <c>null</c> uses the provider's native size.
    /// </summary>
    public int? PageSize { get; init; }

    /// <summary>
    /// Resumes a listing after the page that returned this token (<see cref="ItemPage.ContinuationToken"/>).
    /// A token is only valid for the same folder, the same options and the same provider instance, and may
    /// expire; an unusable token fails with <see cref="StorageErrorKind.Conflict"/> and the caller restarts
    /// from the first page.
    /// </summary>
    public string? ContinuationToken { get; init; }

    /// <summary>Return folders only (folder pickers). Providers that cannot filter on the server filter locally.</summary>
    public bool FoldersOnly { get; init; }

    /// <summary>
    /// Ask a provider that keeps its own copy of the remote tree (services that deliver the whole tree at
    /// sign-in) to query the service again instead of answering from that copy. Ignored by all others.
    /// </summary>
    public bool Refresh { get; init; }
}

/// <summary>Options of <see cref="IStorageProvider.OpenReadAsync"/>. <c>null</c> options mean the defaults below.</summary>
public sealed record ReadOptions
{
    /// <summary>The default options: no precondition, no export, random access expected.</summary>
    public static ReadOptions Default { get; } = new();

    /// <summary>
    /// Fail with <see cref="StorageErrorKind.Conflict"/> when the item's <see cref="StorageItem.Version"/> is no
    /// longer this value, so that one cached file is never assembled from two versions. Providers without a
    /// server-side precondition ignore it; the caller then compares the version before and after.
    /// </summary>
    public string? IfVersion { get; init; }

    /// <summary>
    /// For <see cref="ItemKind.NativeDocument"/>: the MIME type to export to, one of the item's
    /// <see cref="StorageItem.ExportFormats"/>. Required for native documents; ignored for files. Exported
    /// streams have no known length and do not support ranges: <c>offset</c> must be 0 and <c>length</c> <c>null</c>.
    /// </summary>
    public string? ExportMimeType { get; init; }

    /// <summary>
    /// Hint that the caller will read the stream to its end in one go (cache fill, copy). Providers for which
    /// an abandoned ranged transfer is expensive use it to choose a cheaper transfer; it never changes the
    /// bytes returned.
    /// </summary>
    public bool Sequential { get; init; }
}

/// <summary>
/// Where an upload goes: a new child of a folder (<see cref="Parent"/> + <see cref="Name"/>) or new content
/// for an existing file (<see cref="Existing"/>). Exactly one of the two forms is set; use the factory methods.
/// </summary>
public sealed record UploadTarget
{
    /// <summary>The folder that receives a new child; set together with <see cref="Name"/>.</summary>
    public ItemId? Parent { get; init; }

    /// <summary>The name of the new child inside <see cref="Parent"/>, exactly as it should be stored.</summary>
    public string? Name { get; init; }

    /// <summary>The existing file whose content is replaced. Its name and parent stay as they are.</summary>
    public ItemId? Existing { get; init; }

    /// <summary><c>true</c> when the target replaces the content of <see cref="Existing"/>.</summary>
    public bool IsReplace => Existing is not null;

    /// <summary>A new child named <paramref name="name"/> in <paramref name="parent"/>. What happens when the name is taken is decided by <see cref="UploadOptions.Conflict"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="parent"/> is the empty handle or <paramref name="name"/> is empty.</exception>
    public static UploadTarget NewChild(ItemId parent, string name)
    {
        if (parent.IsEmpty)
        {
            throw new ArgumentException("The parent handle is empty.", nameof(parent));
        }

        ArgumentException.ThrowIfNullOrEmpty(name);
        return new UploadTarget { Parent = parent, Name = name };
    }

    /// <summary>New content for the file <paramref name="existing"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="existing"/> is the empty handle.</exception>
    public static UploadTarget Replace(ItemId existing)
    {
        if (existing.IsEmpty)
        {
            throw new ArgumentException("The item handle is empty.", nameof(existing));
        }

        return new UploadTarget { Existing = existing };
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> unless exactly one of the two forms is completely filled in.
    /// Providers call this first in every upload entry point.
    /// </summary>
    public void Validate()
    {
        bool newChild = Parent is { IsEmpty: false } && !string.IsNullOrEmpty(Name);
        bool replace = Existing is { IsEmpty: false };
        if (newChild == replace || (replace && (Parent is not null || Name is not null)))
        {
            throw new ArgumentException("An upload target is either Parent + Name or Existing.");
        }
    }
}

/// <summary>Options of the upload entry points. <c>null</c> options mean the defaults below.</summary>
public sealed record UploadOptions
{
    /// <summary>The default options: replace on collision, no precondition, times chosen by the service.</summary>
    public static UploadOptions Default { get; } = new();

    /// <summary>For <see cref="UploadTarget.NewChild"/>: what to do when the name is taken. Ignored for <see cref="UploadTarget.Replace"/>.</summary>
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Replace;

    /// <summary>
    /// A disposable test file may be written at its exclusive new name so recovery can find a partial file.
    /// Providers that stage ordinary uploads may honor this only with <see cref="ConflictPolicy.Fail"/>
    /// and <see cref="UploadTarget.NewChild"/>. The caller owns cleanup after failure.
    /// </summary>
    public bool AllowPartialNewFile { get; init; }

    /// <summary>
    /// With <see cref="ProviderCapabilities.ConditionalWrite"/>: fail with <see cref="StorageErrorKind.Conflict"/>
    /// unless the item being replaced still has this <see cref="StorageItem.Version"/>. Ignored otherwise.
    /// </summary>
    public string? IfVersion { get; init; }

    /// <summary>
    /// Modification time to record for the new content. Stored with the upload when the provider has
    /// <see cref="ProviderCapabilities.ModifiedTimeOnUpload"/>; otherwise ignored - the caller then follows up
    /// with <see cref="IStorageProvider.SetTimesAsync"/> where <see cref="ProviderCapabilities.SetModifiedTime"/> exists.
    /// </summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>Creation time to record, on the same terms as <see cref="ModifiedUtc"/>; most stores ignore it.</summary>
    public DateTimeOffset? CreatedUtc { get; init; }

    /// <summary>MIME type to store with the content; <c>null</c> lets the provider or the service decide.</summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// A digest of the complete content, computed by the caller. Providers whose service can verify one of
    /// this algorithm send it along and report a mismatch as <see cref="StorageErrorKind.Integrity"/>; all others ignore it.
    /// </summary>
    public ContentHash? ExpectedHash { get; init; }
}

/// <summary>Options of <see cref="IStorageProvider.MoveAsync"/>. <c>null</c> options mean the defaults below.</summary>
public sealed record MoveOptions
{
    /// <summary>The default options: fail when the destination name is taken.</summary>
    public static MoveOptions Default { get; } = new();

    /// <summary>What to do when the destination name is taken.</summary>
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Fail;

    /// <summary>With <see cref="ProviderCapabilities.ConditionalWrite"/>: fail with <see cref="StorageErrorKind.Conflict"/> unless the source still has this version.</summary>
    public string? IfVersion { get; init; }
}

/// <summary>Options of <see cref="IStorageProvider.CopyAsync"/>. <c>null</c> options mean the defaults below.</summary>
public sealed record CopyOptions
{
    /// <summary>The default options: fail when the destination name is taken.</summary>
    public static CopyOptions Default { get; } = new();

    /// <summary>What to do when the destination name is taken.</summary>
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Fail;

    /// <summary>
    /// Copy this earlier version of the source instead of the current one (see <see cref="Revision.Id"/>).
    /// Only with <see cref="ProviderCapabilities.Revisions"/>; ignored otherwise.
    /// </summary>
    public string? SourceRevisionId { get; init; }
}

/// <summary>Options of <see cref="IStorageProvider.DeleteAsync"/>. <c>null</c> options mean the defaults below.</summary>
public sealed record DeleteOptions
{
    /// <summary>The default options: service's ordinary delete, folders must be empty.</summary>
    public static DeleteOptions Default { get; } = new();

    /// <summary>
    /// For folders: delete together with everything below. When <c>false</c> a folder that has children
    /// fails with <see cref="StorageErrorKind.NotEmpty"/>, also on services whose own delete is always
    /// recursive (the provider checks first).
    /// </summary>
    public bool Recursive { get; init; }

    /// <summary>Whether the item goes to the trash or is removed for good.</summary>
    public DeleteMode Mode { get; init; } = DeleteMode.Default;

    /// <summary>With <see cref="ProviderCapabilities.ConditionalWrite"/>: fail with <see cref="StorageErrorKind.Conflict"/> unless the item still has this version.</summary>
    public string? IfVersion { get; init; }
}

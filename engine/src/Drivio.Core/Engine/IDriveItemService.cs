using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Core.Engine;

/// <summary>The item operations beyond ordinary file access that a drive can offer.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ItemVerbs>))]
public enum ItemVerbs
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Copy inside the drive, carried out by the storage.</summary>
    QuickCopy = 1 << 0,

    /// <summary>Move inside the drive, carried out by the storage.</summary>
    QuickMove = 1 << 1,

    /// <summary>Delete, carried out by the storage without the file manager's item-by-item walk.</summary>
    QuickDelete = 1 << 2,

    /// <summary>Download to a local folder, bypassing the file manager's copy engine.</summary>
    Download = 1 << 3,

    /// <summary>Upload from a local folder, bypassing the file manager's copy engine.</summary>
    Upload = 1 << 4,

    /// <summary>View and manage the storage's trash.</summary>
    Trash = 1 << 5,

    /// <summary>View and manage earlier versions of a file.</summary>
    Revisions = 1 << 6,

    /// <summary>Read, create and revoke share links.</summary>
    ShareLinks = 1 << 7,

    /// <summary>Open the item in the storage's web interface.</summary>
    WebLink = 1 << 8,

    /// <summary>Lock the item in the storage.</summary>
    Lock = 1 << 9,

    /// <summary>Release a lock on the item.</summary>
    Unlock = 1 << 10,

    /// <summary>Check the item out.</summary>
    CheckOut = 1 << 11,

    /// <summary>Check the item in, or undo its check-out.</summary>
    CheckIn = 1 << 12,

    /// <summary>Commands specific to the storage service.</summary>
    Commands = 1 << 13,
}

/// <summary>
/// What a connected drive offers for item operations. The record is also part of the content of the
/// drive's marker file, through which the file-manager integration recognises a folder of the product: the
/// marker record of the wire contract wraps it together with the drive's id and the name of its pipe, and
/// the engine hands the finished content to the volume through <see cref="IShellMarkerSource"/>.
/// </summary>
public sealed record DriveItemCapabilities
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>True when the drive is mounted write-protected.</summary>
    public bool IsReadOnly { get; init; }

    /// <summary>Copy inside the drive without transferring the content through this machine.</summary>
    public bool CanCopyInternal { get; init; }

    /// <summary>Supports server-side transfers that leave existing targets for the Windows Shell to resolve.</summary>
    public bool CanDeferExplorerConflicts { get; init; }

    /// <summary>Quick copy from a local folder into the drive.</summary>
    public bool CanCopyUpload { get; init; }

    /// <summary>Quick move inside the drive.</summary>
    public bool CanMove { get; init; }

    /// <summary>Quick delete.</summary>
    public bool CanDelete { get; init; }

    /// <summary>Quick copy from the drive to a local folder.</summary>
    public bool CanDownload { get; init; }

    /// <summary>True when the drive has menu entries beyond the quick operations (trash, versions, links, locks, commands of the storage service); the integration then asks for the menu.</summary>
    public bool HasCustomMenu { get; init; }

    /// <summary>Everything the drive offers, as flags.</summary>
    public ItemVerbs Verbs { get; init; }

    /// <summary>The connected storage's share link options, when its provider supplies them. Mutations also require a writable drive.</summary>
    public ShareLinkSupport? ShareLinks { get; init; }

    /// <summary>
    /// Who handles a plain drag-and-drop inside the drive or a delete: the file manager, this product, or a
    /// question. The user's preference, taken from the application settings at the moment the record is
    /// produced, so that a change of the setting applies at once.
    /// </summary>
    public QuickOperationDefaultAction DefaultAction { get; init; } = QuickOperationDefaultAction.Ask;

    /// <summary>The drive's name-conflict policy. Ask uses the Windows copy engine for Explorer transfers.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<QuickOperationConflictPolicy>))]
    public QuickOperationConflictPolicy ConflictPolicy { get; init; } = QuickOperationConflictPolicy.Ask;

    /// <summary>
    /// The spellings of the drive's root as programs see it, each with a trailing backslash: the letter root
    /// (<c>R:\</c>), the network name (<c>\\Server\Share\</c>) for a network drive, the mount folder for a
    /// folder mount. Compared ignoring case. Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<string> Roots { get; init; } = [];
}

/// <summary>Which parts of an item's state a query wants. The basic facts are always returned.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ItemStateParts>))]
public enum ItemStateParts
{
    /// <summary>Only the basic facts, from the drive's own knowledge (no remote request).</summary>
    Basic = 0,

    /// <summary>The verbs available for the item.</summary>
    Verbs = 1 << 0,

    /// <summary>The lock state (may ask the storage).</summary>
    Lock = 1 << 1,

    /// <summary>The check-out state (may ask the storage).</summary>
    CheckOut = 1 << 2,

    /// <summary>The address of the item in the storage's web interface (may ask the storage).</summary>
    WebLink = 1 << 3,

    /// <summary>Everything.</summary>
    All = Verbs | Lock | CheckOut | WebLink,
}

/// <summary>A query for the state of items.</summary>
public sealed record ItemStateRequest
{
    /// <summary>The items, as full Windows paths on one drive of the product; must not be empty.</summary>
    public required IReadOnlyList<string> Paths { get; init; }

    /// <summary>What to return beyond the basic facts. Default <see cref="ItemStateParts.Verbs"/>.</summary>
    public ItemStateParts Parts { get; init; } = ItemStateParts.Verbs;
}

/// <summary>The lock on an item, without the secret that proves ownership of it.</summary>
public sealed record ItemLockInfo
{
    /// <summary>The state of an item nobody has locked.</summary>
    public static ItemLockInfo Unlocked { get; } = new();

    /// <summary>True when somebody holds a lock on the item.</summary>
    public bool IsLocked { get; init; }

    /// <summary>True when the lock was taken through this drive (by this product on this machine) and can be released by it.</summary>
    public bool IsOwnLock { get; init; }

    /// <summary>The lock holder as the storage reports it; <see langword="null"/> when unknown.</summary>
    public string? Owner { get; init; }

    /// <summary>Exclusive or shared.</summary>
    public LockScope Scope { get; init; }

    /// <summary>When the lock lapses by itself (UTC); <see langword="null"/> when it does not or the storage does not say.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }
}

/// <summary>The state of one item of a drive.</summary>
public sealed record ItemState
{
    /// <summary>The path as it was asked for.</summary>
    public required string Path { get; init; }

    /// <summary>True when the item exists on the drive.</summary>
    public bool Exists { get; init; }

    /// <summary>True for a folder.</summary>
    public bool IsFolder { get; init; }

    /// <summary>True for the root of the drive.</summary>
    public bool IsRoot { get; init; }

    /// <summary>The size in bytes; <see langword="null"/> for a folder or when unknown.</summary>
    public long? Size { get; init; }

    /// <summary>The time of the last change (UTC); <see langword="null"/> when unknown.</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>True for an item that exists only on this machine and is never uploaded (lock and temporary files of editors).</summary>
    public bool IsLocalOnly { get; init; }

    /// <summary>The save state when the item has changes the storage does not have yet; otherwise <see langword="null"/>.</summary>
    public PendingUploadState? PendingUpload { get; init; }

    /// <summary>True for a document that exists only in the storage's own format and is offered for export instead of download.</summary>
    public bool IsNativeDocument { get; init; }

    /// <summary>The verbs available for this item right now; <see cref="ItemVerbs.None"/> unless asked for.</summary>
    public ItemVerbs Verbs { get; init; }

    /// <summary>The lock state; <see langword="null"/> unless asked for and supported.</summary>
    public ItemLockInfo? Lock { get; init; }

    /// <summary>The check-out state; <see langword="null"/> unless asked for and supported.</summary>
    public CheckOutState? CheckOut { get; init; }

    /// <summary>The address of the item in the storage's web interface; <see langword="null"/> unless asked for and known.</summary>
    public Uri? WebUrl { get; init; }

    /// <summary>The failure of a remote part of the query for this item; <see langword="null"/> when all parts asked for were obtained.</summary>
    public EngineError? Error { get; init; }
}

/// <summary>The answer to an item-state query.</summary>
public sealed record ItemStateResult
{
    /// <summary>Why the query as a whole failed (see <see cref="IDriveItemService"/>); <see langword="null"/> when it ran.</summary>
    public EngineError? Error { get; init; }

    /// <summary>What the drive offers; <see langword="null"/> when the query failed.</summary>
    public DriveItemCapabilities? Drive { get; init; }

    /// <summary>One entry per path asked for, in the same order. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ItemState> Items { get; init; } = [];
}

/// <summary>The drop effects the source of a drag-and-drop allows.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ItemDropEffects>))]
public enum ItemDropEffects
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Copy.</summary>
    Copy = 1 << 0,

    /// <summary>Move.</summary>
    Move = 1 << 1,

    /// <summary>Create a link.</summary>
    Link = 1 << 2,
}

/// <summary>What a menu entry does when chosen.</summary>
/// <remarks>The numeric values are stable.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ItemMenuVerb>))]
public enum ItemMenuVerb
{
    /// <summary>Nothing (groups and separators).</summary>
    None = 0,

    /// <summary>Quick copy of the selection to the target folder (<see cref="ItemOperationKind.Copy"/> or <see cref="ItemOperationKind.Upload"/>).</summary>
    QuickCopy = 1,

    /// <summary>Quick move of the selection to the target folder.</summary>
    QuickMove = 2,

    /// <summary>Quick delete of the selection, after the client's own confirmation.</summary>
    QuickDelete = 3,

    /// <summary>Quick copy of the selection from the drive to a local target folder.</summary>
    QuickDownload = 4,

    /// <summary>Read the folder's listing from the storage again.</summary>
    RefreshFolder = 10,

    /// <summary>Show the storage's trash.</summary>
    ViewTrash = 20,

    /// <summary>Empty the storage's trash, after the client's own confirmation.</summary>
    EmptyTrash = 21,

    /// <summary>Show the versions of the file.</summary>
    ShowRevisions = 30,

    /// <summary>Put <see cref="ItemMenuEntry.Link"/> (or the link obtained with <see cref="IDriveItemService.GetLinksAsync"/>) on the clipboard.</summary>
    CopyLink = 40,

    /// <summary>Open <see cref="ItemMenuEntry.Link"/> in the browser.</summary>
    OpenLink = 41,

    /// <summary>Create a share link and put it on the clipboard.</summary>
    CreateShareLink = 42,

    /// <summary>Lock the item in the storage.</summary>
    Lock = 50,

    /// <summary>Release the lock on the item.</summary>
    Unlock = 51,

    /// <summary>Check the item out.</summary>
    CheckOut = 52,

    /// <summary>Check the item in.</summary>
    CheckIn = 53,

    /// <summary>Undo the check-out of the item.</summary>
    UndoCheckOut = 54,

    /// <summary>Run a command of the storage service (<see cref="ItemMenuEntry.CommandKey"/>) through <see cref="IDriveItemService.InvokeCommandAsync"/>.</summary>
    ProviderCommand = 60,

    /// <summary>Run a command of the storage service that produces a file: the client asks for the target with a save dialog first.</summary>
    ProviderDownload = 61,

    /// <summary>Disconnect the drive.</summary>
    DisconnectDrive = 70,

    /// <summary>
    /// Connect the drive again now, without waiting for the next automatic attempt. Offered while the drive
    /// is mounted but has no working connection (it is reconnecting, or waits for a sign-in after it lost
    /// its connection); a drive that is not mounted has no folder a menu could be shown for.
    /// </summary>
    ConnectDrive = 71,
}

/// <summary>The kind of a menu entry.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ItemMenuEntryKind>))]
public enum ItemMenuEntryKind
{
    /// <summary>An entry that does something.</summary>
    Command = 0,

    /// <summary>A sub-menu; <see cref="ItemMenuEntry.Children"/> holds its entries.</summary>
    Group = 1,

    /// <summary>A separator line.</summary>
    Separator = 2,
}

/// <summary>A request for the menu entries the engine offers for a selection.</summary>
public sealed record ItemMenuRequest
{
    /// <summary>The selected items as full Windows paths. For a very large selection only the first items need to be listed; the counts below then tell the real size. Never <see langword="null"/>; empty for a folder-background menu.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>The folder the menu is shown for (background menu) or the drop target (drag-and-drop), as a full Windows path; <see langword="null"/> for a menu on selected items.</summary>
    public string? TargetFolder { get; init; }

    /// <summary>True for the menu of a folder's background.</summary>
    public bool IsBackground { get; init; }

    /// <summary>True for the menu of a drag-and-drop.</summary>
    public bool IsDragDrop { get; init; }

    /// <summary>The effects the drag source allows; ignored unless <see cref="IsDragDrop"/>.</summary>
    public ItemDropEffects AllowedEffects { get; init; }

    /// <summary>The number of selected items.</summary>
    public int TotalCount { get; init; }

    /// <summary>The number of selected files.</summary>
    public int FileCount { get; init; }

    /// <summary>The number of selected folders.</summary>
    public int FolderCount { get; init; }
}

/// <summary>One entry of a menu the engine composed.</summary>
public sealed record ItemMenuEntry
{
    /// <summary>Identifies the entry within its menu.</summary>
    public required string Id { get; init; }

    /// <summary>Command, sub-menu or separator.</summary>
    public ItemMenuEntryKind Kind { get; init; }

    /// <summary>What the entry does.</summary>
    public ItemMenuVerb Verb { get; init; }

    /// <summary>The string key of the caption, for clients with the product's resources; <see langword="null"/> when <see cref="Title"/> is the only caption.</summary>
    public string? TitleKey { get; init; }

    /// <summary>The caption as text in the presentation language - for clients without resources, and for captions the storage service supplies.</summary>
    public string? Title { get; init; }

    /// <summary>The selections the entry applies to; a client hides an entry that does not match its selection.</summary>
    public CommandTargets Targets { get; init; } = CommandTargets.AnyItems;

    /// <summary>The key of the storage command, for <see cref="ItemMenuVerb.ProviderCommand"/> and <see cref="ItemMenuVerb.ProviderDownload"/>.</summary>
    public string? CommandKey { get; init; }

    /// <summary>A parameter to pass back with the command; <see langword="null"/> for none.</summary>
    public string? Parameter { get; init; }

    /// <summary>How the client runs the entry: inline with a wait cursor, with a progress dialog, or in the background.</summary>
    public CommandExecution Execution { get; init; }

    /// <summary>A question to ask before the entry runs; its answer is passed back. <see langword="null"/> for none.</summary>
    public ProviderCommandPrompt? Prompt { get; init; }

    /// <summary>The link of a link entry, when the engine already knows it.</summary>
    public Uri? Link { get; init; }

    /// <summary>For a save dialog of <see cref="ItemMenuVerb.ProviderDownload"/>: the file name to propose.</summary>
    public string? SuggestedFileName { get; init; }

    /// <summary>True for the entry a plain drop or the default action runs.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The entries of a sub-menu. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ItemMenuEntry> Children { get; init; } = [];
}

/// <summary>The answer to a menu request.</summary>
public sealed record ItemMenuResult
{
    /// <summary>Why no menu could be composed; <see langword="null"/> when one was (possibly empty).</summary>
    public EngineError? Error { get; init; }

    /// <summary>What the drive offers; <see langword="null"/> when the request failed.</summary>
    public DriveItemCapabilities? Drive { get; init; }

    /// <summary>The entries in display order. Never <see langword="null"/>; empty when the engine offers nothing for the selection.</summary>
    public IReadOnlyList<ItemMenuEntry> Entries { get; init; } = [];
}

/// <summary>The kinds of quick operation.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ItemOperationKind>))]
public enum ItemOperationKind
{
    /// <summary>Copy items inside a drive.</summary>
    Copy = 0,

    /// <summary>Move items inside a drive.</summary>
    Move = 1,

    /// <summary>Delete items.</summary>
    Delete = 2,

    /// <summary>Copy items from a drive to a local folder.</summary>
    Download = 3,

    /// <summary>Copy local items into a drive.</summary>
    Upload = 4,
}

/// <summary>Where a quick operation stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ItemOperationState>))]
public enum ItemOperationState
{
    /// <summary>Counting items and sizes.</summary>
    Preparing = 0,

    /// <summary>The totals are known; work begins.</summary>
    Started = 1,

    /// <summary>Items are being processed.</summary>
    Running = 2,

    /// <summary>Finished; single items may have failed or been skipped. Final.</summary>
    Completed = 3,

    /// <summary>Stopped by a failure of the operation as a whole. Final.</summary>
    Failed = 4,

    /// <summary>Stopped on request; items already processed stay processed. Final.</summary>
    Cancelled = 5,
}

/// <summary>A quick operation to carry out.</summary>
public sealed record ItemOperationRequest
{
    /// <summary>What to do.</summary>
    public required ItemOperationKind Kind { get; init; }

    /// <summary>The items to process as full Windows paths: on one drive of the product, or local paths for <see cref="ItemOperationKind.Upload"/>. Must not be empty. At most <see cref="IDriveItemService.MaxPathListLength"/> characters in total.</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>The target folder as a full Windows path: on the same drive for copy and move, a local folder for download, a folder of the drive for upload; <see langword="null"/> for delete.</summary>
    public string? Destination { get; init; }

    /// <summary>What to do when a target name exists; <see langword="null"/> uses the drive's setting.</summary>
    public BulkConflictPolicy? Conflict { get; init; }

    /// <summary>Leave collisions untouched and return their source indices for a single native Shell operation. Pair with Skip for older engines.</summary>
    public bool DeferExplorerConflicts { get; init; }

    /// <summary>For delete: to the storage's trash or permanently; <see langword="null"/> uses the drive's delete policy.</summary>
    public DeleteMode? Delete { get; init; }

    /// <summary>Who asked. Default <see cref="DriveCommandOrigin.Window"/>.</summary>
    public DriveCommandOrigin Origin { get; init; } = DriveCommandOrigin.Window;
}

/// <summary>One item of an operation that failed.</summary>
/// <param name="Path">The item, as a full Windows path.</param>
/// <param name="Error">Why.</param>
public sealed record ItemFailure(string Path, EngineError Error);

/// <summary>One progress report of an operation on items.</summary>
public sealed record ItemOperationProgress
{
    /// <summary>Where the operation stands.</summary>
    public required ItemOperationState State { get; init; }

    /// <summary>Items in total; 0 while preparing. May be corrected upwards while folders are being walked.</summary>
    public long ItemsTotal { get; init; }

    /// <summary>Items done, failed and skipped ones included.</summary>
    public long ItemsDone { get; init; }

    /// <summary>Bytes in total; 0 when unknown or not applicable.</summary>
    public long BytesTotal { get; init; }

    /// <summary>Bytes done.</summary>
    public long BytesDone { get; init; }

    /// <summary>The item being processed, as a full Windows path; <see langword="null"/> when none in particular.</summary>
    public string? CurrentSource { get; init; }

    /// <summary>Where it goes, for copy, move, download and upload; otherwise <see langword="null"/>.</summary>
    public string? CurrentDestination { get; init; }

    /// <summary>An item that just failed, reported without ending the operation; otherwise <see langword="null"/>.</summary>
    public ItemFailure? Failure { get; init; }
}

/// <summary>The outcome of an operation on items.</summary>
public sealed record ItemOperationResult
{
    /// <summary>Why the operation as a whole failed or was not started; <see langword="null"/> when it ran to its end or was cancelled.</summary>
    public EngineError? Error { get; init; }

    /// <summary>The final state.</summary>
    public ItemOperationState State { get; init; } = ItemOperationState.Completed;

    /// <summary>Items the operation covered.</summary>
    public int Total { get; init; }

    /// <summary>Items processed successfully.</summary>
    public int Succeeded { get; init; }

    /// <summary>Items that failed.</summary>
    public int Failed { get; init; }

    /// <summary>Items left alone because the target existed and the conflict policy says "skip", or because the operation was cancelled before their turn.</summary>
    public int Skipped { get; init; }

    /// <summary>When requested, indices of the original sources still requiring Windows. An empty list acknowledges that none remain.</summary>
    public IReadOnlyList<int>? ExplorerPending { get; init; }

    /// <summary>Resolves an acknowledged handoff against the caller's selection, never against paths supplied by the engine.</summary>
    public IReadOnlyList<string>? GetExplorerSources(IReadOnlyList<string> sources)
    {
        if (ExplorerPending is null || State != ItemOperationState.Completed || Error is not null)
            return null;
        var paths = new List<string>(ExplorerPending.Count);
        int previous = -1;
        foreach (int index in ExplorerPending)
        {
            if (index <= previous || index >= sources.Count)
                return null;
            paths.Add(sources[index]);
            previous = index;
        }
        return paths;
    }

    /// <summary>The failed items, at most the first 100. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ItemFailure> Failures { get; init; } = [];

    /// <summary>A text the storage service returned for the user (version actions, commands), as is; <see langword="null"/> for none.</summary>
    public string? Message { get; init; }

    /// <summary>The local file that was written, for actions that download one; otherwise <see langword="null"/>.</summary>
    public string? SavedPath { get; init; }

    /// <summary>True when the operation ran to its end and no item failed.</summary>
    [JsonIgnore]
    public bool IsCompleteSuccess => Error is null && State == ItemOperationState.Completed && Failed == 0 && ExplorerPending is not { Count: > 0 };
}

/// <summary>A request for one page of a drive's trash.</summary>
public sealed record TrashListRequest
{
    /// <summary>Any full Windows path on the drive; it selects the drive. When it names a folder other than the root, only items deleted from that folder are wanted (storages that cannot filter return everything).</summary>
    public required string Path { get; init; }

    /// <summary>Resumes after the page that returned this token; <see langword="null"/> for the first page.</summary>
    public string? ContinuationToken { get; init; }

    /// <summary>The largest number of items wanted; <see langword="null"/> for the storage's own page size.</summary>
    public int? PageSize { get; init; }
}

/// <summary>One item in a drive's trash.</summary>
public sealed record TrashItem
{
    /// <summary>The storage's identifier of the trashed item, as opaque text; passed back to act on it.</summary>
    public required string Id { get; init; }

    /// <summary>The item's name.</summary>
    public required string Name { get; init; }

    /// <summary>True for a folder.</summary>
    public bool IsFolder { get; init; }

    /// <summary>The size in bytes; <see langword="null"/> when unknown.</summary>
    public long? Size { get; init; }

    /// <summary>Where the item was before it was deleted, as a path inside the drive; <see langword="null"/> when the storage does not say.</summary>
    public string? OriginalPath { get; init; }

    /// <summary>When it was deleted (UTC); <see langword="null"/> when unknown.</summary>
    public DateTimeOffset? TrashedUtc { get; init; }

    /// <summary>When the storage removes it for good (UTC); <see langword="null"/> when unknown or never.</summary>
    public DateTimeOffset? PurgeUtc { get; init; }

    /// <summary>Who deleted it, as the storage reports it; <see langword="null"/> when unknown.</summary>
    public string? DeletedBy { get; init; }
}

/// <summary>One page of a drive's trash.</summary>
/// <param name="Items">The items, in the storage's order.</param>
/// <param name="ContinuationToken">Token for the next page; <see langword="null"/> on the last page.</param>
/// <param name="Actions">What the storage's trash supports.</param>
public sealed record TrashListing(IReadOnlyList<TrashItem> Items, string? ContinuationToken, TrashActions Actions);

/// <summary>What to do with trashed items.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrashActionKind>))]
public enum TrashActionKind
{
    /// <summary>Put the items back.</summary>
    Restore = 0,

    /// <summary>Delete the items for good.</summary>
    Delete = 1,

    /// <summary>Delete everything in the trash for good.</summary>
    Empty = 2,
}

/// <summary>An action on a drive's trash.</summary>
public sealed record TrashActionRequest
{
    /// <summary>Any full Windows path on the drive; it selects the drive.</summary>
    public required string Path { get; init; }

    /// <summary>What to do.</summary>
    public required TrashActionKind Action { get; init; }

    /// <summary>The trashed items to act on (<see cref="TrashItem.Id"/>); ignored for <see cref="TrashActionKind.Empty"/>. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> ItemIds { get; init; } = [];

    /// <summary>For a restore: the folder to restore into, as a full Windows path on the drive; <see langword="null"/> restores each item to where it was.</summary>
    public string? RestoreTo { get; init; }

    /// <summary>For a restore: what to do when the name exists. Default <see cref="ConflictPolicy.Fail"/>.</summary>
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Fail;
}

/// <summary>One page of the versions of a file.</summary>
public sealed record RevisionListing
{
    /// <summary>What the storage's version history supports, including its own additional actions and the template for download names.</summary>
    public required RevisionSupport Support { get; init; }

    /// <summary>The name of the file the versions belong to.</summary>
    public required string FileName { get; init; }

    /// <summary>The versions, newest first. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Revision> Revisions { get; init; } = [];

    /// <summary>Token for the next page; <see langword="null"/> on the last page.</summary>
    public string? ContinuationToken { get; init; }
}

/// <summary>What to do with a version of a file.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RevisionActionKind>))]
public enum RevisionActionKind
{
    /// <summary>Make the version the current one.</summary>
    Restore = 0,

    /// <summary>Delete the version.</summary>
    Delete = 1,

    /// <summary>Delete every version except the current one.</summary>
    DeleteAll = 2,

    /// <summary>Save the version's content to a local file.</summary>
    Download = 3,

    /// <summary>An additional action the storage service defines (<see cref="RevisionActionRequest.CustomActionKey"/>).</summary>
    Custom = 4,
}

/// <summary>An action on a version of a file.</summary>
public sealed record RevisionActionRequest
{
    /// <summary>The file, as a full Windows path on a drive.</summary>
    public required string Path { get; init; }

    /// <summary>What to do.</summary>
    public required RevisionActionKind Action { get; init; }

    /// <summary>The version (<see cref="Revision.Id"/>); <see langword="null"/> only for <see cref="RevisionActionKind.DeleteAll"/>.</summary>
    public string? RevisionId { get; init; }

    /// <summary>The key of the storage's additional action, for <see cref="RevisionActionKind.Custom"/>.</summary>
    public string? CustomActionKey { get; init; }

    /// <summary>The local file to write, for <see cref="RevisionActionKind.Download"/>: an absolute path outside the drives of the product; an existing file is replaced.</summary>
    public string? DestinationPath { get; init; }
}

/// <summary>What to do with the check-out of an item.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CheckOutActionKind>))]
public enum CheckOutActionKind
{
    /// <summary>Check the item out.</summary>
    CheckOut = 0,

    /// <summary>Check the item in.</summary>
    CheckIn = 1,

    /// <summary>Give the check-out up; changes made under it are discarded by the storage.</summary>
    Undo = 2,
}

/// <summary>A check-out action on an item.</summary>
public sealed record CheckOutActionRequest
{
    /// <summary>The item, as a full Windows path on a drive.</summary>
    public required string Path { get; init; }

    /// <summary>What to do.</summary>
    public required CheckOutActionKind Action { get; init; }

    /// <summary>Comment and version kind of a check-in; <see langword="null"/> for the storage's defaults.</summary>
    public CheckInRequest? CheckIn { get; init; }
}

/// <summary>A command of the storage service to run on items.</summary>
public sealed record ItemCommandRequest
{
    /// <summary>The command (<see cref="ItemMenuEntry.CommandKey"/>).</summary>
    public required string CommandKey { get; init; }

    /// <summary>The parameter the menu entry carried; <see langword="null"/> for none.</summary>
    public string? Parameter { get; init; }

    /// <summary>The items, as full Windows paths on one drive; must not be empty.</summary>
    public required IReadOnlyList<string> Paths { get; init; }

    /// <summary>The answer to the entry's question; <see langword="null"/> when it had none.</summary>
    public CommandPromptAnswer? Answer { get; init; }

    /// <summary>For a command that produces a file: the absolute local path to write, chosen by the user; an existing file is replaced.</summary>
    public string? DestinationPath { get; init; }
}

/// <summary>The outcome of a command of the storage service.</summary>
public sealed record ItemCommandResult
{
    /// <summary>The failure; <see langword="null"/> when the command succeeded.</summary>
    public EngineError? Error { get; init; }

    /// <summary>String key of a text to show the user; <see langword="null"/> for none.</summary>
    public string? MessageKey { get; init; }

    /// <summary>A text the storage service returned for the user, shown as is; <see langword="null"/> for none.</summary>
    public string? Message { get; init; }

    /// <summary>A link the command produced, to copy or open; <see langword="null"/> for none.</summary>
    public Uri? Link { get; init; }

    /// <summary>The local file that was written; <see langword="null"/> when the command produced none.</summary>
    public string? SavedPath { get; init; }

    /// <summary>The folders whose content the command changed, as full Windows paths; the engine has refreshed them. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> ChangedFolders { get; init; } = [];

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;
}

/// <summary>
/// The operations on files and folders of a connected drive that go beyond what a program can do through the
/// file system: quick copy, move and delete carried out by the storage, the trash, earlier versions, share
/// links, locks, check-out, and commands of the storage service. Offered by the application's own windows
/// and - through a channel of its own - by the file-manager integration.
/// </summary>
/// <remarks>
/// <para><b>Addressing.</b> Items are named by their full Windows paths, in any spelling of the drive's root
/// (<see cref="DriveItemCapabilities.Roots"/>); the engine maps a path to its drive and to the item. All
/// drive paths of one request lie on the same drive. A path is matched against the roots of the mounted
/// drives and, for a drive that is not mounted, against its stored letter or mount folder
/// (<see cref="Drivio.Core.Drives.DriveMountOptions"/>) - the only way such a path can be recognised. A path
/// that is on no drive of the product is answered <see cref="EngineErrorKind.DriveNotFound"/>; a path of a
/// drive that is not mounted, <see cref="EngineErrorKind.NotConnected"/>, by every member including
/// <see cref="GetMenuAsync"/> (<see cref="ItemMenuResult.Error"/> set, no entries). A drive that is mounted
/// but has lost its connection (reconnecting, or waiting for a sign-in) is addressed as usual:
/// <see cref="GetMenuAsync"/> offers <see cref="ItemMenuVerb.ConnectDrive"/> and
/// <see cref="ItemMenuVerb.DisconnectDrive"/>, and operations that need the storage fail as storage failures
/// (<see cref="StorageErrorKind.Offline"/> and the like).</para>
/// <para><b>Availability.</b> What a drive offers depends on its storage and options and is reported in
/// <see cref="DriveItemCapabilities"/> and, per item, in <see cref="ItemState.Verbs"/>. An operation the
/// drive does not offer is answered <see cref="EngineErrorKind.NotSupported"/>; on a write-protected drive
/// every changing operation is a storage failure of kind <see cref="StorageErrorKind.ReadOnly"/>. Failures
/// of the storage arrive as <see cref="EngineErrorKind.Storage"/> with any <see cref="StorageErrorKind"/>
/// (commonly not found, access denied, locked, checked out, quota exceeded, throttled, offline).</para>
/// <para><b>Effects.</b> What an operation changes becomes visible on the drive at once: the engine updates
/// its view of the folders concerned and tells Windows, and raises a refresh notice for clients with views
/// of their own. A finished quick operation also raises its summary as a notification.</para>
/// <para><b>Lock.</b> Asked for through the application's own surface, these members are one guarded
/// operation of the application lock (<see cref="Drivio.Core.Security.GuardedOperation.ItemOperations"/>)
/// and are refused with <see cref="EngineErrorKind.AppLocked"/> while the application is locked. Through the
/// file-manager channel they are served: they are file operations on a mounted drive, which stays usable to
/// every program while the application is locked.</para>
/// <para><b>Threading and errors.</b> Thread-safe; operations run in parallel. Progress is reported on
/// arbitrary threads. Outcomes are returned, not thrown; a cancelled operation returns the state
/// <see cref="ItemOperationState.Cancelled"/> with the counts reached. See <see cref="IDrivioEngine"/> for
/// the exceptions common to all members.</para>
/// </remarks>
public interface IDriveItemService
{
    /// <summary>
    /// The longest total length of the paths of one request, in characters (UTF-16 units): 510,000. A
    /// longer request is refused with <see cref="EngineErrorKind.NotSupported"/> ("too many items"). The
    /// frame limit of the file-manager channel is sized so that a request of this length always fits,
    /// whatever characters the paths contain; no further limit applies to the encoded request.
    /// </summary>
    const int MaxPathListLength = 510_000;

    /// <summary>
    /// The shortest distance between two reports of running figures of one operation, in milliseconds: 50.
    /// State changes and item failures are reported at once.
    /// </summary>
    const int ProgressMinIntervalMilliseconds = 50;

    /// <summary>Returns the state of items and what the drive offers for them.</summary>
    /// <param name="request">The items and the parts wanted; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The states. Parts that need the storage are obtained per item and fail per item (<see cref="ItemState.Error"/>).</returns>
    ValueTask<ItemStateResult> GetStateAsync(ItemStateRequest request, CancellationToken cancellationToken);

    /// <summary>Composes the menu entries for a selection: the quick operations that apply, and what the storage offers (trash, versions, links, locks, its own commands).</summary>
    /// <param name="request">The selection; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The entries; the client only filters them by its selection (<see cref="ItemMenuEntry.Targets"/>) and draws them. A selection that mixes drives, or lies on no drive, gets an empty menu.</returns>
    ValueTask<ItemMenuResult> GetMenuAsync(ItemMenuRequest request, CancellationToken cancellationToken);

    /// <summary>Carries out a quick copy, move, delete, download or upload.</summary>
    /// <param name="request">What to do; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives the state changes at once and running figures at most every <see cref="ProgressMinIntervalMilliseconds"/> milliseconds; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops the operation between items; items already processed stay processed.</param>
    /// <returns>The outcome with the counts of succeeded, failed and skipped items.</returns>
    ValueTask<ItemOperationResult> RunOperationAsync(ItemOperationRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Measures a temporary upload and download, then permanently deletes the test files.</summary>
    ValueTask<DriveSpeedTestResult> RunSpeedTestAsync(DriveSpeedTestRequest request,
        IProgress<DriveSpeedTestProgress>? progress, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new DriveSpeedTestResult { Error = EngineError.Create(EngineErrorKind.NotSupported) });

    /// <summary>Requests cancellation while the original call remains open to report cleanup.</summary>
    ValueTask<EngineResult> CancelSpeedTestAsync(DriveSpeedTestControlRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(EngineResult.Failure(EngineErrorKind.NotSupported));

    /// <summary>Retries permanent deletion of this run's recorded test files only.</summary>
    ValueTask<DriveSpeedTestResult> RetrySpeedTestCleanupAsync(DriveSpeedTestControlRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new DriveSpeedTestResult { CleanupError = EngineError.Create(EngineErrorKind.NotSupported) });

    /// <summary>Reads a folder's listing from the storage again and publishes what changed.</summary>
    /// <param name="folderPath">The folder, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Success, or an error as described for the interface.</returns>
    ValueTask<EngineResult> RefreshFolderAsync(string folderPath, CancellationToken cancellationToken);

    /// <summary>Lists one page of a drive's trash.</summary>
    /// <param name="request">The drive and the page; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page, or an error as described for the interface.</returns>
    ValueTask<EngineResult<TrashListing>> ListTrashAsync(TrashListRequest request, CancellationToken cancellationToken);

    /// <summary>Restores trashed items, deletes them for good, or empties the trash.</summary>
    /// <param name="request">What to do; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives progress as for <see cref="RunOperationAsync"/>; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops between items.</param>
    /// <returns>The outcome with counts; failures name the trashed item's id in place of a path.</returns>
    ValueTask<ItemOperationResult> RunTrashActionAsync(TrashActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Lists one page of the versions of a file.</summary>
    /// <param name="path">The file, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="continuationToken">Resumes after the page that returned this token; <see langword="null"/> for the first page.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page with what the storage's version history supports, or an error as described for the interface.</returns>
    ValueTask<EngineResult<RevisionListing>> ListRevisionsAsync(string path, string? continuationToken, CancellationToken cancellationToken);

    /// <summary>Reads the object retention and legal-hold metadata of one file or version when the storage exposes it.</summary>
    /// <param name="path">The file, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="versionId">The storage version id; <see langword="null"/> reads the current version.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The separately reported retention and legal-hold statuses, or an error as described for the interface.</returns>
    ValueTask<EngineResult<ObjectRetentionInfo>> GetObjectRetentionAsync(string path, string? versionId, CancellationToken cancellationToken);

    /// <summary>Restores, deletes or downloads a version of a file, or runs an additional action of the storage on it.</summary>
    /// <param name="request">What to do; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives the progress of a download; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the action; a partial download is removed.</param>
    /// <returns>The outcome; <see cref="ItemOperationResult.Message"/> carries a text of the storage, <see cref="ItemOperationResult.SavedPath"/> the downloaded file.</returns>
    ValueTask<ItemOperationResult> RunRevisionActionAsync(RevisionActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Returns the links of an item: its address in the storage's web interface and its share links.</summary>
    /// <param name="path">The item, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The links, or an error as described for the interface.</returns>
    ValueTask<EngineResult<ItemLinks>> GetLinksAsync(string path, CancellationToken cancellationToken);

    /// <summary>Creates a share link for an item, or returns an existing one that matches.</summary>
    /// <param name="path">The item, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="request">Audience, role, expiry and password of the link; <see langword="null"/> for the storage's defaults. A password travels to the engine only.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The link, or an error as described for the interface.</returns>
    ValueTask<EngineResult<ShareLink>> CreateShareLinkAsync(string path, ShareLinkRequest? request, CancellationToken cancellationToken);

    /// <summary>Revokes a share link of an item.</summary>
    /// <param name="path">The item, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="linkId">The link (<see cref="ShareLink.Id"/>). Without a marker, a null value is provider-specific and can revoke multiple links.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="revocationMarker">The marker from the listed link, to verify that the same link still belongs to the resolved item and can be revoked.</param>
    /// <returns>Success, or an error as described for the interface.</returns>
    ValueTask<EngineResult> RevokeShareLinkAsync(string path, string? linkId, CancellationToken cancellationToken, string? revocationMarker = null);

    /// <summary>Locks an item in the storage on the user's request. The engine keeps the lock alive until it is released or the drive disconnects.</summary>
    /// <param name="path">The item, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="request">Scope and duration; <see langword="null"/> for an exclusive lock of the storage's default duration.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The lock state, or an error as described for the interface (<see cref="StorageErrorKind.Locked"/> when somebody else holds a lock).</returns>
    ValueTask<EngineResult<ItemLockInfo>> LockAsync(string path, LockRequest? request, CancellationToken cancellationToken);

    /// <summary>Releases a lock on an item.</summary>
    /// <param name="path">The item, as a full Windows path on a drive; must not be <see langword="null"/>.</param>
    /// <param name="breakForeignLock">When true and the storage allows it, a lock held by somebody else is broken; otherwise only a lock taken through this drive is released.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The lock state afterwards, or an error as described for the interface.</returns>
    ValueTask<EngineResult<ItemLockInfo>> UnlockAsync(string path, bool breakForeignLock, CancellationToken cancellationToken);

    /// <summary>Checks an item out, checks it in, or undoes its check-out.</summary>
    /// <param name="request">What to do; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The check-out state afterwards, or an error as described for the interface (<see cref="StorageErrorKind.CheckedOut"/> when somebody else has it checked out).</returns>
    ValueTask<EngineResult<CheckOutState>> RunCheckOutActionAsync(CheckOutActionRequest request, CancellationToken cancellationToken);

    /// <summary>Runs a command of the storage service on items.</summary>
    /// <param name="request">The command, its items and the user's answer to its question; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives progress for commands that take long or produce a file; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>What the command produced, or an error as described for the interface.</returns>
    ValueTask<ItemCommandResult> InvokeCommandAsync(ItemCommandRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken);
}

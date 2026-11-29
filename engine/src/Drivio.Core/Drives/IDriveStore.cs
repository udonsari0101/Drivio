using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>
/// The root object of the drive file (<c>config\drives.json</c> of the per-user data root): every drive
/// definition of one Windows user.
/// </summary>
/// <remarks>
/// JSON in UTF-8, enumerations as their member names. The document never contains a secret. Each definition
/// carries its own <see cref="DriveDefinition.SchemaVersion"/>, so that single definitions of a newer build
/// can be told apart; <see cref="SchemaVersion"/> is the version of the document's own shape.
/// </remarks>
public sealed record DriveStoreDocument
{
    /// <summary>The schema version of the document. Default <see cref="DriveSchema.CurrentVersion"/>.</summary>
    public int SchemaVersion { get; init; } = DriveSchema.CurrentVersion;

    /// <summary>The definitions, in no particular order (the list order of the drives is <see cref="DriveDefinition.Order"/>); ids are unique. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveDefinition> Drives { get; init; } = [];
}

/// <summary>The answer of <see cref="IDriveStore.LoadAsync"/>.</summary>
public sealed record DriveStoreLoadResult
{
    /// <summary>
    /// Every stored definition, migrated to <see cref="DriveSchema.CurrentVersion"/> where it was older.
    /// Definitions of a newer schema version are included as far as this build can read them (their
    /// unknown members are not in the object; see <see cref="NewerSchemaIds"/>). Never <see langword="null"/>;
    /// empty when nothing usable was found.
    /// </summary>
    public IReadOnlyList<DriveDefinition> Drives { get; init; } = [];

    /// <summary>
    /// The ids of the definitions that were migrated forward while loading. Never <see langword="null"/>.
    /// When it is not empty the caller saves the list once, so that the file is rewritten in the current
    /// schema exactly one time.
    /// </summary>
    public IReadOnlyList<Guid> MigratedIds { get; init; } = [];

    /// <summary>
    /// The ids of the definitions whose schema version is above <see cref="DriveSchema.CurrentVersion"/>.
    /// Never <see langword="null"/>. Such a drive is listed, cannot be connected or edited, and its stored
    /// entry is preserved verbatim by every save (see <see cref="IDriveStore.SaveAsync"/>).
    /// </summary>
    public IReadOnlyList<Guid> NewerSchemaIds { get; init; } = [];

    /// <summary>Where <see cref="Drives"/> came from.</summary>
    public StoreLoadSource Source { get; init; }

    /// <summary>
    /// The problem with the document, when there was one; <see langword="null"/> when it was read, and when
    /// it simply does not exist yet. <see cref="StoreErrorKind.SchemaTooNew"/> here means the document as a
    /// whole is of a newer shape: nothing was read from it and saving is refused until a build that
    /// understands it has run.
    /// </summary>
    public StoreError? Error { get; init; }
}

/// <summary>
/// Reads and writes the drive definitions of the current Windows user. The lowest layer under the drive
/// manager: it knows the file, not the rules - validation, uniqueness, state and events are the engine's
/// business.
/// </summary>
/// <remarks>
/// <para><b>Saving is atomic</b>, by the same rule as the settings store (<see cref="ISettingsStore"/>): the
/// new document is written to the temporary file beside the target (<c>IAppPaths.GetTemporaryFile</c>) and
/// flushed; the document in force becomes the last good copy (<c>IAppPaths.GetBackupFile</c>); the
/// temporary file is renamed over the target. A process that dies at any point leaves either the old or the
/// new document, never a truncated one.</para>
/// <para><b>Loading never fails.</b> In order: the document; when it cannot be used, the last good copy;
/// when that cannot be used either, an empty list. Each definition of an older schema version is migrated
/// forward in memory and reported in <see cref="DriveStoreLoadResult.MigratedIds"/>. A single entry that
/// cannot be read at all is skipped, logged, and - like an entry of a newer schema - preserved verbatim by
/// later saves.</para>
/// <para><b>Definitions of a newer build.</b> A definition is an immutable record without room for unknown
/// members, so the store keeps the raw stored entry of every definition whose schema version is above
/// <see cref="DriveSchema.CurrentVersion"/> and writes that raw entry back on every save, whatever the
/// object handed in for the same id looks like. A newer build therefore finds its drives unchanged after
/// an older build has run.</para>
/// <para><b>Threading and errors.</b> Members are thread-safe; calls are serialised. Outcomes are returned,
/// not thrown; members throw only <see cref="ArgumentNullException"/> and, when cancelled before anything
/// was written, <see cref="OperationCanceledException"/>. The engine turns a <see cref="StoreError"/> into
/// its own error with <see cref="EngineError.FromStore"/>. An in-memory implementation for tests is part of
/// the test kit.</para>
/// </remarks>
public interface IDriveStore
{
    /// <summary>Reads the drive definitions.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The definitions, which of them were migrated or are of a newer schema, where they came from, and what was wrong with the document, if anything.</returns>
    ValueTask<DriveStoreLoadResult> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Replaces the stored list of definitions by the atomic rule of the interface.</summary>
    /// <param name="drives">
    /// Every definition to keep, in any order; a stored definition that is not in the list is removed. Must
    /// not be <see langword="null"/>; ids must be unique. For an id of a newer schema version the stored
    /// entry is written back unchanged.
    /// </param>
    /// <param name="cancellationToken">Cancels the call before the target is replaced.</param>
    /// <returns>
    /// <see langword="null"/> when the list is in force on disk; otherwise the problem -
    /// <see cref="StoreErrorKind.WriteFailed"/>, or <see cref="StoreErrorKind.SchemaTooNew"/> when the
    /// document on disk is of a newer shape and must not be overwritten - and what was stored before is
    /// untouched.
    /// </returns>
    ValueTask<StoreError?> SaveAsync(IReadOnlyList<DriveDefinition> drives, CancellationToken cancellationToken);
}

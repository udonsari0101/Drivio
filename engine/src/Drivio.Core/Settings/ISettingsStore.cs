using System.Text.Json.Serialization;

namespace Drivio.Core.Settings;

/// <summary>Where a configuration document came from when it was loaded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StoreLoadSource>))]
public enum StoreLoadSource
{
    /// <summary>The document itself was read.</summary>
    File = 0,

    /// <summary>The document could not be used and the last good copy was read instead.</summary>
    Backup = 1,

    /// <summary>Neither exists, or neither could be used: the result is the empty document (the default settings, no drives).</summary>
    Empty = 2,
}

/// <summary>What went wrong with a configuration document.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StoreErrorKind>))]
public enum StoreErrorKind
{
    /// <summary>The document exists but could not be read: access denied, in use, truncated, or not the JSON this build writes.</summary>
    Unreadable = 0,

    /// <summary>The document could not be written; what was stored before is still in force.</summary>
    WriteFailed = 1,

    /// <summary>The document was written by a newer build (its schema version is above the one this build writes).</summary>
    SchemaTooNew = 2,
}

/// <summary>A problem a configuration store met. Never thrown: stores report it in their results.</summary>
public sealed record StoreError
{
    /// <summary>What went wrong.</summary>
    public required StoreErrorKind Kind { get; init; }

    /// <summary>Diagnostic text for logs; never <see langword="null"/>, never a secret.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>The file concerned; <see langword="null"/> for a store that has no files (tests).</summary>
    public string? FilePath { get; init; }

    /// <summary>For <see cref="StoreErrorKind.SchemaTooNew"/>: the schema version that was found; otherwise <see langword="null"/>.</summary>
    public int? FoundSchemaVersion { get; init; }
}

/// <summary>The answer of <see cref="ISettingsStore.LoadAsync"/>.</summary>
public sealed record SettingsStoreLoadResult
{
    /// <summary>The settings to use. Never <see langword="null"/>: <see cref="AppSettings.Default"/> when nothing usable was found.</summary>
    public required AppSettings Settings { get; init; }

    /// <summary>Where <see cref="Settings"/> came from.</summary>
    public StoreLoadSource Source { get; init; }

    /// <summary>
    /// The schema version the document had when it was older than <see cref="SettingsSchema.CurrentVersion"/>
    /// and was migrated forward while loading; <see langword="null"/> when no migration took place. The
    /// caller saves the migrated document once.
    /// </summary>
    public int? MigratedFromVersion { get; init; }

    /// <summary>
    /// The problem with the document, when <see cref="Source"/> is not <see cref="StoreLoadSource.File"/>
    /// because of one; <see langword="null"/> when the document was read, and when it simply does not exist
    /// yet (first start).
    /// </summary>
    public StoreError? Error { get; init; }
}

/// <summary>
/// Reads and writes the application settings document (<c>config\settings.json</c> of the per-user data
/// root). The lowest layer under <see cref="ISettingsService"/>: it knows files, not rules - validation,
/// revisions, side effects and events are the service's business.
/// </summary>
/// <remarks>
/// <para><b>Format.</b> The document is the <see cref="AppSettings"/> record as JSON in UTF-8, enumerations
/// as their member names, with <see cref="AppSettings.SchemaVersion"/> as its version stamp. It never
/// contains a secret.</para>
/// <para><b>Saving is atomic.</b> The new document is written to the temporary file beside the target
/// (<c>IAppPaths.GetTemporaryFile</c>) and flushed to disk; the document in force becomes the last good
/// copy (<c>IAppPaths.GetBackupFile</c>); then the temporary file is renamed over the target. A process
/// that dies at any point leaves either the old or the new document, never a truncated one. A left-over
/// temporary file is ignored and overwritten.</para>
/// <para><b>Loading never fails.</b> In order: the document; when it cannot be used, the last good copy;
/// when that cannot be used either, the defaults. A document of an older schema version is migrated forward
/// in memory (<see cref="SettingsStoreLoadResult.MigratedFromVersion"/>). A document of a newer schema
/// version is not used and not touched by the load (<see cref="StoreErrorKind.SchemaTooNew"/>); the first
/// save afterwards keeps it as the last good copy.</para>
/// <para><b>Threading and errors.</b> Members are thread-safe; calls are serialised. Outcomes are returned,
/// not thrown; members throw only <see cref="ArgumentNullException"/> and, when cancelled before anything
/// was written, <see cref="OperationCanceledException"/>. Only the engine uses the store; the user
/// interface never touches the files. An in-memory implementation for tests is part of the test kit.</para>
/// </remarks>
public interface ISettingsStore
{
    /// <summary>Reads the settings.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The settings to use, where they came from, and what was wrong with the document, if anything.</returns>
    ValueTask<SettingsStoreLoadResult> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Writes the settings by the atomic rule of the interface.</summary>
    /// <param name="settings">The document to write, as given (the caller sets revision and schema version); must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before the target is replaced.</param>
    /// <returns><see langword="null"/> when the document is in force on disk; otherwise the problem, of kind <see cref="StoreErrorKind.WriteFailed"/>, and the previous document is untouched.</returns>
    ValueTask<StoreError?> SaveAsync(AppSettings settings, CancellationToken cancellationToken);
}

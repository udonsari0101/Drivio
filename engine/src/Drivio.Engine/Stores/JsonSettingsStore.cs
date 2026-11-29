using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Stores;

/// <summary>
/// The settings store of the current Windows user: <c>config\settings.json</c> below the data root
/// (<see cref="IAppPaths.SettingsFile"/>), written by the atomic rule of <see cref="ISettingsStore"/> with the
/// last good copy beside it.
/// </summary>
/// <remarks>
/// <para><b>Loading.</b> The document, else the last good copy, else <see cref="AppSettings.Default"/>. A
/// document of an older schema is migrated forward through the steps of the <see cref="StoreSchema"/>; a
/// document of a newer schema is not used. The result is normalised: sections a hand-edited document lacks
/// get their defaults, and every setting the validator rejects is set to its default (and logged), so that
/// the settings in force are always valid.</para>
/// <para><b>Saving.</b> The document in force becomes the last good copy when it is readable JSON - a
/// document of a newer build included, as the contract asks; an unreadable document is replaced without
/// touching the last good copy.</para>
/// <para><b>Two processes.</b> As for <see cref="JsonDriveStore"/>: a lock file beside the document
/// serialises the processes of the same user. Thread-safe.</para>
/// </remarks>
public sealed class JsonSettingsStore : ISettingsStore, IDisposable
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly IAppPaths _paths;
    private readonly ILogger _logger;
    private readonly StoreSchema _schema;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the store over the settings document of a path layout.</summary>
    /// <param name="paths">The path layout; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    public JsonSettingsStore(IAppPaths paths, ILoggerFactory loggerFactory)
        : this(paths, loggerFactory, StoreSchema.Settings)
    {
    }

    /// <summary>Creates the store with an explicit schema (migration steps of later builds, tests).</summary>
    /// <param name="paths">The path layout; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    /// <param name="schema">The versions and migration steps; must not be <see langword="null"/>.</param>
    public JsonSettingsStore(IAppPaths paths, ILoggerFactory loggerFactory, StoreSchema schema)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(schema);
        _paths = paths;
        _logger = loggerFactory.CreateLogger<JsonSettingsStore>();
        _schema = schema;
    }

    /// <inheritdoc />
    public async ValueTask<SettingsStoreLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string file = _paths.SettingsFile;
            using CrossProcessFileLock? fileLock = Directory.Exists(_paths.ConfigDirectory)
                ? await CrossProcessFileLock.AcquireAsync(file, LockTimeout, cancellationToken).ConfigureAwait(false)
                : null;

            ReadOutcome primary = await ReadAsync(file, cancellationToken).ConfigureAwait(false);
            if (primary.Settings is { } settings)
            {
                return new SettingsStoreLoadResult { Settings = settings, Source = StoreLoadSource.File, MigratedFromVersion = primary.MigratedFrom };
            }

            if (primary.Error is not null)
            {
                _logger.LogWarning("The settings document cannot be used ({Kind}: {Message}); trying the last good copy.", primary.Error.Kind, primary.Error.Message);
            }

            ReadOutcome backup = await ReadAsync(_paths.GetBackupFile(file), cancellationToken).ConfigureAwait(false);
            if (backup.Settings is { } backupSettings)
            {
                _logger.LogWarning("The settings were read from the last good copy of the settings document.");
                return new SettingsStoreLoadResult
                {
                    Settings = backupSettings,
                    Source = StoreLoadSource.Backup,
                    MigratedFromVersion = backup.MigratedFrom,
                    Error = primary.Error,
                };
            }

            if (primary.Error is not null || backup.Error is not null)
            {
                _logger.LogWarning("No usable settings document was found; the defaults are in force.");
            }

            return new SettingsStoreLoadResult { Settings = AppSettings.Default, Source = StoreLoadSource.Empty, Error = primary.Error ?? backup.Error };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StoreError?> SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string file = _paths.SettingsFile;
            try
            {
                PrivateDirectory.EnsureExists(_paths.ConfigDirectory);
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogError(exception, "The configuration folder could not be created.");
                return Error("The configuration folder could not be created: " + exception.Message);
            }

            using CrossProcessFileLock? fileLock = await CrossProcessFileLock.AcquireAsync(file, LockTimeout, cancellationToken).ConfigureAwait(false);
            if (fileLock is null)
            {
                return Error("The settings document is locked by another process.");
            }

            bool currentUsable = false;
            try
            {
                byte[]? current = await AtomicFile.ReadAsync(file, AtomicFile.MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
                if (current is not null)
                {
                    StoreJson.ParseObject(current);
                    currentUsable = true;
                }
            }
            catch (Exception exception) when (exception is JsonException || FileErrors.IsFileSystemException(exception))
            {
                _logger.LogWarning("The settings document in force is unreadable; it is replaced and the last good copy is kept.");
            }

            byte[] content = JsonSerializer.SerializeToUtf8Bytes(settings, StoreJson.Options);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await AtomicFile.WriteAsync(file, _paths.GetTemporaryFile(file), _paths.GetBackupFile(file), content, currentUsable, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogError(exception, "The settings document could not be written; the stored settings stay as they were.");
                return Error(exception.Message);
            }

            _logger.LogDebug("Stored the settings, revision {Revision}.", settings.Revision);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Releases the store's synchronisation object.</summary>
    public void Dispose() => _gate.Dispose();

    private async Task<ReadOutcome> ReadAsync(string path, CancellationToken cancellationToken)
    {
        byte[]? bytes;
        try
        {
            bytes = await AtomicFile.ReadAsync(path, AtomicFile.MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            return new ReadOutcome(null, null, Unreadable(exception.Message, path));
        }

        return bytes is null ? new ReadOutcome(null, null, null) : Parse(bytes, path);
    }

    private ReadOutcome Parse(byte[] bytes, string path)
    {
        JsonObject root;
        try
        {
            root = StoreJson.ParseObject(bytes);
        }
        catch (JsonException exception)
        {
            return new ReadOutcome(null, null, Unreadable("The document is not valid JSON: " + exception.Message, path));
        }

        int? version = StoreJson.GetSchemaVersion(root);
        if (version is null)
        {
            return new ReadOutcome(null, null, Unreadable("The document's schema version is not a number.", path));
        }

        if (version > _schema.CurrentVersion)
        {
            return new ReadOutcome(null, null, new StoreError
            {
                Kind = StoreErrorKind.SchemaTooNew,
                Message = string.Create(CultureInfo.InvariantCulture, $"The document has schema version {version}; this build writes {_schema.CurrentVersion}."),
                FilePath = path,
                FoundSchemaVersion = version,
            });
        }

        if (version < _schema.OldestSupportedVersion)
        {
            return new ReadOutcome(null, null, Unreadable(string.Create(CultureInfo.InvariantCulture, $"The document's schema version {version} is no longer supported."), path));
        }

        int? migratedFrom = null;
        if (version < _schema.CurrentVersion)
        {
            try
            {
                root = _schema.MigrateForward(root, version.Value, _schema.Steps);
                migratedFrom = version;
            }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException or ArgumentException)
            {
                return new ReadOutcome(null, null, Unreadable("The document could not be migrated: " + exception.Message, path));
            }
        }

        AppSettings? settings;
        try
        {
            settings = root.Deserialize<AppSettings>(StoreJson.Options);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
        {
            return new ReadOutcome(null, null, Unreadable("The document does not hold settings: " + exception.Message, path));
        }

        if (settings is null)
        {
            return new ReadOutcome(null, null, Unreadable("The document is empty.", path));
        }

        AppSettings repaired = SettingsRepair.RevertInvalid(settings, AppSettings.Default, out IReadOnlyList<string> reverted);
        if (reverted.Count > 0)
        {
            _logger.LogWarning("Stored settings with invalid values were reset to their defaults: {Keys}.", string.Join(", ", reverted));
        }

        return new ReadOutcome(repaired with { SchemaVersion = _schema.CurrentVersion }, migratedFrom, null);
    }

    private StoreError Error(string message) =>
        new() { Kind = StoreErrorKind.WriteFailed, Message = message, FilePath = _paths.SettingsFile };

    private static StoreError Unreadable(string message, string path) =>
        new() { Kind = StoreErrorKind.Unreadable, Message = message, FilePath = path };

    private sealed record ReadOutcome(AppSettings? Settings, int? MigratedFrom, StoreError? Error);
}

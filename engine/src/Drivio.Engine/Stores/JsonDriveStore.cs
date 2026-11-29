using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Stores;

/// <summary>
/// The drive store of the current Windows user: <c>config\drives.json</c> below the data root
/// (<see cref="IAppPaths.DrivesFile"/>), written by the atomic rule of <see cref="IDriveStore"/> with the
/// last good copy beside it.
/// </summary>
/// <remarks>
/// <para><b>Document.</b> <c>{ "SchemaVersion": n, "Drives": [ definition, ... ] }</c>, each definition the
/// <see cref="DriveDefinition"/> record as JSON with C# member names and enumerations as names, carrying its
/// own schema version.</para>
/// <para><b>Loading.</b> The document, else the last good copy, else nothing. Definitions of an older schema
/// are migrated forward through the steps of the <see cref="StoreSchema"/>; every definition is normalised
/// (<see cref="DriveDefinitionNormalizer"/>). Entries of a newer schema are listed as far as they can be
/// read; entries that cannot be read at all are skipped and logged. A second entry with an id already seen
/// is dropped.</para>
/// <para><b>Saving.</b> The document on disk is read again under the lock: when it is of a newer shape the
/// save is refused; entries of a newer schema whose id is in the list are written back verbatim; entries
/// this store never listed (unreadable ones, and those another process added in a newer schema) are kept
/// verbatim; everything else is written from the list. The document in force becomes the last good copy
/// unless it is unreadable, in which case the last good copy is kept.</para>
/// <para><b>Two processes.</b> Loads and saves take a lock file beside the document (<c>drives.json.lock</c>,
/// deleted on release) that serialises the processes of the same user; calls inside one process are
/// serialised as well. Thread-safe.</para>
/// </remarks>
public sealed class JsonDriveStore : IDriveStore, IDisposable
{
    private const string DrivesProperty = "Drives";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly IAppPaths _paths;
    private readonly ILogger _logger;
    private readonly StoreSchema _schema;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Guid> _listedIds = [];

    /// <summary>Creates the store over the drive document of a path layout.</summary>
    /// <param name="paths">The path layout; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    public JsonDriveStore(IAppPaths paths, ILoggerFactory loggerFactory)
        : this(paths, loggerFactory, StoreSchema.Drives)
    {
    }

    /// <summary>Creates the store with an explicit schema (migration steps of later builds, tests).</summary>
    /// <param name="paths">The path layout; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    /// <param name="schema">The versions and migration steps; must not be <see langword="null"/>.</param>
    public JsonDriveStore(IAppPaths paths, ILoggerFactory loggerFactory, StoreSchema schema)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(schema);
        _paths = paths;
        _logger = loggerFactory.CreateLogger<JsonDriveStore>();
        _schema = schema;
    }

    /// <inheritdoc />
    public async ValueTask<DriveStoreLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string file = _paths.DrivesFile;
            using CrossProcessFileLock? fileLock = await TryLockForReadAsync(file, cancellationToken).ConfigureAwait(false);

            ReadOutcome primary = await ReadDocumentAsync(file, cancellationToken).ConfigureAwait(false);
            if (primary.Document is { } document)
            {
                return Remember(document, StoreLoadSource.File, error: null);
            }

            if (primary.Error is not null)
            {
                _logger.LogWarning("The drive document cannot be used ({Kind}: {Message}); trying the last good copy.", primary.Error.Kind, primary.Error.Message);
            }

            ReadOutcome backup = await ReadDocumentAsync(_paths.GetBackupFile(file), cancellationToken).ConfigureAwait(false);
            if (backup.Document is { } backupDocument)
            {
                _logger.LogWarning("The drives were read from the last good copy of the drive document.");
                return Remember(backupDocument, StoreLoadSource.Backup, primary.Error);
            }

            if (backup.Error is not null)
            {
                _logger.LogWarning("The last good copy of the drive document cannot be used either ({Kind}).", backup.Error.Kind);
            }

            return new DriveStoreLoadResult { Source = StoreLoadSource.Empty, Error = primary.Error };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StoreError?> SaveAsync(IReadOnlyList<DriveDefinition> drives, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(drives);
        var ids = new HashSet<Guid>();
        foreach (DriveDefinition? drive in drives)
        {
            ArgumentNullException.ThrowIfNull(drive, nameof(drives));
            if (!ids.Add(drive.Id))
            {
                return Error(StoreErrorKind.WriteFailed, $"The drive id {drive.Id:D} is listed twice.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string file = _paths.DrivesFile;
            try
            {
                PrivateDirectory.EnsureExists(_paths.ConfigDirectory);
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogError(exception, "The configuration folder could not be created.");
                return Error(StoreErrorKind.WriteFailed, "The configuration folder could not be created: " + exception.Message);
            }

            using CrossProcessFileLock? fileLock = await CrossProcessFileLock.AcquireAsync(file, LockTimeout, cancellationToken).ConfigureAwait(false);
            if (fileLock is null)
            {
                return Error(StoreErrorKind.WriteFailed, "The drive document is locked by another process.");
            }

            // What is on disk now decides what must be preserved, also when another process wrote it.
            ParsedDocument? onDisk = null;
            bool diskUsable = false;
            try
            {
                byte[]? bytes = await AtomicFile.ReadAsync(file, AtomicFile.MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
                if (bytes is not null)
                {
                    ParseOutcome parsed = Parse(bytes);
                    if (parsed.Error is { Kind: StoreErrorKind.SchemaTooNew } tooNew)
                    {
                        _logger.LogWarning("The drive document was written by a newer build (schema {Version}); it is not overwritten.", tooNew.FoundSchemaVersion);
                        return tooNew;
                    }

                    onDisk = parsed.Document;
                    diskUsable = onDisk is not null;
                }
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogWarning(exception, "The drive document could not be read before it is replaced; its last good copy is kept.");
            }

            JsonObject root = BuildDocument(drives, onDisk);
            byte[] content = StoreJson.ToBytes(root);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await AtomicFile.WriteAsync(file, _paths.GetTemporaryFile(file), _paths.GetBackupFile(file), content, diskUsable, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogError(exception, "The drive document could not be written; the stored drives stay as they were.");
                return Error(StoreErrorKind.WriteFailed, exception.Message);
            }

            _listedIds.UnionWith(ids);
            _logger.LogDebug("Stored {Count} drive definitions.", drives.Count);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Releases the store's synchronisation object.</summary>
    public void Dispose() => _gate.Dispose();

    private JsonObject BuildDocument(IReadOnlyList<DriveDefinition> drives, ParsedDocument? onDisk)
    {
        var newer = new Dictionary<Guid, JsonNode>();
        foreach (RawEntry entry in onDisk?.Preserved ?? [])
        {
            if (entry is { IsNewer: true, Id: { } id, Node: { } node })
            {
                newer.TryAdd(id, node);
            }
        }

        var array = new JsonArray();
        var written = new HashSet<Guid>();
        foreach (DriveDefinition drive in drives)
        {
            if (newer.TryGetValue(drive.Id, out JsonNode? raw))
            {
                // A newer build's definition is written back exactly as that build stored it.
                array.Add(raw.DeepClone());
            }
            else
            {
                array.Add(JsonSerializer.SerializeToNode(drive with { SchemaVersion = _schema.CurrentVersion }, StoreJson.Options));
            }

            written.Add(drive.Id);
        }

        foreach (RawEntry entry in onDisk?.Preserved ?? [])
        {
            if (entry.Id is { } id)
            {
                if (written.Contains(id))
                {
                    continue;
                }

                if (entry.IsNewer && _listedIds.Contains(id))
                {
                    continue; // listed to the caller, who left it out: removed
                }
            }

            array.Add(entry.Node?.DeepClone());
        }

        var root = new JsonObject();
        StoreJson.SetSchemaVersion(root, _schema.CurrentVersion);
        root[DrivesProperty] = array;
        return root;
    }

    private DriveStoreLoadResult Remember(ParsedDocument document, StoreLoadSource source, StoreError? error)
    {
        foreach (DriveDefinition drive in document.Drives)
        {
            _listedIds.Add(drive.Id);
        }

        if (document.Migrated.Count > 0)
        {
            _logger.LogInformation("{Count} drive definitions were migrated to schema version {Version}.", document.Migrated.Count, _schema.CurrentVersion);
        }

        return new DriveStoreLoadResult
        {
            Drives = document.Drives,
            MigratedIds = document.Migrated,
            NewerSchemaIds = document.Newer,
            Source = source,
            Error = error,
        };
    }

    private async Task<CrossProcessFileLock?> TryLockForReadAsync(string file, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.GetDirectoryName(file)))
        {
            return null;
        }

        CrossProcessFileLock? fileLock = await CrossProcessFileLock.AcquireAsync(file, LockTimeout, cancellationToken).ConfigureAwait(false);
        if (fileLock is null)
        {
            // Every write renames a complete file into place, so an unlocked read still sees a whole document.
            _logger.LogWarning("The drive document stayed locked by another process; reading it without the lock.");
        }

        return fileLock;
    }

    private async Task<ReadOutcome> ReadDocumentAsync(string path, CancellationToken cancellationToken)
    {
        byte[]? bytes;
        try
        {
            bytes = await AtomicFile.ReadAsync(path, AtomicFile.MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            return new ReadOutcome(null, Error(StoreErrorKind.Unreadable, exception.Message, path));
        }

        if (bytes is null)
        {
            return new ReadOutcome(null, null);
        }

        ParseOutcome parsed = Parse(bytes);
        return new ReadOutcome(parsed.Document, parsed.Error is null ? null : parsed.Error with { FilePath = path });
    }

    private ParseOutcome Parse(byte[] bytes)
    {
        JsonObject root;
        try
        {
            root = StoreJson.ParseObject(bytes);
        }
        catch (JsonException exception)
        {
            return new ParseOutcome(null, Error(StoreErrorKind.Unreadable, "The document is not valid JSON: " + exception.Message));
        }

        int? version = StoreJson.GetSchemaVersion(root);
        if (version is null)
        {
            return new ParseOutcome(null, Error(StoreErrorKind.Unreadable, "The document's schema version is not a number."));
        }

        if (version > _schema.CurrentVersion)
        {
            return new ParseOutcome(null, new StoreError
            {
                Kind = StoreErrorKind.SchemaTooNew,
                Message = string.Create(CultureInfo.InvariantCulture, $"The document has schema version {version}; this build writes {_schema.CurrentVersion}."),
                FoundSchemaVersion = version,
            });
        }

        if (version < _schema.OldestSupportedVersion)
        {
            return new ParseOutcome(null, Error(StoreErrorKind.Unreadable, string.Create(CultureInfo.InvariantCulture, $"The document's schema version {version} is no longer supported.")));
        }

        if (version < _schema.CurrentVersion)
        {
            try
            {
                root = _schema.MigrateForward(root, version.Value, _schema.DocumentSteps);
            }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException or ArgumentException)
            {
                return new ParseOutcome(null, Error(StoreErrorKind.Unreadable, "The document could not be migrated: " + exception.Message));
            }
        }

        JsonNode? drivesNode = root[DrivesProperty];
        if (drivesNode is not null and not JsonArray)
        {
            return new ParseOutcome(null, Error(StoreErrorKind.Unreadable, "The document's drive list is not an array."));
        }

        var document = new ParsedDocument();
        var seen = new HashSet<Guid>();
        int index = -1;
        foreach (JsonNode? element in (JsonArray?)drivesNode ?? [])
        {
            index++;
            ReadEntry(element, index, document, seen);
        }

        return new ParseOutcome(document, null);
    }

    private void ReadEntry(JsonNode? element, int index, ParsedDocument document, HashSet<Guid> seen)
    {
        if (element is not JsonObject entry)
        {
            _logger.LogWarning("Drive entry {Index} is not an object; it is kept as it is and not listed.", index);
            document.Preserved.Add(new RawEntry(null, element?.DeepClone(), IsNewer: false));
            return;
        }

        Guid? id = GetId(entry);
        int? version = StoreJson.GetSchemaVersion(entry);
        if (id is null || version is null || version < _schema.OldestSupportedVersion)
        {
            _logger.LogWarning("Drive entry {Index} cannot be read (id or schema version missing or unsupported); it is kept as it is and not listed.", index);
            document.Preserved.Add(new RawEntry(id, entry.DeepClone(), IsNewer: false));
            return;
        }

        if (seen.Contains(id.Value))
        {
            _logger.LogWarning("Drive entry {Index} repeats the id {DriveId}; the repetition is dropped.", index, id.Value);
            return;
        }

        if (version > _schema.CurrentVersion)
        {
            // Listed as far as this build can read it; written back verbatim by every save.
            JsonNode raw = entry.DeepClone();
            DriveDefinition? newer = TryDeserialize((JsonObject)entry.DeepClone(), index);
            document.Preserved.Add(new RawEntry(id, raw, IsNewer: newer is not null));
            if (newer is not null)
            {
                seen.Add(id.Value);
                document.Drives.Add(newer);
                document.Newer.Add(id.Value);
            }

            return;
        }

        var working = (JsonObject)entry.DeepClone();
        bool migrated = version < _schema.CurrentVersion;
        if (migrated)
        {
            try
            {
                working = _schema.MigrateForward(working, version.Value, _schema.Steps);
            }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException or ArgumentException)
            {
                _logger.LogWarning(exception, "Drive entry {Index} could not be migrated; it is kept as it is and not listed.", index);
                document.Preserved.Add(new RawEntry(id, entry.DeepClone(), IsNewer: false));
                return;
            }
        }

        DriveDefinition? definition = TryDeserialize(working, index);
        if (definition is null)
        {
            document.Preserved.Add(new RawEntry(id, entry.DeepClone(), IsNewer: false));
            return;
        }

        seen.Add(definition.Id);
        document.Drives.Add(definition with { SchemaVersion = _schema.CurrentVersion });
        if (migrated)
        {
            document.Migrated.Add(definition.Id);
        }
    }

    private DriveDefinition? TryDeserialize(JsonObject entry, int index)
    {
        try
        {
            DriveDefinition? definition = entry.Deserialize<DriveDefinition>(StoreJson.Options);
            if (definition is null || definition.Id == Guid.Empty)
            {
                _logger.LogWarning("Drive entry {Index} has no usable id; it is kept as it is and not listed.", index);
                return null;
            }

            return DriveDefinitionNormalizer.Normalize(definition);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
        {
            _logger.LogWarning("Drive entry {Index} cannot be read ({Message}); it is kept as it is and not listed.", index, exception.Message);
            return null;
        }
    }

    private static Guid? GetId(JsonObject entry) =>
        entry.TryGetPropertyValue(nameof(DriveDefinition.Id), out JsonNode? node)
        && node is JsonValue value
        && value.TryGetValue(out string? text)
        && Guid.TryParse(text, out Guid id)
        && id != Guid.Empty
            ? id
            : null;

    private StoreError Error(StoreErrorKind kind, string message, string? path = null) =>
        new() { Kind = kind, Message = message, FilePath = path ?? _paths.DrivesFile };

    private sealed record ReadOutcome(ParsedDocument? Document, StoreError? Error);

    private sealed record ParseOutcome(ParsedDocument? Document, StoreError? Error);

    private sealed record RawEntry(Guid? Id, JsonNode? Node, bool IsNewer);

    private sealed class ParsedDocument
    {
        public List<DriveDefinition> Drives { get; } = [];

        public List<Guid> Migrated { get; } = [];

        public List<Guid> Newer { get; } = [];

        public List<RawEntry> Preserved { get; } = [];
    }
}

using Drivio.Core.Drives;
using Drivio.Core.Settings;

namespace Drivio.Testing.Stores;

/// <summary>
/// An <see cref="IDriveStore"/> that keeps the drive document in memory, with the store's documented
/// behaviour - loading never fails, saves replace the whole list or nothing, entries of a newer schema are
/// written back verbatim - and switches that let a test imitate a damaged or newer document and a failing disk.
/// Thread-safe; calls are serialised.
/// </summary>
public sealed class InMemoryDriveStore : IDriveStore
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly TimeProvider _clock;
    private readonly Dictionary<Guid, DriveDefinition> _newerSchema = [];
    private List<DriveDefinition> _drives = [];
    private List<DriveDefinition>? _backup;
    private StoreErrorKind? _failNextSave;
    private int _saveCount;
    private int _loadCount;

    /// <summary>Creates a store, empty or with the given definitions.</summary>
    /// <param name="drives">The stored definitions; <see langword="null"/> for none.</param>
    /// <param name="clock">The clock <see cref="Delay"/> waits on; <see langword="null"/> for the system clock.</param>
    public InMemoryDriveStore(IEnumerable<DriveDefinition>? drives = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        if (drives is not null)
        {
            _drives = [.. drives];
        }
    }

    /// <summary>The time each call takes before it does anything. Default none.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>
    /// What the next loads find wrong with the document: <see langword="null"/> (the default) for a sound
    /// document; <see cref="StoreErrorKind.Unreadable"/> makes them fall back to the last good copy (or to
    /// an empty list); <see cref="StoreErrorKind.SchemaTooNew"/> makes them return nothing and refuse saves.
    /// </summary>
    public StoreErrorKind? DocumentProblem { get; set; }

    /// <summary>The ids a load reports as migrated forward; cleared by the next successful save.</summary>
    public ISet<Guid> PendingMigrations { get; } = new HashSet<Guid>();

    /// <summary>How many saves were attempted.</summary>
    public int SaveCount => Volatile.Read(ref _saveCount);

    /// <summary>How many loads were made.</summary>
    public int LoadCount => Volatile.Read(ref _loadCount);

    /// <summary>The definitions in force, as last saved; ordered by <see cref="DriveDefinition.Order"/>.</summary>
    public IReadOnlyList<DriveDefinition> Drives
    {
        get
        {
            lock (_newerSchema)
            {
                return [.. _drives.Concat(_newerSchema.Values).OrderBy(drive => drive.Order)];
            }
        }
    }

    /// <summary>Makes the next save fail with <see cref="StoreErrorKind.WriteFailed"/>; the stored list stays as it was.</summary>
    public void FailNextSave()
    {
        lock (_newerSchema)
        {
            _failNextSave = StoreErrorKind.WriteFailed;
        }
    }

    /// <summary>
    /// Stores an entry as a newer build would have written it: listed by every load, reported in
    /// <see cref="DriveStoreLoadResult.NewerSchemaIds"/>, and written back unchanged by every save.
    /// </summary>
    /// <param name="drive">The entry; its schema version should be above <see cref="DriveSchema.CurrentVersion"/>.</param>
    public void AddNewerSchemaEntry(DriveDefinition drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        lock (_newerSchema)
        {
            _drives.RemoveAll(existing => existing.Id == drive.Id);
            _newerSchema[drive.Id] = drive;
        }
    }

    /// <inheritdoc />
    public async ValueTask<DriveStoreLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _loadCount);
            lock (_newerSchema)
            {
                switch (DocumentProblem)
                {
                    case StoreErrorKind.SchemaTooNew:
                        return new DriveStoreLoadResult
                        {
                            Source = StoreLoadSource.Empty,
                            Error = new StoreError
                            {
                                Kind = StoreErrorKind.SchemaTooNew,
                                Message = "The drive document was written by a newer build.",
                                FoundSchemaVersion = DriveSchema.CurrentVersion + 1,
                            },
                        };
                    case StoreErrorKind.Unreadable or StoreErrorKind.WriteFailed:
                        var error = new StoreError { Kind = StoreErrorKind.Unreadable, Message = "The drive document cannot be read." };
                        return _backup is null
                            ? new DriveStoreLoadResult { Source = StoreLoadSource.Empty, Error = error }
                            : new DriveStoreLoadResult { Drives = [.. _backup], Source = StoreLoadSource.Backup, Error = error };
                }

                List<DriveDefinition> all = [.. _drives, .. _newerSchema.Values];
                return new DriveStoreLoadResult
                {
                    Drives = all,
                    MigratedIds = [.. PendingMigrations.Where(id => all.Exists(drive => drive.Id == id))],
                    NewerSchemaIds = [.. _newerSchema.Keys],
                    Source = all.Count == 0 && _backup is null ? StoreLoadSource.Empty : StoreLoadSource.File,
                };
            }
        }
        finally
        {
            _serial.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StoreError?> SaveAsync(IReadOnlyList<DriveDefinition> drives, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(drives);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _saveCount);
            lock (_newerSchema)
            {
                if (DocumentProblem == StoreErrorKind.SchemaTooNew)
                {
                    return new StoreError
                    {
                        Kind = StoreErrorKind.SchemaTooNew,
                        Message = "The drive document on disk is of a newer shape and is not overwritten.",
                        FoundSchemaVersion = DriveSchema.CurrentVersion + 1,
                    };
                }

                if (_failNextSave is { } failure)
                {
                    _failNextSave = null;
                    return new StoreError { Kind = failure, Message = "The drive document could not be written (simulated)." };
                }

                var seen = new HashSet<Guid>();
                foreach (DriveDefinition drive in drives)
                {
                    ArgumentNullException.ThrowIfNull(drive, nameof(drives));
                    if (!seen.Add(drive.Id))
                    {
                        return new StoreError { Kind = StoreErrorKind.WriteFailed, Message = $"The drive id {drive.Id} occurs twice." };
                    }
                }

                // Entries of a newer schema stay as stored, whatever was handed in for their ids.
                List<DriveDefinition> kept = [.. drives.Where(drive => !_newerSchema.ContainsKey(drive.Id))];
                foreach (Guid id in _newerSchema.Keys.Where(id => !seen.Contains(id)).ToArray())
                {
                    _newerSchema.Remove(id);
                }

                _backup = _drives;
                _drives = kept;
                PendingMigrations.Clear();
                DocumentProblem = null;
                return null;
            }
        }
        finally
        {
            _serial.Release();
        }
    }

    private Task WaitAsync(CancellationToken cancellationToken) =>
        Delay > TimeSpan.Zero ? Task.Delay(Delay, _clock, cancellationToken) : Task.CompletedTask;
}

using Drivio.Core.Settings;

namespace Drivio.Testing.Stores;

/// <summary>
/// An <see cref="ISettingsStore"/> that keeps the settings document in memory, with the store's documented
/// behaviour - loading never fails and falls back to the last good copy and then to the defaults, a save
/// replaces the document or nothing - and switches that imitate a damaged, older or newer document and a
/// failing disk. Thread-safe; calls are serialised.
/// </summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private AppSettings? _document;
    private AppSettings? _backup;
    private bool _failNextSave;
    private int _saveCount;
    private int _loadCount;

    /// <summary>Creates a store, empty (first start) or with a stored document.</summary>
    /// <param name="settings">The stored document; <see langword="null"/> when none exists yet.</param>
    /// <param name="clock">The clock <see cref="Delay"/> waits on; <see langword="null"/> for the system clock.</param>
    public InMemorySettingsStore(AppSettings? settings = null, TimeProvider? clock = null)
    {
        _document = settings;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The time each call takes before it does anything. Default none.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>
    /// What the next loads find wrong with the document: <see langword="null"/> (the default) for a sound
    /// document; <see cref="StoreErrorKind.Unreadable"/> makes them fall back to the last good copy or the
    /// defaults; <see cref="StoreErrorKind.SchemaTooNew"/> makes them use the defaults without touching it.
    /// </summary>
    public StoreErrorKind? DocumentProblem { get; set; }

    /// <summary>When set, the next load reports that the document was migrated from this schema version.</summary>
    public int? MigrateFromVersion { get; set; }

    /// <summary>The document in force, as last saved; <see langword="null"/> before the first save.</summary>
    public AppSettings? Document
    {
        get
        {
            lock (_gate)
            {
                return _document;
            }
        }
    }

    /// <summary>The last good copy: the document that was in force before the last save.</summary>
    public AppSettings? Backup
    {
        get
        {
            lock (_gate)
            {
                return _backup;
            }
        }
    }

    /// <summary>How many saves were attempted.</summary>
    public int SaveCount => Volatile.Read(ref _saveCount);

    /// <summary>How many loads were made.</summary>
    public int LoadCount => Volatile.Read(ref _loadCount);

    /// <summary>Makes the next save fail with <see cref="StoreErrorKind.WriteFailed"/>; the document stays as it was.</summary>
    public void FailNextSave()
    {
        lock (_gate)
        {
            _failNextSave = true;
        }
    }

    /// <inheritdoc />
    public async ValueTask<SettingsStoreLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _loadCount);
            lock (_gate)
            {
                switch (DocumentProblem)
                {
                    case StoreErrorKind.SchemaTooNew:
                        return new SettingsStoreLoadResult
                        {
                            Settings = AppSettings.Default,
                            Source = _backup is null ? StoreLoadSource.Empty : StoreLoadSource.Backup,
                            Error = new StoreError
                            {
                                Kind = StoreErrorKind.SchemaTooNew,
                                Message = "The settings document was written by a newer build.",
                                FoundSchemaVersion = SettingsSchema.CurrentVersion + 1,
                            },
                        };
                    case StoreErrorKind.Unreadable or StoreErrorKind.WriteFailed:
                        var error = new StoreError { Kind = StoreErrorKind.Unreadable, Message = "The settings document cannot be read." };
                        return _backup is null
                            ? new SettingsStoreLoadResult { Settings = AppSettings.Default, Source = StoreLoadSource.Empty, Error = error }
                            : new SettingsStoreLoadResult { Settings = _backup, Source = StoreLoadSource.Backup, Error = error };
                }

                if (_document is null)
                {
                    return new SettingsStoreLoadResult { Settings = AppSettings.Default, Source = StoreLoadSource.Empty };
                }

                int? migrated = MigrateFromVersion;
                MigrateFromVersion = null;
                return new SettingsStoreLoadResult
                {
                    Settings = migrated is null ? _document : _document with { SchemaVersion = SettingsSchema.CurrentVersion },
                    Source = StoreLoadSource.File,
                    MigratedFromVersion = migrated,
                };
            }
        }
        finally
        {
            _serial.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StoreError?> SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _saveCount);
            lock (_gate)
            {
                if (_failNextSave)
                {
                    _failNextSave = false;
                    return new StoreError { Kind = StoreErrorKind.WriteFailed, Message = "The settings document could not be written (simulated)." };
                }

                _backup = _document;
                _document = settings;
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

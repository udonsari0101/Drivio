using Drivio.Core.Storage;

namespace Drivio.Providers.SugarSync;

/// <summary>
/// A short-lived copy of the children of recently written folders, for the one question every create,
/// upload, copy and move has to answer before it is sent: is the name free? The service has no lookup by
/// name, so without the copy each write into a folder of n entries costs a listing of n entries.
/// </summary>
/// <remarks>
/// <para>
/// The copy only ever says "free" too optimistically: an item another client added in the last few seconds may
/// be missing, and the write then makes a second item of the same name, which the service allows
/// (<see cref="ProviderCapabilities.DuplicateNames"/>). Every answer "taken" is checked against a fresh listing
/// by the caller before it acts on it. Writes of this provider keep the copy current: new items are added,
/// deleted and moved items are removed from every folder they appear in.
/// </para>
/// <para>
/// Thread-safe. At most <see cref="MaxFolders"/> folders and <see cref="MaxItems"/> entries are kept; expired
/// copies are dropped whenever a new one is stored, and then the oldest goes first.
/// </para>
/// </remarks>
internal sealed class SugarSyncChildIndex
{
    private const int MaxFolders = 16;
    private const int MaxItems = 50_000;

    private readonly TimeProvider _clock;
    private readonly TimeSpan _lifetime;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _folders = new(StringComparer.Ordinal);

    public SugarSyncChildIndex(TimeProvider clock, TimeSpan lifetime)
    {
        _clock = clock;
        _lifetime = lifetime;
    }

    /// <summary>The children of a folder when a copy younger than the lifetime exists; <c>null</c> otherwise.</summary>
    public IReadOnlyList<StorageItem>? TryGet(string folderPath)
    {
        lock (_gate)
        {
            if (!_folders.TryGetValue(folderPath, out Entry? entry))
            {
                return null;
            }

            if (_clock.GetElapsedTime(entry.Stamp) >= _lifetime)
            {
                _folders.Remove(folderPath);
                return null;
            }

            return [.. entry.Items];
        }
    }

    /// <summary>Keeps a fresh listing of a folder.</summary>
    public void Store(string folderPath, IReadOnlyList<StorageItem> items)
    {
        if (items.Count > MaxItems)
        {
            Forget(folderPath);
            return;
        }

        lock (_gate)
        {
            _folders.Remove(folderPath);
            foreach (string expired in _folders.Where(pair => _clock.GetElapsedTime(pair.Value.Stamp) >= _lifetime).Select(pair => pair.Key).ToArray())
            {
                _folders.Remove(expired);
            }

            while (_folders.Count > 0 && (_folders.Count >= MaxFolders || _folders.Values.Sum(entry => entry.Items.Count) + items.Count > MaxItems))
            {
                _folders.Remove(_folders.MinBy(pair => pair.Value.Stamp).Key);
            }

            _folders[folderPath] = new Entry(_clock.GetTimestamp(), [.. items]);
        }
    }

    /// <summary>Records an item this provider just made in a folder.</summary>
    public void Added(string folderPath, StorageItem item)
    {
        string path = SugarSyncHandle.Parse(item.Id).Path;
        lock (_gate)
        {
            if (_folders.TryGetValue(folderPath, out Entry? entry))
            {
                entry.Items.RemoveAll(existing => SugarSyncHandle.Parse(existing.Id).Path == path);
                entry.Items.Add(item);
            }
        }
    }

    /// <summary>Records that an item left its folder (deleted, trashed, moved or renamed): it is removed wherever it is kept.</summary>
    public void Removed(string itemPath)
    {
        lock (_gate)
        {
            foreach (Entry entry in _folders.Values)
            {
                entry.Items.RemoveAll(existing => SugarSyncHandle.Parse(existing.Id).Path == itemPath);
            }

            _folders.Remove(itemPath);
        }
    }

    /// <summary>Forgets a folder's copy.</summary>
    public void Forget(string folderPath)
    {
        lock (_gate)
        {
            _folders.Remove(folderPath);
        }
    }

    private sealed record Entry(long Stamp, List<StorageItem> Items);
}

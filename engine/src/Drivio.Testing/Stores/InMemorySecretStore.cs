using Drivio.Core.Security;

namespace Drivio.Testing.Stores;

/// <summary>
/// An <see cref="ISecretStore"/> in memory, with the store's documented semantics: one map per scope,
/// empty values remove entries, batches apply all or nothing, memory-only scopes forget their values on
/// <see cref="ClearMemory"/>, the application scope is always persistent. What a persistent scope holds is
/// kept in a separate "disk" map, so that a test can see what would have been written. Failures of the
/// protection facility can be simulated. Thread-safe.
/// </summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly object _gate = new();
    private readonly Dictionary<SecretScope, Dictionary<string, string>> _memory = [];
    private readonly Dictionary<SecretScope, Dictionary<string, string>> _disk = [];
    private readonly Dictionary<SecretScope, SecretPersistence> _persistence = [];
    private SecretStoreErrorKind? _failure;
    private int _failuresLeft;

    /// <summary>How many writes (set, batch, delete, scope removal) were carried out.</summary>
    public int WriteCount { get; private set; }

    /// <summary>
    /// Makes the next <paramref name="count"/> calls that touch a persistent scope fail with
    /// <see cref="SecretStoreException"/> of the given kind, changing nothing.
    /// </summary>
    /// <param name="kind">The failure.</param>
    /// <param name="count">How many calls fail; at least 1.</param>
    public void FailNext(SecretStoreErrorKind kind, int count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        lock (_gate)
        {
            _failure = kind;
            _failuresLeft = count;
        }
    }

    /// <summary>What a persistent scope would have on disk; empty for memory-only scopes and scopes without data.</summary>
    /// <param name="scope">The scope.</param>
    /// <returns>A snapshot.</returns>
    public IReadOnlyDictionary<string, string> GetPersisted(SecretScope scope)
    {
        lock (_gate)
        {
            return _disk.TryGetValue(scope, out Dictionary<string, string>? map) ? new Dictionary<string, string>(map, StringComparer.Ordinal) : [];
        }
    }

    /// <summary>Simulates a restart of the engine process: memory-only values vanish, persistent ones are read back.</summary>
    public void SimulateRestart()
    {
        lock (_gate)
        {
            _memory.Clear();
            _persistence.Clear();
            foreach ((SecretScope scope, Dictionary<string, string> map) in _disk)
            {
                _memory[scope] = new Dictionary<string, string>(map, StringComparer.Ordinal);
            }
        }
    }

    /// <inheritdoc />
    public string? Get(SecretScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            ThrowIfFailing(scope);
            return _memory.TryGetValue(scope, out Dictionary<string, string>? map) && map.TryGetValue(key, out string? value) ? value : null;
        }
    }

    /// <inheritdoc />
    public void Set(SecretScope scope, string key, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        SetMany(scope, new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value });
    }

    /// <inheritdoc />
    public void SetMany(SecretScope scope, IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (string key in values.Keys)
        {
            ArgumentException.ThrowIfNullOrEmpty(key, nameof(values));
        }

        lock (_gate)
        {
            ThrowIfFailing(scope);
            Dictionary<string, string> map = MapOf(scope);
            foreach ((string key, string? value) in values)
            {
                if (string.IsNullOrEmpty(value))
                {
                    map.Remove(key);
                }
                else
                {
                    map[key] = value;
                }
            }

            Persist(scope, map);
            WriteCount++;
        }
    }

    /// <inheritdoc />
    public bool Delete(SecretScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            ThrowIfFailing(scope);
            if (!_memory.TryGetValue(scope, out Dictionary<string, string>? map) || !map.Remove(key))
            {
                return false;
            }

            Persist(scope, map);
            WriteCount++;
            return true;
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> GetAll(SecretScope scope)
    {
        lock (_gate)
        {
            ThrowIfFailing(scope);
            return _memory.TryGetValue(scope, out Dictionary<string, string>? map) ? new Dictionary<string, string>(map, StringComparer.Ordinal) : [];
        }
    }

    /// <inheritdoc />
    public IReadOnlySet<string> GetKeys(SecretScope scope)
    {
        lock (_gate)
        {
            ThrowIfFailing(scope);
            return _memory.TryGetValue(scope, out Dictionary<string, string>? map)
                ? new HashSet<string>(map.Keys, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <inheritdoc />
    public bool DeleteScope(SecretScope scope)
    {
        lock (_gate)
        {
            ThrowIfFailing(scope);
            bool held = (_memory.TryGetValue(scope, out Dictionary<string, string>? map) && map.Count > 0) || _disk.ContainsKey(scope);
            _memory.Remove(scope);
            _disk.Remove(scope);
            _persistence.Remove(scope);
            WriteCount++;
            return held;
        }
    }

    /// <inheritdoc />
    public SecretPersistence GetPersistence(SecretScope scope)
    {
        lock (_gate)
        {
            return _persistence.GetValueOrDefault(scope, SecretPersistence.Persistent);
        }
    }

    /// <inheritdoc />
    public void SetPersistence(SecretScope scope, SecretPersistence persistence)
    {
        if (scope.Kind == SecretScopeKind.Application && persistence != SecretPersistence.Persistent)
        {
            throw new ArgumentException("The application scope is always persistent.", nameof(persistence));
        }

        lock (_gate)
        {
            ThrowIfFailing(scope);
            _persistence[scope] = persistence;
            if (persistence == SecretPersistence.MemoryOnly)
            {
                _disk.Remove(scope);
            }
            else
            {
                Persist(scope, MapOf(scope));
            }
        }
    }

    /// <inheritdoc />
    public void ClearMemory(SecretScope scope)
    {
        lock (_gate)
        {
            if (_persistence.GetValueOrDefault(scope, SecretPersistence.Persistent) == SecretPersistence.MemoryOnly)
            {
                _memory.Remove(scope);
            }
        }
    }

    private Dictionary<string, string> MapOf(SecretScope scope)
    {
        if (!_memory.TryGetValue(scope, out Dictionary<string, string>? map))
        {
            map = new Dictionary<string, string>(StringComparer.Ordinal);
            _memory[scope] = map;
        }

        return map;
    }

    private void Persist(SecretScope scope, Dictionary<string, string> map)
    {
        if (_persistence.GetValueOrDefault(scope, SecretPersistence.Persistent) != SecretPersistence.Persistent)
        {
            return;
        }

        if (map.Count == 0)
        {
            _disk.Remove(scope);
        }
        else
        {
            _disk[scope] = new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
    }

    private void ThrowIfFailing(SecretScope scope)
    {
        if (_failure is not { } kind || _persistence.GetValueOrDefault(scope, SecretPersistence.Persistent) != SecretPersistence.Persistent)
        {
            return;
        }

        if (--_failuresLeft <= 0)
        {
            _failure = null;
        }

        throw new SecretStoreException(kind, scope, $"The secret store failed for {scope} (simulated {kind}).");
    }
}

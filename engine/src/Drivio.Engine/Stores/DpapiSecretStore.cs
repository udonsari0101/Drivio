using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;
using Drivio.Core.Security;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Stores;

/// <summary>
/// The secret store of the current Windows user: one file per scope below <c>secrets\</c>
/// (<see cref="IAppPaths.GetSecretFile"/>), protected with the Windows Data Protection API for the current
/// user and a fixed application entropy, plus a copy in the memory of the engine process.
/// </summary>
/// <remarks>
/// <para><b>File.</b> The protected bytes of a UTF-8 JSON object that names its format, its version, the
/// scope it belongs to and the map of values. A file that was copied under the name of another scope, written
/// for another user or machine, or damaged cannot be read: reads throw <see cref="SecretStoreException"/>
/// (<see cref="SecretStoreErrorKind.ProtectionFailed"/> or <see cref="SecretStoreErrorKind.Corrupted"/>). A
/// write to such a scope starts the scope afresh and keeps the unreadable file beside it with the suffix
/// <see cref="UnreadableSuffix"/>, so that new credentials can always be stored and nothing is destroyed.</para>
/// <para><b>Persistence.</b> Persistent scopes are written before a call returns (temporary file, flushed,
/// renamed over the scope's file). Memory-only scopes ("sign in on each connection") are never written; their
/// values vanish with <see cref="ClearMemory"/> or the process. The secrets folder is created for the current
/// user only (<see cref="PrivateDirectory"/>).</para>
/// <para><b>Threading and logging.</b> All members are thread-safe and synchronous; they touch memory and
/// small local files only. Keys and scopes may be logged, values never are.</para>
/// </remarks>
public sealed class DpapiSecretStore : ISecretStore
{
    /// <summary>The suffix of a scope file that could not be read and was set aside by a write.</summary>
    public const string UnreadableSuffix = ".unreadable";

    private const string FormatId = "drivio.secrets";
    private const int FormatVersion = 1;
    private const int MaxFileBytes = 4 * 1024 * 1024;

    /// <summary>The application entropy mixed into every protection: binds the files to this product.</summary>
    internal static ReadOnlySpan<byte> ApplicationEntropy => "Drivio.SecretStore/1"u8;

    private readonly IAppPaths _paths;
    private readonly ILogger _logger;
    private readonly byte[] _entropy;
    private readonly Lock _sync = new();
    private readonly Dictionary<SecretScope, ScopeState> _scopes = [];

    /// <summary>Creates the store over the secrets folder of a path layout.</summary>
    /// <param name="paths">The path layout; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    public DpapiSecretStore(IAppPaths paths, ILoggerFactory loggerFactory)
        : this(paths, loggerFactory, ApplicationEntropy)
    {
    }

    /// <summary>Creates the store with another entropy (tests: proving that the entropy binds the files).</summary>
    internal DpapiSecretStore(IAppPaths paths, ILoggerFactory loggerFactory, ReadOnlySpan<byte> entropy)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _paths = paths;
        _logger = loggerFactory.CreateLogger<DpapiSecretStore>();
        _entropy = entropy.ToArray();
    }

    /// <inheritdoc />
    public string? Get(SecretScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_sync)
        {
            return Load(scope).TryGetValue(key, out string? value) ? value : null;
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

        lock (_sync)
        {
            ScopeState state = GetState(scope);
            Dictionary<string, string> next = LoadForWrite(scope, state, out bool setAside);
            bool changed = false;
            foreach (KeyValuePair<string, string?> pair in values)
            {
                if (string.IsNullOrEmpty(pair.Value))
                {
                    changed |= next.Remove(pair.Key);
                }
                else if (!next.TryGetValue(pair.Key, out string? existing) || !string.Equals(existing, pair.Value, StringComparison.Ordinal))
                {
                    next[pair.Key] = pair.Value;
                    changed = true;
                }
            }

            if (changed || setAside)
            {
                Persist(scope, state, next, setAside);
            }

            state.Values = next;
        }
    }

    /// <inheritdoc />
    public bool Delete(SecretScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_sync)
        {
            if (!Load(scope).ContainsKey(key))
            {
                return false;
            }
        }

        SetMany(scope, new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = null });
        return true;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> GetAll(SecretScope scope)
    {
        lock (_sync)
        {
            return Load(scope).ToFrozenDictionary(StringComparer.Ordinal);
        }
    }

    /// <inheritdoc />
    public IReadOnlySet<string> GetKeys(SecretScope scope)
    {
        lock (_sync)
        {
            return Load(scope).Keys.ToFrozenSet(StringComparer.Ordinal);
        }
    }

    /// <inheritdoc />
    public bool DeleteScope(SecretScope scope)
    {
        lock (_sync)
        {
            bool held = _scopes.Remove(scope, out ScopeState? state) && state.Values is { Count: > 0 };
            string file = _paths.GetSecretFile(scope);
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    held = true;
                }

                AtomicFile.TryDelete(file + UnreadableSuffix);
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file of the scope could not be deleted.", exception);
            }

            _logger.LogInformation("Deleted the secrets of {Scope}.", scope);
            return held;
        }
    }

    /// <inheritdoc />
    public SecretPersistence GetPersistence(SecretScope scope)
    {
        lock (_sync)
        {
            return _scopes.TryGetValue(scope, out ScopeState? state) ? state.Persistence : SecretPersistence.Persistent;
        }
    }

    /// <inheritdoc />
    public void SetPersistence(SecretScope scope, SecretPersistence persistence)
    {
        if (!Enum.IsDefined(persistence))
        {
            throw new ArgumentOutOfRangeException(nameof(persistence));
        }

        if (scope.Kind == SecretScopeKind.Application && persistence != SecretPersistence.Persistent)
        {
            throw new ArgumentException("The application's secrets are always persistent.", nameof(persistence));
        }

        lock (_sync)
        {
            ScopeState state = GetState(scope);
            if (state.Persistence == persistence)
            {
                return;
            }

            if (persistence == SecretPersistence.MemoryOnly)
            {
                // Keep what is stored in memory for the running connection, then remove the file.
                Dictionary<string, string> values;
                try
                {
                    values = Load(scope);
                }
                catch (SecretStoreException exception)
                {
                    _logger.LogWarning("The stored secrets of {Scope} could not be read before it became memory-only ({Kind}); they are dropped.", scope, exception.Kind);
                    values = new Dictionary<string, string>(StringComparer.Ordinal);
                }

                DeleteFile(scope);
                state.Values = values;
                state.Persistence = SecretPersistence.MemoryOnly;
            }
            else
            {
                Dictionary<string, string> values = state.Values ?? new Dictionary<string, string>(StringComparer.Ordinal);
                state.Persistence = SecretPersistence.Persistent;
                if (values.Count > 0)
                {
                    Persist(scope, state, values, setAside: false);
                }

                state.Values = values;
            }

            _logger.LogDebug("The secrets of {Scope} are now {Persistence}.", scope, persistence);
        }
    }

    /// <inheritdoc />
    public void ClearMemory(SecretScope scope)
    {
        lock (_sync)
        {
            if (_scopes.TryGetValue(scope, out ScopeState? state) && state.Persistence == SecretPersistence.MemoryOnly)
            {
                state.Values = new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }
    }

    private ScopeState GetState(SecretScope scope)
    {
        if (!_scopes.TryGetValue(scope, out ScopeState? state))
        {
            state = new ScopeState();
            _scopes[scope] = state;
        }

        return state;
    }

    /// <summary>The values of a scope, read from its file on first use. Throws when the file cannot be read.</summary>
    private Dictionary<string, string> Load(SecretScope scope)
    {
        ScopeState state = GetState(scope);
        if (state.Values is null)
        {
            state.Values = state.Persistence == SecretPersistence.MemoryOnly
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : ReadFile(scope);
        }

        return state.Values;
    }

    /// <summary>A copy of the values to change; for a scope whose file cannot be decoded, an empty map and the instruction to set the file aside.</summary>
    private Dictionary<string, string> LoadForWrite(SecretScope scope, ScopeState state, out bool setAside)
    {
        setAside = false;
        try
        {
            return new Dictionary<string, string>(Load(scope), StringComparer.Ordinal);
        }
        catch (SecretStoreException exception) when (exception.Kind is SecretStoreErrorKind.Corrupted or SecretStoreErrorKind.ProtectionFailed)
        {
            _logger.LogWarning("The stored secrets of {Scope} cannot be read ({Kind}); the scope starts afresh and the old file is kept aside.", scope, exception.Kind);
            setAside = true;
            state.Values = null;
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private Dictionary<string, string> ReadFile(SecretScope scope)
    {
        string file = _paths.GetSecretFile(scope);
        byte[]? protectedBytes;
        try
        {
            protectedBytes = AtomicFile.Read(file, MaxFileBytes);
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file of the scope could not be read.", exception);
        }

        if (protectedBytes is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        byte[] plain;
        try
        {
            plain = UserSecretProtection.Unprotect(_paths.SecretsDirectory, protectedBytes, _entropy);
        }
        catch (CryptographicException exception)
        {
            throw Failure(SecretStoreErrorKind.ProtectionFailed, scope, "The secret file of the scope is protected for another user, machine or application.", exception);
        }
        catch (PlatformNotSupportedException exception)
        {
            throw Failure(SecretStoreErrorKind.ProtectionUnavailable, scope, "User secret protection is unavailable.", exception);
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            throw Failure(SecretStoreErrorKind.ProtectionUnavailable, scope, "The private key for the secret store is unavailable.", exception);
        }

        try
        {
            SecretFile? content = JsonSerializer.Deserialize<SecretFile>(plain, StoreJson.Options);
            if (content is null
                || !string.Equals(content.Format, FormatId, StringComparison.Ordinal)
                || content.Version != FormatVersion
                || !string.Equals(content.Scope, scope.ToString(), StringComparison.Ordinal))
            {
                throw Failure(SecretStoreErrorKind.Corrupted, scope, "The secret file does not belong to this scope or has an unknown format.");
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in content.Values ?? [])
            {
                if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                {
                    values[pair.Key] = pair.Value;
                }
            }

            return values;
        }
        catch (JsonException exception)
        {
            throw Failure(SecretStoreErrorKind.Corrupted, scope, "The secret file of the scope cannot be decoded.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private void Persist(SecretScope scope, ScopeState state, Dictionary<string, string> values, bool setAside)
    {
        if (state.Persistence == SecretPersistence.MemoryOnly)
        {
            return;
        }

        string file = _paths.GetSecretFile(scope);
        try
        {
            PrivateDirectory.EnsureExists(_paths.SecretsDirectory);
            if (setAside && File.Exists(file))
            {
                File.Move(file, file + UnreadableSuffix, overwrite: true);
            }

            if (values.Count == 0)
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                return;
            }
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file of the scope could not be written.", exception);
        }

        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
            new SecretFile { Format = FormatId, Version = FormatVersion, Scope = scope.ToString(), Values = values },
            StoreJson.Options);
        byte[] protectedBytes;
        try
        {
            protectedBytes = UserSecretProtection.Protect(_paths.SecretsDirectory, plain, _entropy);
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException
            || FileErrors.IsFileSystemException(exception))
        {
            throw Failure(SecretStoreErrorKind.ProtectionUnavailable, scope, "The platform could not protect the secrets.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        try
        {
            AtomicFile.Write(file, file + AppPathLayout.TemporarySuffix, protectedBytes);
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file of the scope could not be written.", exception);
        }
    }

    private void DeleteFile(SecretScope scope)
    {
        string file = _paths.GetSecretFile(scope);
        try
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file of the scope could not be deleted.", exception);
        }
    }

    private SecretStoreException Failure(SecretStoreErrorKind kind, SecretScope scope, string message, Exception? inner = null)
    {
        _logger.LogWarning(inner, "Secret store failure for {Scope}: {Kind}.", scope, kind);
        return new SecretStoreException(kind, scope, message, inner);
    }

    private sealed class ScopeState
    {
        /// <summary>The values; <see langword="null"/> until read from the file.</summary>
        public Dictionary<string, string>? Values { get; set; }

        public SecretPersistence Persistence { get; set; } = SecretPersistence.Persistent;
    }

    private sealed record SecretFile
    {
        public string Format { get; init; } = string.Empty;

        public int Version { get; init; }

        public string Scope { get; init; } = string.Empty;

        public Dictionary<string, string>? Values { get; init; }
    }
}

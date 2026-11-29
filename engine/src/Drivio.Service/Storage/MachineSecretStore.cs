using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;
using Drivio.Core.Security;

namespace Drivio.Service.Storage;

/// <summary>
/// The secret store of one owner's public drives inside the service: one protected file per scope below the
/// owner's workspace (<see cref="IAppPaths.GetSecretFile"/>), protected for the machine by an
/// <see cref="ISecretProtector"/>, in a folder only the operating system and the administrators can open.
/// </summary>
/// <remarks>
/// Implements the contract of <see cref="ISecretStore"/>: values are cached in memory once read; a write
/// returns when the new file replaced the old one (written beside it, then renamed over it); scopes of drives
/// with "sign in on each connection" are kept in memory only. Nothing read or written is ever logged.
/// </remarks>
public sealed class MachineSecretStore : ISecretStore
{
    private const string FormatId = "drivio.service.secrets";
    private const int FormatVersion = 1;

    private readonly IAppPaths _paths;
    private readonly ISecretProtector _protector;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<SecretScope, ScopeState> _scopes = [];

    /// <summary>Creates the store.</summary>
    /// <param name="paths">The owner's workspace layout.</param>
    /// <param name="protector">The protection of the files.</param>
    /// <param name="logger">The logger.</param>
    public MachineSecretStore(IAppPaths paths, ISecretProtector protector, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(logger);
        _paths = paths;
        _protector = protector;
        _logger = logger;
    }

    /// <inheritdoc />
    public string? Get(SecretScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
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
        lock (_gate)
        {
            ScopeState state = GetState(scope);
            var updated = new Dictionary<string, string>(LoadForWrite(scope), StringComparer.Ordinal);
            bool changed = false;
            foreach ((string key, string? value) in values)
            {
                ArgumentException.ThrowIfNullOrEmpty(key, nameof(values));
                if (string.IsNullOrEmpty(value))
                {
                    changed |= updated.Remove(key);
                }
                else if (!updated.TryGetValue(key, out string? existing) || !string.Equals(existing, value, StringComparison.Ordinal))
                {
                    updated[key] = value;
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }

            if (state.Persistence == SecretPersistence.Persistent)
            {
                Persist(scope, updated);
            }

            state.Values = updated;
        }
    }

    /// <inheritdoc />
    public bool Delete(SecretScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (!Load(scope).ContainsKey(key))
            {
                return false;
            }

            SetMany(scope, new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = null });
            return true;
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> GetAll(SecretScope scope)
    {
        lock (_gate)
        {
            return new Dictionary<string, string>(Load(scope), StringComparer.Ordinal);
        }
    }

    /// <inheritdoc />
    public IReadOnlySet<string> GetKeys(SecretScope scope)
    {
        lock (_gate)
        {
            return new HashSet<string>(Load(scope).Keys, StringComparer.Ordinal);
        }
    }

    /// <inheritdoc />
    public bool DeleteScope(SecretScope scope)
    {
        lock (_gate)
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
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file cannot be deleted.", exception);
            }

            return held;
        }
    }

    /// <inheritdoc />
    public SecretPersistence GetPersistence(SecretScope scope)
    {
        lock (_gate)
        {
            return _scopes.TryGetValue(scope, out ScopeState? state) ? state.Persistence : SecretPersistence.Persistent;
        }
    }

    /// <inheritdoc />
    public void SetPersistence(SecretScope scope, SecretPersistence persistence)
    {
        if (scope.Kind == SecretScopeKind.Application && persistence != SecretPersistence.Persistent)
        {
            throw new ArgumentException("The application's secrets are always kept on disk.", nameof(persistence));
        }

        lock (_gate)
        {
            ScopeState state = GetState(scope);
            if (state.Persistence == persistence)
            {
                return;
            }

            if (persistence == SecretPersistence.MemoryOnly)
            {
                Load(scope);
                string file = _paths.GetSecretFile(scope);
                try
                {
                    File.Delete(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file cannot be deleted.", exception);
                }
            }
            else if (state.Values is { Count: > 0 } values)
            {
                Persist(scope, values);
            }

            state.Persistence = persistence;
        }
    }

    /// <inheritdoc />
    public void ClearMemory(SecretScope scope)
    {
        lock (_gate)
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

    private Dictionary<string, string> Load(SecretScope scope)
    {
        ScopeState state = GetState(scope);
        if (state.Values is { } values)
        {
            return values;
        }

        state.Values = state.Persistence == SecretPersistence.Persistent ? ReadFile(scope) : new Dictionary<string, string>(StringComparer.Ordinal);
        return state.Values;
    }

    /// <summary>
    /// Loads a scope for a change. A file that cannot be decoded or unprotected is set aside (renamed with
    /// <c>.unreadable</c>) and the scope starts afresh, so that the user can store new credentials.
    /// </summary>
    private Dictionary<string, string> LoadForWrite(SecretScope scope)
    {
        try
        {
            return Load(scope);
        }
        catch (SecretStoreException exception) when (exception.Kind is SecretStoreErrorKind.Corrupted or SecretStoreErrorKind.ProtectionFailed)
        {
            string file = _paths.GetSecretFile(scope);
            try
            {
                File.Move(file, file + ".unreadable", overwrite: true);
            }
            catch (Exception moveFailure) when (moveFailure is IOException or UnauthorizedAccessException)
            {
                throw Failure(SecretStoreErrorKind.StorageFailed, scope, "An unreadable secret file cannot be set aside.", moveFailure);
            }

            _logger.LogWarning("The stored secrets of {Scope} cannot be read ({Kind}); the scope starts afresh and the old file is kept aside.", scope, exception.Kind);
            ScopeState state = GetState(scope);
            state.Values = new Dictionary<string, string>(StringComparer.Ordinal);
            return state.Values;
        }
    }

    private Dictionary<string, string> ReadFile(SecretScope scope)
    {
        string file = _paths.GetSecretFile(scope);
        byte[] protectedBytes;
        try
        {
            if (!File.Exists(file))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            protectedBytes = File.ReadAllBytes(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file cannot be read.", exception);
        }

        byte[] plain;
        try
        {
            plain = _protector.Unprotect(protectedBytes);
        }
        catch (CryptographicException exception)
        {
            throw Failure(SecretStoreErrorKind.ProtectionFailed, scope, "The secret file was protected on another machine or is damaged.", exception);
        }

        try
        {
            SecretFile? content = JsonSerializer.Deserialize(plain, SecretFileContext.Default.SecretFile);
            if (content is null || content.Format != FormatId || content.Version > FormatVersion
                || !string.Equals(content.Scope, scope.ToString(), StringComparison.Ordinal))
            {
                throw Failure(SecretStoreErrorKind.Corrupted, scope, "The secret file does not belong to this scope or has an unknown format.");
            }

            return new Dictionary<string, string>(content.Values, StringComparer.Ordinal);
        }
        catch (JsonException exception)
        {
            throw Failure(SecretStoreErrorKind.Corrupted, scope, "The secret file cannot be decoded.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private void Persist(SecretScope scope, Dictionary<string, string> values)
    {
        string file = _paths.GetSecretFile(scope);
        if (values.Count == 0)
        {
            try
            {
                File.Delete(file);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file cannot be deleted.", exception);
            }
        }

        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
            new SecretFile { Format = FormatId, Version = FormatVersion, Scope = scope.ToString(), Values = values },
            SecretFileContext.Default.SecretFile);
        byte[] protectedBytes;
        try
        {
            protectedBytes = _protector.Protect(plain);
        }
        catch (CryptographicException exception)
        {
            throw Failure(SecretStoreErrorKind.ProtectionUnavailable, scope, "The data protection facility failed.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        string temporary = file + AppPathLayout.TemporarySuffix;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(protectedBytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            throw Failure(SecretStoreErrorKind.StorageFailed, scope, "The secret file cannot be written.", exception);
        }
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "A temporary secret file could not be removed.");
        }
    }

    private SecretStoreException Failure(SecretStoreErrorKind kind, SecretScope scope, string message, Exception? inner = null)
    {
        _logger.LogWarning(inner, "Secret store failure for {Scope}: {Kind}.", scope, kind);
        return new SecretStoreException(kind, scope, message, inner);
    }

    private sealed class ScopeState
    {
        public SecretPersistence Persistence { get; set; } = SecretPersistence.Persistent;

        public Dictionary<string, string>? Values { get; set; }
    }
}

/// <summary>The content of a secret file before protection.</summary>
internal sealed record SecretFile
{
    public string Format { get; init; } = string.Empty;

    public int Version { get; init; }

    public string Scope { get; init; } = string.Empty;

    public Dictionary<string, string> Values { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>The JSON contract of <see cref="SecretFile"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SecretFile))]
internal sealed partial class SecretFileContext : JsonSerializerContext
{
}

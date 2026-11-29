using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Core.Security;

/// <summary>The two kinds of owner a secret can have.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecretScopeKind>))]
public enum SecretScopeKind
{
    /// <summary>The application itself: proxy password, secrets of application registrations, the lock's PIN verifier and state.</summary>
    Application = 0,

    /// <summary>One drive: passwords, keys, tokens, saved sessions, the password of the drive's own proxy.</summary>
    Drive = 1,
}

/// <summary>
/// Names the owner of a set of secrets: the application, or one drive by its id. Every drive has its own
/// secret map that shares nothing with any other drive.
/// </summary>
public readonly record struct SecretScope
{
    private SecretScope(SecretScopeKind kind, Guid driveId)
    {
        Kind = kind;
        DriveId = driveId;
    }

    /// <summary>The kind of owner. The default value of the type is the application scope.</summary>
    public SecretScopeKind Kind { get; }

    /// <summary>The drive for <see cref="SecretScopeKind.Drive"/>; <see cref="Guid.Empty"/> for the application scope.</summary>
    public Guid DriveId { get; }

    /// <summary>The application's scope.</summary>
    public static SecretScope Application => default;

    /// <summary>The scope of one drive.</summary>
    /// <param name="driveId">The drive's id; must not be <see cref="Guid.Empty"/>.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentException"><paramref name="driveId"/> is <see cref="Guid.Empty"/>.</exception>
    public static SecretScope ForDrive(Guid driveId)
    {
        if (driveId == Guid.Empty)
        {
            throw new ArgumentException("A drive scope needs a drive id.", nameof(driveId));
        }

        return new SecretScope(SecretScopeKind.Drive, driveId);
    }

    /// <summary>Returns <c>application</c> or <c>drive:</c> followed by the id; safe to log.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        Kind == SecretScopeKind.Drive ? "drive:" + DriveId.ToString("D") : "application";
}

/// <summary>Where the secrets of a scope are kept.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecretPersistence>))]
public enum SecretPersistence
{
    /// <summary>
    /// On disk, protected for the current Windows user, and in memory. The default. A value is safe from a
    /// crash of the process when the call that stored it returns.
    /// </summary>
    Persistent = 0,

    /// <summary>
    /// In the memory of the engine process only - the mode of drives with "sign in on each connection".
    /// Nothing is ever written; the values vanish when the drive disconnects
    /// (<see cref="ISecretStore.ClearMemory"/>) and when the process ends.
    /// </summary>
    MemoryOnly = 1,
}

/// <summary>Why the secret store could not carry out a call.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecretStoreErrorKind>))]
public enum SecretStoreErrorKind
{
    /// <summary>A failure without a more specific kind.</summary>
    Unknown = 0,

    /// <summary>The protection facility of Windows is not usable for this user (no profile loaded, facility disabled).</summary>
    ProtectionUnavailable = 1,

    /// <summary>Protecting or unprotecting a value failed although the facility is present (the protected data belongs to another user or machine).</summary>
    ProtectionFailed = 2,

    /// <summary>The stored data of the scope cannot be decoded.</summary>
    Corrupted = 3,

    /// <summary>The store's files cannot be read or written (access rights, disk full, file in use).</summary>
    StorageFailed = 4,
}

/// <summary>A failure of the secret store. The message never contains a secret value.</summary>
public sealed class SecretStoreException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="kind">The category.</param>
    /// <param name="scope">The scope the call was about.</param>
    /// <param name="message">Diagnostic text without secret values.</param>
    /// <param name="innerException">The underlying failure, when there is one.</param>
    public SecretStoreException(SecretStoreErrorKind kind, SecretScope scope, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Scope = scope;
    }

    /// <summary>The category.</summary>
    public SecretStoreErrorKind Kind { get; }

    /// <summary>The scope the failing call was about.</summary>
    public SecretScope Scope { get; }

    /// <summary>The string key of the user-visible text for <see cref="Kind"/> (<see cref="SecurityStringKeys.SecretStore"/>).</summary>
    [JsonIgnore]
    public string MessageKey => SecurityStringKeys.SecretStoreError(Kind);
}

/// <summary>
/// The protected store of everything confidential: one secret map per drive, and one for the application.
/// Drive definitions and application settings never contain a secret; they only refer to keys of this store.
/// </summary>
/// <remarks>
/// <para><b>Model.</b> A scope holds a map from key to text value. Keys are compared ordinally and are not
/// secret; values are opaque and never empty (storing <see langword="null"/> or an empty text removes the
/// entry). A drive's keys are the keys of its secret form fields, the well-known keys of
/// <see cref="ProviderSecretKeys"/> and those of <see cref="DriveSecretKeys"/>; the application's keys are
/// those of <see cref="AppSecretKeys"/>.</para>
/// <para><b>Protection.</b> Persistent scopes are stored per Windows user, one protected file per scope,
/// readable only by that user on that machine. The engine process owns the store; no other process reads
/// the files, and no interface of the engine hands a stored value back to the user interface.</para>
/// <para><b>Threading.</b> All members are thread-safe and synchronous: they touch only memory and small
/// local files. A write returns once the value is safe from a crash of the process (persistent scopes).</para>
/// <para><b>Errors.</b> Members throw <see cref="ArgumentNullException"/> for <see langword="null"/> keys
/// and <see cref="SecretStoreException"/> when the store cannot read or write a persistent scope. Reads of
/// a scope that has no data return "nothing" and do not throw.</para>
/// <para><b>Logging.</b> Nothing read from or written to the store may be logged; keys and scopes may.</para>
/// </remarks>
public interface ISecretStore
{
    /// <summary>Returns one value.</summary>
    /// <param name="scope">The owner.</param>
    /// <param name="key">The key; must not be <see langword="null"/>.</param>
    /// <returns>The value, or <see langword="null"/> when the scope has no entry with that key.</returns>
    string? Get(SecretScope scope, string key);

    /// <summary>Stores, replaces or removes one value.</summary>
    /// <param name="scope">The owner.</param>
    /// <param name="key">The key; must not be <see langword="null"/> or empty.</param>
    /// <param name="value">The value; <see langword="null"/> or empty removes the entry.</param>
    void Set(SecretScope scope, string key, string? value);

    /// <summary>
    /// Applies several changes to one scope as a unit: either all of them are in force afterwards or, when
    /// the store fails, none.
    /// </summary>
    /// <param name="scope">The owner.</param>
    /// <param name="values">Key and new value of each entry to change; a <see langword="null"/> or empty value removes the entry. Must not be <see langword="null"/>. Keys not mentioned stay as they are.</param>
    void SetMany(SecretScope scope, IReadOnlyDictionary<string, string?> values);

    /// <summary>Removes one value.</summary>
    /// <param name="scope">The owner.</param>
    /// <param name="key">The key; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when an entry existed and was removed.</returns>
    bool Delete(SecretScope scope, string key);

    /// <summary>
    /// Returns a copy of the whole map of a scope. For the engine only (connecting, configuration export
    /// with credentials); the result must not leave the engine process unprotected.
    /// </summary>
    /// <param name="scope">The owner.</param>
    /// <returns>A snapshot; empty when the scope has no data. Never <see langword="null"/>.</returns>
    IReadOnlyDictionary<string, string> GetAll(SecretScope scope);

    /// <summary>
    /// Returns the keys of a scope without the values - what a form needs to know which secret boxes may
    /// stay empty ("keep the stored value").
    /// </summary>
    /// <param name="scope">The owner.</param>
    /// <returns>A snapshot of the keys that have a value; empty when the scope has no data.</returns>
    IReadOnlySet<string> GetKeys(SecretScope scope);

    /// <summary>
    /// Removes everything a scope holds, in memory and on disk, and forgets its persistence mode. Called when
    /// a drive is removed.
    /// </summary>
    /// <param name="scope">The owner. Clearing the application scope removes the PIN verifier too and is reserved for a full reset.</param>
    /// <returns><see langword="true"/> when the scope held anything.</returns>
    bool DeleteScope(SecretScope scope);

    /// <summary>Returns where the secrets of a scope are kept.</summary>
    /// <param name="scope">The owner.</param>
    /// <returns>The mode; <see cref="SecretPersistence.Persistent"/> for a scope that was never configured.</returns>
    SecretPersistence GetPersistence(SecretScope scope);

    /// <summary>Changes where the secrets of a scope are kept.</summary>
    /// <remarks>
    /// To <see cref="SecretPersistence.MemoryOnly"/>: the scope's file is deleted; values currently in
    /// memory stay until <see cref="ClearMemory"/>. To <see cref="SecretPersistence.Persistent"/>: the
    /// values currently in memory are written. The mode itself is remembered for the life of the process;
    /// the engine sets it from the drive's "sign in on each connection" option whenever it loads or
    /// changes a drive. The application scope is always persistent; asking otherwise throws
    /// <see cref="ArgumentException"/>.
    /// </remarks>
    /// <param name="scope">The owner.</param>
    /// <param name="persistence">The new mode.</param>
    void SetPersistence(SecretScope scope, SecretPersistence persistence);

    /// <summary>
    /// Drops the values a <see cref="SecretPersistence.MemoryOnly"/> scope holds in memory. Called when such a
    /// drive disconnects, so that the next connection asks for the credentials again. Does nothing for a
    /// persistent scope.
    /// </summary>
    /// <param name="scope">The owner.</param>
    void ClearMemory(SecretScope scope);

    /// <summary>
    /// Returns the view of one scope that provider code works with. The view is live: it reads and writes
    /// through to this store and honours the scope's persistence mode at the time of each call.
    /// </summary>
    /// <param name="scope">The owner.</param>
    /// <returns>An accessor bound to the scope; cheap to create, safe to keep.</returns>
    ISecretAccessor GetAccessor(SecretScope scope) => new ScopedSecretAccessor(this, scope);
}

/// <summary>
/// The <see cref="ISecretAccessor"/> of one scope of an <see cref="ISecretStore"/>: a thin, stateless
/// adapter that forwards every call. Thread-safe when the store is.
/// </summary>
public sealed class ScopedSecretAccessor : ISecretAccessor
{
    private readonly ISecretStore _store;

    /// <summary>Creates the adapter.</summary>
    /// <param name="store">The store; must not be <see langword="null"/>.</param>
    /// <param name="scope">The scope every call is forwarded with.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    public ScopedSecretAccessor(ISecretStore store, SecretScope scope)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        Scope = scope;
    }

    /// <summary>The scope this accessor is bound to.</summary>
    public SecretScope Scope { get; }

    /// <inheritdoc />
    public string? Get(string key) => _store.Get(Scope, key);

    /// <inheritdoc />
    public void Set(string key, string? value) => _store.Set(Scope, key, value);

    /// <inheritdoc />
    /// <remarks>Forwarded to <see cref="ISecretStore.SetMany"/>, which writes the entries as one change.</remarks>
    public void SetMany(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _store.SetMany(Scope, values);
    }
}

/// <summary>Convenience members over <see cref="ISecretStore"/>.</summary>
public static class SecretStoreExtensions
{
    /// <summary>The accessor of one drive's secrets.</summary>
    /// <param name="store">The store; must not be <see langword="null"/>.</param>
    /// <param name="driveId">The drive; must not be <see cref="Guid.Empty"/>.</param>
    /// <returns>The accessor.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    public static ISecretAccessor GetDriveSecrets(this ISecretStore store, Guid driveId)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.GetAccessor(SecretScope.ForDrive(driveId));
    }

    /// <summary>The accessor of the application's secrets.</summary>
    /// <param name="store">The store; must not be <see langword="null"/>.</param>
    /// <returns>The accessor.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    public static ISecretAccessor GetApplicationSecrets(this ISecretStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.GetAccessor(SecretScope.Application);
    }

    /// <summary>
    /// Sets the persistence mode of a drive's scope from its "sign in on each connection" option.
    /// </summary>
    /// <param name="store">The store; must not be <see langword="null"/>.</param>
    /// <param name="driveId">The drive; must not be <see cref="Guid.Empty"/>.</param>
    /// <param name="signInOnEachConnection">The drive's option: <see langword="true"/> selects <see cref="SecretPersistence.MemoryOnly"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    public static void ApplyDrivePersistence(this ISecretStore store, Guid driveId, bool signInOnEachConnection)
    {
        ArgumentNullException.ThrowIfNull(store);
        store.SetPersistence(
            SecretScope.ForDrive(driveId),
            signInOnEachConnection ? SecretPersistence.MemoryOnly : SecretPersistence.Persistent);
    }

    /// <summary>
    /// Reads the secret values of one application registration, keyed by field key - the second argument of
    /// <c>ApplicationRegistration.ToProviderSettings</c>.
    /// </summary>
    /// <param name="store">The store; must not be <see langword="null"/>.</param>
    /// <param name="applicationKey">The registration's key (<see cref="ApplicationKeys"/>); must not be <see langword="null"/>.</param>
    /// <returns>The stored secret fields of that registration; empty when there are none.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static IReadOnlyDictionary<string, string> GetApplicationRegistrationSecrets(this ISecretStore store, string applicationKey)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(applicationKey);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in store.GetAll(SecretScope.Application))
        {
            if (AppSecretKeys.TryParseApplication(pair.Key, out string? key, out string? fieldKey)
                && string.Equals(key, applicationKey, StringComparison.Ordinal))
            {
                result[fieldKey] = pair.Value;
            }
        }

        return result;
    }
}

/// <summary>
/// Well-known keys of a drive's secret map that are neither form-field keys nor keys of
/// <see cref="ProviderSecretKeys"/>.
/// </summary>
public static class DriveSecretKeys
{
    /// <summary>The password of the drive's own proxy.</summary>
    public const string ProxyPassword = ProxyEndpoint.PasswordSecretKey;

    /// <summary>The private key (text) of the drive's own SSH tunnel proxy.</summary>
    public const string ProxyPrivateKey = ProxyEndpoint.PrivateKeySecretKey;

    /// <summary>The passphrase of <see cref="ProxyPrivateKey"/>.</summary>
    public const string ProxyKeyPassphrase = ProxyEndpoint.KeyPassphraseSecretKey;

    /// <summary>The imported WireGuard client configuration, including its private key.</summary>
    public const string WireGuardConfiguration = "vpn.wireguard";
}

/// <summary>The keys of the application's secret map.</summary>
public static class AppSecretKeys
{
    /// <summary>The password of the application's proxy.</summary>
    public const string ProxyPassword = ProxyEndpoint.PasswordSecretKey;

    /// <summary>The private key (text) of the application's SSH tunnel proxy.</summary>
    public const string ProxyPrivateKey = ProxyEndpoint.PrivateKeySecretKey;

    /// <summary>The passphrase of <see cref="ProxyPrivateKey"/>.</summary>
    public const string ProxyKeyPassphrase = ProxyEndpoint.KeyPassphraseSecretKey;

    /// <summary>The PIN verifier of the application lock (<see cref="PinVerifier"/> as JSON). Managed only by the lock.</summary>
    public const string LockPinVerifier = "lock.pin";

    /// <summary>The persisted state of the application lock (<see cref="AppLockRecord"/> as JSON). Managed only by the lock.</summary>
    public const string LockState = "lock.state";

    /// <summary>Prefix of the keys of application-registration secrets; see <see cref="ForApplication"/>.</summary>
    public const string ApplicationPrefix = "application.";

    /// <summary>The key of one secret field of an application registration.</summary>
    /// <param name="applicationKey">The registration's key (<see cref="ApplicationKeys"/>); letters, digits and hyphens.</param>
    /// <param name="fieldKey">The field's key (<see cref="ApplicationFieldKeys"/>).</param>
    /// <returns><c>application.</c> + registration key + <c>.</c> + field key, for example <c>application.google.clientSecret</c>.</returns>
    /// <exception cref="ArgumentException">An argument is <see langword="null"/> or empty, or the registration key contains a full stop.</exception>
    public static string ForApplication(string applicationKey, string fieldKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationKey);
        ArgumentException.ThrowIfNullOrEmpty(fieldKey);
        if (applicationKey.Contains('.'))
        {
            throw new ArgumentException("A registration key must not contain a full stop.", nameof(applicationKey));
        }

        return ApplicationPrefix + applicationKey + "." + fieldKey;
    }

    /// <summary>Splits a key produced by <see cref="ForApplication"/>.</summary>
    /// <param name="secretKey">The key to test; <see langword="null"/> gives <see langword="false"/>.</param>
    /// <param name="applicationKey">The registration key when the method returns <see langword="true"/>.</param>
    /// <param name="fieldKey">The field key when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the key has the form of an application-registration secret.</returns>
    public static bool TryParseApplication(
        string? secretKey, [NotNullWhen(true)] out string? applicationKey, [NotNullWhen(true)] out string? fieldKey)
    {
        applicationKey = null;
        fieldKey = null;
        if (secretKey is null || !secretKey.StartsWith(ApplicationPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        int separator = secretKey.IndexOf('.', ApplicationPrefix.Length);
        if (separator <= ApplicationPrefix.Length || separator == secretKey.Length - 1)
        {
            return false;
        }

        applicationKey = secretKey[ApplicationPrefix.Length..separator];
        fieldKey = secretKey[(separator + 1)..];
        return true;
    }

    /// <summary>Tells whether a key belongs to the application lock and may only be changed by it.</summary>
    /// <param name="secretKey">The key.</param>
    /// <returns><see langword="true"/> for <see cref="LockPinVerifier"/> and <see cref="LockState"/>.</returns>
    public static bool IsLockKey(string? secretKey) =>
        string.Equals(secretKey, LockPinVerifier, StringComparison.Ordinal)
        || string.Equals(secretKey, LockState, StringComparison.Ordinal);
}

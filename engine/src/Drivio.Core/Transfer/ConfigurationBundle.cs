using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Core.Transfer;

/// <summary>What a configuration bundle contains.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<BundleContents>))]
public enum BundleContents
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>The drive definitions, with mount options, advanced options and provider settings.</summary>
    Drives = 1 << 0,

    /// <summary>The application settings (everything except the lock settings).</summary>
    Settings = 1 << 1,

    /// <summary>Credentials: the secrets of the drives and of the application. Only in a password-protected bundle.</summary>
    Secrets = 1 << 2,
}

/// <summary>
/// The constants of the configuration bundle format: this product's own file for carrying drives and
/// settings from one installation to another.
/// </summary>
/// <remarks>
/// <para><b>File.</b> One UTF-8 JSON document (no byte-order mark) holding a <see cref="ConfigurationBundle"/>.
/// Members are written under their C# names; enumerations as member names; times as ISO 8601 with offset;
/// byte strings as Base64. Unknown members are ignored by a reader. Conventional file extension
/// <see cref="FileExtension"/>.</para>
/// <para><b>Plain bundle.</b> <see cref="ConfigurationBundle.Protection"/> is absent and
/// <see cref="ConfigurationBundle.Payload"/> holds the content in clear text. A plain bundle never contains
/// secrets.</para>
/// <para><b>Protected bundle.</b> <see cref="ConfigurationBundle.Payload"/> is absent.
/// <see cref="ConfigurationBundle.ProtectedPayload"/> is the Base64 of <c>ciphertext || tag</c>, where the
/// plaintext is the UTF-8 JSON of a <see cref="BundlePayload"/>. The key is derived from the password with
/// <see cref="KdfPbkdf2Sha256"/>: PBKDF2 with HMAC-SHA-256 over the UTF-8 bytes of the password in Unicode
/// normalisation form C, the bundle's random salt (<see cref="SaltLengthBytes"/> bytes) and iteration count,
/// producing <see cref="KeyLengthBytes"/> bytes. The cipher is <see cref="CipherAes256Gcm"/>: AES-256 in
/// Galois/Counter mode with a random nonce of <see cref="NonceLengthBytes"/> bytes and a tag of
/// <see cref="TagLengthBytes"/> bytes; the associated data is the UTF-8 text returned by
/// <see cref="GetAssociatedData"/>, which binds the header to the ciphertext. A wrong password and a
/// damaged file are indistinguishable: both fail the tag check. Every export uses a fresh salt and nonce.</para>
/// <para>Both primitives are part of the .NET base class library; the format needs no other dependency.</para>
/// </remarks>
public static class BundleFormat
{
    /// <summary>The value of <see cref="ConfigurationBundle.Format"/> that identifies a bundle.</summary>
    public const string FormatId = "drivio.configuration";

    /// <summary>The format version this build writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The oldest format version this build reads.</summary>
    public const int OldestSupportedVersion = 1;

    /// <summary>The conventional file extension, with the leading full stop.</summary>
    public const string FileExtension = ".driviocfg";

    /// <summary>Largest bundle a reader accepts, in bytes (16 MiB). Larger input is refused before it is parsed.</summary>
    public const int MaxFileSizeBytes = 16 * 1024 * 1024;

    /// <summary>Name of the key derivation described in the type remarks.</summary>
    public const string KdfPbkdf2Sha256 = "PBKDF2-HMAC-SHA256";

    /// <summary>The iteration count new bundles are written with: 600,000.</summary>
    public const int DefaultKdfIterations = 600_000;

    /// <summary>The smallest iteration count a reader accepts.</summary>
    public const int MinKdfIterations = 100_000;

    /// <summary>The largest iteration count a reader accepts (guards against a file that would stall the import).</summary>
    public const int MaxKdfIterations = 10_000_000;

    /// <summary>Length of the salt in bytes.</summary>
    public const int SaltLengthBytes = 16;

    /// <summary>Name of the cipher described in the type remarks.</summary>
    public const string CipherAes256Gcm = "AES-256-GCM";

    /// <summary>Length of the derived key in bytes.</summary>
    public const int KeyLengthBytes = 32;

    /// <summary>Length of the nonce in bytes.</summary>
    public const int NonceLengthBytes = 12;

    /// <summary>Length of the authentication tag in bytes.</summary>
    public const int TagLengthBytes = 16;

    /// <summary>Shortest accepted export password, in characters. Own choice.</summary>
    public const int MinPasswordLength = 8;

    /// <summary>Longest accepted export password, in characters. Own choice.</summary>
    public const int MaxPasswordLength = 256;

    /// <summary>
    /// The associated data of a protected bundle: the header members that must not be changed without
    /// invalidating the ciphertext, joined by line feeds in a fixed order.
    /// </summary>
    /// <param name="bundle">The bundle; must not be <see langword="null"/> and must have <see cref="ConfigurationBundle.Protection"/>.</param>
    /// <returns>
    /// The text <c>format \n version \n contents (numeric) \n kdf \n iterations \n salt \n cipher \n nonce</c>
    /// with numbers in invariant decimal notation and salt and nonce as they appear in the file. Its UTF-8
    /// bytes are the associated data.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="bundle"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The bundle has no protection parameters.</exception>
    public static string GetAssociatedData(ConfigurationBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        BundleProtection protection = bundle.Protection
            ?? throw new ArgumentException("The bundle is not protected.", nameof(bundle));

        return string.Join(
            '\n',
            bundle.Format,
            bundle.FormatVersion.ToString(CultureInfo.InvariantCulture),
            ((int)bundle.Contents).ToString(CultureInfo.InvariantCulture),
            protection.Kdf,
            protection.Iterations.ToString(CultureInfo.InvariantCulture),
            protection.Salt,
            protection.Cipher,
            protection.Nonce);
    }

    /// <summary>Suggests a file name for an export.</summary>
    /// <param name="createdUtc">The export time.</param>
    /// <returns><c>Drivio-</c> + the UTC date and time as <c>yyyyMMdd-HHmm</c> + <see cref="FileExtension"/>.</returns>
    public static string SuggestFileName(DateTimeOffset createdUtc) =>
        "Drivio-" + createdUtc.UtcDateTime.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + FileExtension;
}

/// <summary>The password-protection parameters of a bundle. Everything a reader needs besides the password; nothing here is secret.</summary>
public sealed record BundleProtection
{
    /// <summary>Name of the key derivation. Default and only defined value: <see cref="BundleFormat.KdfPbkdf2Sha256"/>.</summary>
    public string Kdf { get; init; } = BundleFormat.KdfPbkdf2Sha256;

    /// <summary>Iteration count of the key derivation, <see cref="BundleFormat.MinKdfIterations"/> to <see cref="BundleFormat.MaxKdfIterations"/>. Default <see cref="BundleFormat.DefaultKdfIterations"/>.</summary>
    public int Iterations { get; init; } = BundleFormat.DefaultKdfIterations;

    /// <summary>The random salt, Base64 of <see cref="BundleFormat.SaltLengthBytes"/> bytes.</summary>
    public required string Salt { get; init; }

    /// <summary>Name of the cipher. Default and only defined value: <see cref="BundleFormat.CipherAes256Gcm"/>.</summary>
    public string Cipher { get; init; } = BundleFormat.CipherAes256Gcm;

    /// <summary>The random nonce, Base64 of <see cref="BundleFormat.NonceLengthBytes"/> bytes.</summary>
    public required string Nonce { get; init; }
}

/// <summary>The secrets of one drive inside a bundle. Confidential.</summary>
public sealed record BundleDriveSecrets
{
    /// <summary>The drive the secrets belong to (the id it has inside the bundle).</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The drive's secret map: key and value of every stored secret. Never <see langword="null"/>.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Names the drive and the number of secrets only.</summary>
    /// <returns>A text without secret values.</returns>
    public override string ToString() => $"BundleDriveSecrets {{ DriveId = {DriveId}, Count = {Values.Count} }}";
}

/// <summary>The content of a bundle: what is in clear text in a plain bundle and encrypted in a protected one.</summary>
public sealed record BundlePayload
{
    /// <summary>The drive definitions, in list order. Never <see langword="null"/>. Definitions never contain secrets.</summary>
    public IReadOnlyList<DriveDefinition> Drives { get; init; } = [];

    /// <summary>
    /// The application settings as prepared by <see cref="BundleRules.PrepareSettingsForExport"/> (lock
    /// settings at their defaults); <see langword="null"/> when settings were not exported.
    /// </summary>
    public AppSettings? Settings { get; init; }

    /// <summary>
    /// The secrets of the drives, at most one entry per drive; empty unless the bundle contains
    /// <see cref="BundleContents.Secrets"/>. Drives with "sign in on each connection" have no entry.
    /// Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<BundleDriveSecrets> DriveSecrets { get; init; } = [];

    /// <summary>
    /// The application's secrets keyed by <see cref="AppSecretKeys"/> (proxy password, secrets of
    /// application registrations); empty unless the bundle contains <see cref="BundleContents.Secrets"/>.
    /// The lock's entries are never exported. Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> ApplicationSecrets { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Names counts only.</summary>
    /// <returns>A text without secret values.</returns>
    public override string ToString() =>
        $"BundlePayload {{ Drives = {Drives.Count}, Settings = {Settings is not null}, DriveSecrets = {DriveSecrets.Count}, ApplicationSecrets = {ApplicationSecrets.Count} }}";
}

/// <summary>The configuration bundle: the root object of the export file. See <see cref="BundleFormat"/> for the encoding.</summary>
public sealed record ConfigurationBundle
{
    /// <summary>The format marker; always <see cref="BundleFormat.FormatId"/>.</summary>
    public string Format { get; init; } = BundleFormat.FormatId;

    /// <summary>The format version the file was written in. Default <see cref="BundleFormat.CurrentVersion"/>.</summary>
    public int FormatVersion { get; init; } = BundleFormat.CurrentVersion;

    /// <summary>When the bundle was written (UTC).</summary>
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>The version of the application that wrote the bundle; informational. <see langword="null"/> when not recorded.</summary>
    public string? ProductVersion { get; init; }

    /// <summary>What the bundle contains. Readable without the password.</summary>
    public BundleContents Contents { get; init; }

    /// <summary>The number of drives in the bundle. Readable without the password, for the import dialog.</summary>
    public int DriveCount { get; init; }

    /// <summary>The protection parameters; <see langword="null"/> for a plain bundle.</summary>
    public BundleProtection? Protection { get; init; }

    /// <summary>The content of a plain bundle; <see langword="null"/> in a protected one.</summary>
    public BundlePayload? Payload { get; init; }

    /// <summary>The encrypted content of a protected bundle (Base64 of ciphertext followed by tag); <see langword="null"/> in a plain one.</summary>
    public string? ProtectedPayload { get; init; }

    /// <summary>True when the content is encrypted and a password is needed to read it.</summary>
    [JsonIgnore]
    public bool IsProtected => Protection is not null;
}

/// <summary>What is wrong with an export password.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PasswordProblem>))]
public enum PasswordProblem
{
    /// <summary>The password is acceptable (or none is needed and none was given).</summary>
    None = 0,

    /// <summary>Credentials are to be included and no password was given.</summary>
    Required = 1,

    /// <summary>Shorter than <see cref="BundleFormat.MinPasswordLength"/>.</summary>
    TooShort = 2,

    /// <summary>Longer than <see cref="BundleFormat.MaxPasswordLength"/>.</summary>
    TooLong = 3,
}

/// <summary>
/// The rules of export and import that need no I/O: what is left out of an export, how imported settings
/// are merged, and the consistency of a bundle's header. Pure and thread-safe.
/// </summary>
public static class BundleRules
{
    /// <summary>Checks the password of an export.</summary>
    /// <param name="password">The password; <see langword="null"/> or empty means "none".</param>
    /// <param name="includeSecrets">Whether credentials are to be included, which makes a password mandatory.</param>
    /// <returns>The problem, or <see cref="PasswordProblem.None"/>.</returns>
    public static PasswordProblem CheckPassword(string? password, bool includeSecrets)
    {
        if (string.IsNullOrEmpty(password))
        {
            return includeSecrets ? PasswordProblem.Required : PasswordProblem.None;
        }

        if (password.Length < BundleFormat.MinPasswordLength)
        {
            return PasswordProblem.TooShort;
        }

        return password.Length > BundleFormat.MaxPasswordLength ? PasswordProblem.TooLong : PasswordProblem.None;
    }

    /// <summary>
    /// Prepares application settings for an export: the lock settings are replaced by their defaults (they
    /// are never exported), and the run-time bookkeeping members (<see cref="AppSettings.Revision"/>,
    /// <see cref="UpdateSettings.LastCheckedUtc"/>) are cleared.
    /// </summary>
    /// <param name="settings">The settings in force; must not be <see langword="null"/>.</param>
    /// <returns>The settings to write into the bundle.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    public static AppSettings PrepareSettingsForExport(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with
        {
            Revision = 0,
            Lock = new LockSettings(),
            Update = settings.Update with { LastCheckedUtc = null, AvailableVersion = null, InstallOnExit = false },
        };
    }

    /// <summary>
    /// Prepares a drive definition for an export: the owner (a security identifier of this machine) is
    /// removed; everything else, including the label alias and the account text, is kept.
    /// </summary>
    /// <param name="definition">The definition; must not be <see langword="null"/>.</param>
    /// <returns>The definition to write into the bundle.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static DriveDefinition PrepareDriveForExport(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition with { OwnerSid = null };
    }

    /// <summary>Selects the application secrets that may be exported: everything except the lock's entries.</summary>
    /// <param name="applicationSecrets">The application's secret map; must not be <see langword="null"/>.</param>
    /// <returns>A new dictionary without <see cref="AppSecretKeys.LockPinVerifier"/> and <see cref="AppSecretKeys.LockState"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="applicationSecrets"/> is <see langword="null"/>.</exception>
    public static IReadOnlyDictionary<string, string> SelectExportableSecrets(IReadOnlyDictionary<string, string> applicationSecrets)
    {
        ArgumentNullException.ThrowIfNull(applicationSecrets);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in applicationSecrets)
        {
            if (!AppSecretKeys.IsLockKey(pair.Key) && !string.IsNullOrEmpty(pair.Value))
            {
                result[pair.Key] = pair.Value;
            }
        }

        return result;
    }

    /// <summary>
    /// Combines imported settings with the settings in force: everything is taken from the import except
    /// the lock settings, the revision and the update bookkeeping, which stay as they are on this machine.
    /// </summary>
    /// <param name="current">The settings in force; must not be <see langword="null"/>.</param>
    /// <param name="imported">The settings from the bundle; must not be <see langword="null"/>.</param>
    /// <returns>The settings to hand to the settings service (which validates them and assigns the next revision).</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static AppSettings MergeImportedSettings(AppSettings current, AppSettings imported)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(imported);
        return imported with
        {
            SchemaVersion = SettingsSchema.CurrentVersion,
            Revision = current.Revision,
            Lock = current.Lock,
            Update = imported.Update with { LastCheckedUtc = current.Update.LastCheckedUtc, AvailableVersion = null, InstallOnExit = false },
        };
    }

    /// <summary>Checks that a bundle's header is consistent, before any password is asked for.</summary>
    /// <remarks>
    /// Rules, in order: the format marker is <see cref="BundleFormat.FormatId"/>
    /// (<see cref="TransferErrorKind.NotABundle"/>); the version is within the supported range
    /// (<see cref="TransferErrorKind.UnsupportedVersion"/>); a protected bundle has an encrypted payload, no
    /// clear payload, known algorithm names, an iteration count in range and salt and nonce of the right
    /// lengths; a plain bundle has a clear payload, no encrypted one and does not claim to contain secrets
    /// (<see cref="TransferErrorKind.Corrupted"/>).
    /// </remarks>
    /// <param name="bundle">The parsed bundle; <see langword="null"/> (the file was not a JSON object) is reported as <see cref="TransferErrorKind.NotABundle"/>.</param>
    /// <returns><see langword="null"/> when the header is consistent; otherwise the first problem.</returns>
    public static TransferError? ValidateHeader(ConfigurationBundle? bundle)
    {
        if (bundle is null || !string.Equals(bundle.Format, BundleFormat.FormatId, StringComparison.Ordinal))
        {
            return TransferError.Create(TransferErrorKind.NotABundle, "The file is not a configuration bundle of this product.");
        }

        if (bundle.FormatVersion < BundleFormat.OldestSupportedVersion || bundle.FormatVersion > BundleFormat.CurrentVersion)
        {
            return TransferError.Create(
                TransferErrorKind.UnsupportedVersion,
                $"Bundle format version {bundle.FormatVersion.ToString(CultureInfo.InvariantCulture)} is not supported.",
                bundle.FormatVersion.ToString(CultureInfo.InvariantCulture),
                BundleFormat.CurrentVersion.ToString(CultureInfo.InvariantCulture));
        }

        if (bundle.Protection is { } protection)
        {
            bool consistent = bundle.Payload is null
                && !string.IsNullOrEmpty(bundle.ProtectedPayload)
                && string.Equals(protection.Kdf, BundleFormat.KdfPbkdf2Sha256, StringComparison.Ordinal)
                && string.Equals(protection.Cipher, BundleFormat.CipherAes256Gcm, StringComparison.Ordinal)
                && protection.Iterations is >= BundleFormat.MinKdfIterations and <= BundleFormat.MaxKdfIterations
                && HasDecodedLength(protection.Salt, BundleFormat.SaltLengthBytes)
                && HasDecodedLength(protection.Nonce, BundleFormat.NonceLengthBytes)
                && bundle.ProtectedPayload.Length >= MinProtectedPayloadCharacters;
            return consistent ? null : TransferError.Create(TransferErrorKind.Corrupted, "The protection header of the bundle is inconsistent.");
        }

        bool plainConsistent = bundle.Payload is not null
            && bundle.ProtectedPayload is null
            && (bundle.Contents & BundleContents.Secrets) == 0
            && bundle.Payload.DriveSecrets.Count == 0
            && bundle.Payload.ApplicationSecrets.Count == 0;
        return plainConsistent ? null : TransferError.Create(TransferErrorKind.Corrupted, "The bundle is plain but its content is inconsistent.");
    }

    /// <summary>Base64 length of the smallest possible encrypted payload: one byte of ciphertext plus the tag.</summary>
    private const int MinProtectedPayloadCharacters = 24;

    private static bool HasDecodedLength(string? base64, int expectedBytes)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > 128)
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[128];
        return Convert.TryFromBase64String(base64, buffer, out int written) && written == expectedBytes;
    }
}

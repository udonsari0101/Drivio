using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Transfer;

namespace Drivio.Core.Hosting;

/// <summary>The processes of the product. Used for log and dump file names, instance names and switch tables.</summary>
/// <remarks>The numeric values are stable.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ProcessRole>))]
public enum ProcessRole
{
    /// <summary>The user interface: main window and notification-area icon.</summary>
    App = 0,

    /// <summary>The per-user background engine that owns the mounts.</summary>
    Host = 1,

    /// <summary>The optional machine-wide service component (public drives, connections before sign-in). A later addition.</summary>
    Service = 2,

    /// <summary>The optional file-manager integration that runs inside the file manager's process. A later addition.</summary>
    ShellIntegration = 3,

    /// <summary>A command-line or test tool of the product.</summary>
    Tool = 4,
}

/// <summary>
/// The names of every folder and file the product keeps on disk, and the rules that build paths from them.
/// Constants only; nothing here touches the file system.
/// </summary>
/// <remarks>
/// <para>Layout below the per-user data root (<c>%LocalAppData%\Drivio</c>, never roaming):</para>
/// <code>
/// config\settings.json            application settings (schema-versioned JSON, no secrets)
/// config\drives.json              drive definitions keyed by id (schema-versioned JSON, no secrets)
/// config\*.json.bak               last good copy of each document
/// config\*.json.tmp               a document while it is being written (renamed over the target when complete)
/// secrets\application.bin         protected secret map of the application
/// secrets\&lt;driveId&gt;.bin          protected secret map of one drive
/// Cache\&lt;driveId&gt;\blocks         downloaded content            (default cache root; the root can be moved by a setting)
/// Cache\&lt;driveId&gt;\staging        changes not uploaded yet, upload journal
/// Cache\&lt;driveId&gt;\local          files kept only locally
/// Cache\&lt;driveId&gt;\index          cache index, optional metadata database
/// logs\drivio-&lt;role&gt;-*.log     one rolling log per process role
/// dumps\drivio-&lt;role&gt;-*.dmp    crash dumps
/// run\&lt;role&gt;.json               instance record of a running process (removed at clean exit)
/// browser\                        profile of the embedded sign-in window
/// </code>
/// <para>Drive ids are written in their 36-character lower-case hyphenated form everywhere.</para>
/// </remarks>
public static class AppPathLayout
{
    /// <summary>Name of the product's folder below the local application-data folder of the Windows user.</summary>
    public const string ProductFolderName = "Drivio";

    /// <summary>Environment variable that replaces the per-user data root (development and tests). An absolute path.</summary>
    public const string DataRootEnvironmentVariable = "DRIVIO_DATA_ROOT";

    /// <summary>Environment variable that enables the installation-independent portable launch mode.</summary>
    public const string PortableModeEnvironmentVariable = "DRIVIO_PORTABLE";

    /// <summary>Returns true when the launcher requested portable mode.</summary>
    public static bool IsPortableMode(string? value) => string.Equals(value?.Trim(), "1", StringComparison.Ordinal);

    /// <summary>Folder of the configuration documents.</summary>
    public const string ConfigFolderName = "config";

    /// <summary>File name of the application settings document.</summary>
    public const string SettingsFileName = "settings.json";

    /// <summary>File name of the drive definitions document.</summary>
    public const string DrivesFileName = "drives.json";

    /// <summary>Folder of the protected secret maps.</summary>
    public const string SecretsFolderName = "secrets";

    /// <summary>File name (without extension) of the application's secret map.</summary>
    public const string ApplicationSecretsName = "application";

    /// <summary>Extension of a protected secret map.</summary>
    public const string SecretFileExtension = ".bin";

    /// <summary>Name of the default cache root below the data root.</summary>
    public const string CacheFolderName = AppCacheSettings.DefaultFolderName;

    /// <summary>Folder of the log files.</summary>
    public const string LogsFolderName = "logs";

    /// <summary>Folder of the crash dumps.</summary>
    public const string CrashDumpsFolderName = "dumps";

    /// <summary>Folder of the instance records of running processes.</summary>
    public const string RuntimeFolderName = "run";

    /// <summary>Folder of the embedded sign-in window's browsing profile.</summary>
    public const string BrowserProfileFolderName = "browser";

    /// <summary>Suffix appended to a document's file name for its last good copy.</summary>
    public const string BackupSuffix = ".bak";

    /// <summary>Suffix appended to a document's file name while it is being written.</summary>
    public const string TemporarySuffix = ".tmp";

    /// <summary>Common prefix of log and dump file names.</summary>
    public const string FileNamePrefix = "drivio-";

    /// <summary>Extension of a log file.</summary>
    public const string LogFileExtension = ".log";

    /// <summary>Extension of a crash dump.</summary>
    public const string CrashDumpExtension = ".dmp";

    /// <summary>Extension of an instance record.</summary>
    public const string InstanceFileExtension = ".json";

    /// <summary>Crash dumps kept per process role before the oldest is deleted: 5.</summary>
    public const int RetainedCrashDumps = 5;

    /// <summary>The lower-case word that stands for a process role in file names: <c>app</c>, <c>host</c>, <c>service</c>, <c>shell</c>, <c>tool</c>.</summary>
    /// <param name="role">The role.</param>
    /// <returns>The word; <c>tool</c> for undefined values.</returns>
    public static string GetRoleName(ProcessRole role) => role switch
    {
        ProcessRole.App => "app",
        ProcessRole.Host => "host",
        ProcessRole.Service => "service",
        ProcessRole.ShellIntegration => "shell",
        _ => "tool",
    };

    /// <summary>The text form of a drive id used in file and folder names: 36 characters, lower case, hyphenated.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The text.</returns>
    public static string FormatDriveId(Guid driveId) => driveId.ToString("D");
}

/// <summary>
/// Where the product keeps its files for the current Windows user. The single source of every path: no
/// component builds a path of its own.
/// </summary>
/// <remarks>
/// <para><b>Purity.</b> Implementations only compute strings; no member creates, probes or reads anything.
/// The component that owns a folder creates it on first use with access for the owning Windows user only
/// (the engine for configuration, secrets, cache and its log; the user interface for its own log, dumps and
/// the browser profile).</para>
/// <para><b>Ownership.</b> Only the engine process reads and writes <see cref="ConfigDirectory"/>,
/// <see cref="SecretsDirectory"/> and the cache. The user interface learns the paths it may show or open
/// (log folder, cache folder) from here and never opens configuration or secret files.</para>
/// <para><b>Form.</b> Every path is absolute, uses backslashes and has no trailing separator. All members
/// are thread-safe and never return <see langword="null"/> unless their summary says so.</para>
/// </remarks>
public interface IAppPaths
{
    /// <summary>The per-user data root: <c>%LocalAppData%\Drivio</c>, or the override given at start.</summary>
    string DataRoot { get; }

    /// <summary>The folder of the configuration documents.</summary>
    string ConfigDirectory { get; }

    /// <summary>The application settings document.</summary>
    string SettingsFile { get; }

    /// <summary>The drive definitions document.</summary>
    string DrivesFile { get; }

    /// <summary>The folder of the protected secret maps.</summary>
    string SecretsDirectory { get; }

    /// <summary>The cache root used when the settings name none.</summary>
    string DefaultCacheRoot { get; }

    /// <summary>The folder of the log files of every process of the product.</summary>
    string LogsDirectory { get; }

    /// <summary>The folder of the crash dumps.</summary>
    string CrashDumpsDirectory { get; }

    /// <summary>The folder of the instance records.</summary>
    string RuntimeDirectory { get; }

    /// <summary>The folder of the embedded sign-in window's browsing profile.</summary>
    string BrowserProfileDirectory { get; }

    /// <summary>The folder the export dialog starts in: the Windows user's documents folder.</summary>
    string DefaultExportDirectory { get; }

    /// <summary>
    /// The machine-wide data root of the optional service component (<c>%ProgramData%\Drivio</c>): public
    /// drives and the list of drives to connect before anybody signs in. <see langword="null"/> when the
    /// component is not part of the installation; the per-user processes never write there.
    /// </summary>
    string? MachineDataRoot { get; }

    /// <summary>The file that holds the protected secret map of a scope.</summary>
    /// <param name="scope">The owner: the application or one drive.</param>
    /// <returns><c>secrets\application.bin</c> or <c>secrets\&lt;driveId&gt;.bin</c> below the data root.</returns>
    string GetSecretFile(SecretScope scope);

    /// <summary>The cache root in force.</summary>
    /// <param name="configuredFolder">The folder from the settings (<see cref="AppCacheSettings.Folder"/>); <see langword="null"/> or blank selects <see cref="DefaultCacheRoot"/>.</param>
    /// <returns>The trimmed configured folder, or the default.</returns>
    string GetCacheRoot(string? configuredFolder);

    /// <summary>The cache folder of one drive below a cache root. Equal to <see cref="CacheSettings.GetDriveDirectory"/> for the same root.</summary>
    /// <param name="cacheRoot">The cache root; must not be <see langword="null"/>.</param>
    /// <param name="driveId">The drive.</param>
    /// <returns>The root joined with the drive id.</returns>
    string GetDriveCacheDirectory(string cacheRoot, Guid driveId);

    /// <summary>
    /// The path template of the rolling log of a process role: <c>logs\drivio-&lt;role&gt;-.log</c>. The log
    /// writer inserts the date and, when a file reaches its size limit, a sequence number before the
    /// extension.
    /// </summary>
    /// <param name="role">The process role.</param>
    /// <returns>The template.</returns>
    string GetLogFile(ProcessRole role);

    /// <summary>The path of a crash dump: <c>dumps\drivio-&lt;role&gt;-&lt;yyyyMMddTHHmmssZ&gt;-&lt;pid&gt;.dmp</c>.</summary>
    /// <param name="role">The process role.</param>
    /// <param name="timestampUtc">When the dump is written.</param>
    /// <param name="processId">The crashing process.</param>
    /// <returns>The path.</returns>
    string GetCrashDumpFile(ProcessRole role, DateTimeOffset timestampUtc, int processId);

    /// <summary>The instance record of a process role: <c>run\&lt;role&gt;[.&lt;instance&gt;].json</c>.</summary>
    /// <param name="role">The process role.</param>
    /// <param name="instance">The instance name given at start (see <see cref="InstanceNames"/>); <see langword="null"/> for the default instance.</param>
    /// <returns>The path.</returns>
    string GetInstanceFile(ProcessRole role, string? instance = null);

    /// <summary>The last good copy of a configuration document.</summary>
    /// <param name="documentFile">The document's path; must not be <see langword="null"/>.</param>
    /// <returns>The path with <see cref="AppPathLayout.BackupSuffix"/> appended.</returns>
    string GetBackupFile(string documentFile);

    /// <summary>The file a configuration document is written to before it replaces the document.</summary>
    /// <param name="documentFile">The document's path; must not be <see langword="null"/>.</param>
    /// <returns>The path with <see cref="AppPathLayout.TemporarySuffix"/> appended.</returns>
    string GetTemporaryFile(string documentFile);

    /// <summary>The file the export dialog proposes: <see cref="DefaultExportDirectory"/> joined with <see cref="BundleFormat.SuggestFileName"/>.</summary>
    /// <param name="createdUtc">The time of the export.</param>
    /// <returns>The path.</returns>
    string GetSuggestedExportFile(DateTimeOffset createdUtc);
}

/// <summary>
/// The default implementation of <see cref="IAppPaths"/>: every path derived from three roots by the rules
/// of <see cref="AppPathLayout"/>. Immutable, serialisable and pure.
/// </summary>
/// <remarks>
/// The engine reports its instance in <c>EngineInfo</c>, so that a user interface that reaches the engine
/// through the control channel shows and opens the same folders even when the data root was overridden.
/// </remarks>
public sealed record AppPaths : IAppPaths
{
    /// <inheritdoc />
    public required string DataRoot { get; init; }

    /// <inheritdoc />
    public required string DefaultExportDirectory { get; init; }

    /// <inheritdoc />
    public string? MachineDataRoot { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public string ConfigDirectory => Path.Combine(DataRoot, AppPathLayout.ConfigFolderName);

    /// <inheritdoc />
    [JsonIgnore]
    public string SettingsFile => Path.Combine(ConfigDirectory, AppPathLayout.SettingsFileName);

    /// <inheritdoc />
    [JsonIgnore]
    public string DrivesFile => Path.Combine(ConfigDirectory, AppPathLayout.DrivesFileName);

    /// <inheritdoc />
    [JsonIgnore]
    public string SecretsDirectory => Path.Combine(DataRoot, AppPathLayout.SecretsFolderName);

    /// <inheritdoc />
    [JsonIgnore]
    public string DefaultCacheRoot => Path.Combine(DataRoot, AppPathLayout.CacheFolderName);

    /// <inheritdoc />
    [JsonIgnore]
    public string LogsDirectory => Path.Combine(DataRoot, AppPathLayout.LogsFolderName);

    /// <inheritdoc />
    [JsonIgnore]
    public string CrashDumpsDirectory => Path.Combine(DataRoot, AppPathLayout.CrashDumpsFolderName);

    /// <inheritdoc />
    [JsonIgnore]
    public string RuntimeDirectory => Path.Combine(DataRoot, AppPathLayout.RuntimeFolderName);

    /// <inheritdoc />
    [JsonIgnore]
    public string BrowserProfileDirectory => Path.Combine(DataRoot, AppPathLayout.BrowserProfileFolderName);

    /// <summary>Creates the paths from their roots.</summary>
    /// <param name="dataRoot">The per-user data root; absolute. A trailing separator is removed.</param>
    /// <param name="defaultExportDirectory">The folder the export dialog starts in; absolute.</param>
    /// <param name="machineDataRoot">The machine-wide root of the optional service component; absolute, or <see langword="null"/> when there is none.</param>
    /// <returns>The paths.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="dataRoot"/> or <paramref name="defaultExportDirectory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A given path is not fully qualified.</exception>
    public static AppPaths Create(string dataRoot, string defaultExportDirectory, string? machineDataRoot = null)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        ArgumentNullException.ThrowIfNull(defaultExportDirectory);

        return new AppPaths
        {
            DataRoot = Normalize(dataRoot, nameof(dataRoot)),
            DefaultExportDirectory = Normalize(defaultExportDirectory, nameof(defaultExportDirectory)),
            MachineDataRoot = machineDataRoot is null ? null : Normalize(machineDataRoot, nameof(machineDataRoot)),
        };
    }

    /// <summary>
    /// Creates the paths of an ordinary installation from the Windows user's well-known folders.
    /// </summary>
    /// <param name="localApplicationData">The user's local application-data folder; absolute.</param>
    /// <param name="documents">The user's documents folder; absolute.</param>
    /// <param name="dataRootOverride">A data root that replaces the default (the start switch or <see cref="AppPathLayout.DataRootEnvironmentVariable"/>); <see langword="null"/> or blank for none.</param>
    /// <param name="commonApplicationData">The machine-wide application-data folder, when the optional service component is installed; otherwise <see langword="null"/>.</param>
    /// <returns>The paths: the data root is the override, or <see cref="AppPathLayout.ProductFolderName"/> below <paramref name="localApplicationData"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="localApplicationData"/> or <paramref name="documents"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A given path is not fully qualified.</exception>
    public static AppPaths ForUser(
        string localApplicationData, string documents, string? dataRootOverride = null, string? commonApplicationData = null)
    {
        ArgumentNullException.ThrowIfNull(localApplicationData);
        ArgumentNullException.ThrowIfNull(documents);

        string dataRoot = string.IsNullOrWhiteSpace(dataRootOverride)
            ? Path.Combine(Normalize(localApplicationData, nameof(localApplicationData)), AppPathLayout.ProductFolderName)
            : dataRootOverride.Trim();
        string? machineRoot = commonApplicationData is null
            ? null
            : Path.Combine(Normalize(commonApplicationData, nameof(commonApplicationData)), AppPathLayout.ProductFolderName);
        return Create(dataRoot, documents, machineRoot);
    }

    /// <inheritdoc />
    public string GetSecretFile(SecretScope scope)
    {
        string name = scope.Kind == SecretScopeKind.Drive
            ? AppPathLayout.FormatDriveId(scope.DriveId)
            : AppPathLayout.ApplicationSecretsName;
        return Path.Combine(SecretsDirectory, name + AppPathLayout.SecretFileExtension);
    }

    /// <inheritdoc />
    public string GetCacheRoot(string? configuredFolder) =>
        string.IsNullOrWhiteSpace(configuredFolder) ? DefaultCacheRoot : TrimSeparators(configuredFolder.Trim());

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="cacheRoot"/> is <see langword="null"/>.</exception>
    public string GetDriveCacheDirectory(string cacheRoot, Guid driveId)
    {
        ArgumentNullException.ThrowIfNull(cacheRoot);
        return Path.Combine(cacheRoot, AppPathLayout.FormatDriveId(driveId));
    }

    /// <inheritdoc />
    public string GetLogFile(ProcessRole role) => Path.Combine(
        LogsDirectory,
        AppPathLayout.FileNamePrefix + AppPathLayout.GetRoleName(role) + "-" + AppPathLayout.LogFileExtension);

    /// <inheritdoc />
    public string GetCrashDumpFile(ProcessRole role, DateTimeOffset timestampUtc, int processId) => Path.Combine(
        CrashDumpsDirectory,
        string.Create(
            CultureInfo.InvariantCulture,
            $"{AppPathLayout.FileNamePrefix}{AppPathLayout.GetRoleName(role)}-{timestampUtc.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{processId}{AppPathLayout.CrashDumpExtension}"));

    /// <inheritdoc />
    public string GetInstanceFile(ProcessRole role, string? instance = null)
    {
        string name = AppPathLayout.GetRoleName(role);
        string? suffix = InstanceNames.NormalizeInstance(instance);
        if (suffix is not null)
        {
            name += "." + suffix;
        }

        return Path.Combine(RuntimeDirectory, name + AppPathLayout.InstanceFileExtension);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="documentFile"/> is <see langword="null"/>.</exception>
    public string GetBackupFile(string documentFile)
    {
        ArgumentNullException.ThrowIfNull(documentFile);
        return documentFile + AppPathLayout.BackupSuffix;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="documentFile"/> is <see langword="null"/>.</exception>
    public string GetTemporaryFile(string documentFile)
    {
        ArgumentNullException.ThrowIfNull(documentFile);
        return documentFile + AppPathLayout.TemporarySuffix;
    }

    /// <inheritdoc />
    public string GetSuggestedExportFile(DateTimeOffset createdUtc) =>
        Path.Combine(DefaultExportDirectory, BundleFormat.SuggestFileName(createdUtc));

    private static string Normalize(string path, string parameterName)
    {
        string trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException("The path must be fully qualified.", parameterName);
        }

        return TrimSeparators(trimmed);
    }

    private static string TrimSeparators(string path)
    {
        string? root = Path.GetPathRoot(path);
        string result = path;
        while (result.Length > (root?.Length ?? 0) && result[^1] is '\\' or '/')
        {
            result = result[..^1];
        }

        return result;
    }
}

/// <summary>
/// What a running process of the product writes into its instance record
/// (<see cref="IAppPaths.GetInstanceFile"/>) at start and removes at a clean exit. It lets the other
/// processes and support tools see who is running without probing; it is never the proof that a process is
/// alive - the control channel is.
/// </summary>
public sealed record InstanceRecord
{
    /// <summary>The role of the process.</summary>
    public required ProcessRole Role { get; init; }

    /// <summary>The Windows process id.</summary>
    public required int ProcessId { get; init; }

    /// <summary>The Windows session the process runs in.</summary>
    public int SessionId { get; init; }

    /// <summary>When the process started (UTC).</summary>
    public DateTimeOffset StartedUtc { get; init; }

    /// <summary>The product version of the process.</summary>
    public string ProductVersion { get; init; } = string.Empty;

    /// <summary>The protocol version the process speaks.</summary>
    public int ProtocolVersion { get; init; }

    /// <summary>The name of the control pipe the process serves (without the <c>\\.\pipe\</c> prefix); <see langword="null"/> for a process that serves none.</summary>
    public string? PipeName { get; init; }

    /// <summary>The engine instance id (changes with every engine start); <see langword="null"/> for a process without an engine.</summary>
    public Guid? EngineInstanceId { get; init; }

    /// <summary>The instance name given at start; <see langword="null"/> for the default instance.</summary>
    public string? Instance { get; init; }
}

/// <summary>
/// The start-up entry of the current Windows user that launches the user interface hidden at sign-in.
/// Constants and a pure formatter; the engine's settings service writes and removes the entry.
/// </summary>
public static class AutostartContract
{
    /// <summary>The name of the value in the per-user "run at sign-in" list of Windows.</summary>
    public const string RunValueName = "Drivio";

    /// <summary>Builds the command line of the start-up entry: the quoted executable followed by the background switch.</summary>
    /// <param name="appExecutablePath">The absolute path of the user-interface executable; must not be <see langword="null"/> or empty.</param>
    /// <returns>For example <c>"C:\Program Files\Drivio\Drivio.App.exe" --background</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="appExecutablePath"/> is <see langword="null"/> or empty.</exception>
    public static string BuildCommandLine(string appExecutablePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(appExecutablePath);
        return CommandLineFormatter.Quote(appExecutablePath) + " " + CommandLineSwitches.Background.Spelling;
    }
}

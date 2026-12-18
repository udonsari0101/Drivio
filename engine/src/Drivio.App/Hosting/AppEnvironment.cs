using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using Drivio.Core.Hosting;

namespace Drivio.App.Hosting;

/// <summary>
/// The facts about this process that every part of the user interface needs and nothing changes while it
/// runs: who and where it runs, its version, and the per-user path layout.
/// </summary>
internal sealed record AppEnvironment
{
    /// <summary>The product name. Not translated.</summary>
    public const string ProductName = "Drivio";

    /// <summary>The security identifier of the Windows user, in text form.</summary>
    public required string UserSid { get; init; }

    /// <summary>The Windows session of this process.</summary>
    public required int SessionId { get; init; }

    /// <summary>The id of this process.</summary>
    public required int ProcessId { get; init; }

    /// <summary>The product version without build metadata (<c>0.1.0</c>).</summary>
    public required string ProductVersion { get; init; }

    /// <summary>The per-user path layout.</summary>
    public required IAppPaths Paths { get; init; }

    /// <summary>The folder of the executable.</summary>
    public required string BaseDirectory { get; init; }

    /// <summary>The instance name of this run (development and tests); <see langword="null"/> for the default instance.</summary>
    public string? Instance { get; init; }

    /// <summary>Whether the process is using an independent portable installation.</summary>
    public bool IsPortable { get; init; }

    /// <summary>Whether this run uses an alternate profile instead of the installed user's data.</summary>
    public bool HasCustomDataRoot { get; init; }

    /// <summary>Gathers the facts for a command line.</summary>
    /// <param name="commandLine">The parsed command line; must be valid.</param>
    /// <param name="instance">The instance name in force (the command line's, or the one the start plan chose).</param>
    /// <param name="isPortable">Whether the process is running in portable mode.</param>
    /// <returns>The environment.</returns>
    public static AppEnvironment Detect(AppCommandLine commandLine, string? instance, bool isPortable = false)
    {
        ArgumentNullException.ThrowIfNull(commandLine);

        string dataRootOverride = commandLine.Common.DataRoot
            ?? Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable)
            ?? string.Empty;
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(documents))
        {
            documents = localData;
        }

        using Process self = Process.GetCurrentProcess();
        return new AppEnvironment
        {
            UserSid = GetUserSid(),
            SessionId = self.SessionId,
            ProcessId = Environment.ProcessId,
            ProductVersion = GetProductVersion(),
            Paths = AppPaths.ForUser(localData, documents, string.IsNullOrWhiteSpace(dataRootOverride) ? null : dataRootOverride),
            BaseDirectory = AppContext.BaseDirectory,
            Instance = instance,
            IsPortable = isPortable,
            HasCustomDataRoot = !string.IsNullOrWhiteSpace(dataRootOverride),
        };
    }

    /// <summary>The product version of this build, without the source-revision suffix.</summary>
    /// <returns>For example <c>0.1.0</c>.</returns>
    public static string GetProductVersion()
    {
        string? informational = typeof(AppEnvironment).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
        {
            return typeof(AppEnvironment).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        int plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? informational[..plus] : informational;
    }

    /// <summary>The single-instance scope of the user interface for this environment.</summary>
    /// <returns>The scope.</returns>
    public SingleInstanceScope GetSingleInstanceScope() => new(ProcessRole.App, UserSid, SessionId, Instance);

    /// <summary>The name of the engine's control pipe for this environment.</summary>
    /// <param name="explicitPipe">The pipe given with <c>--pipe</c>; <see langword="null"/> to use the naming rule.</param>
    /// <returns>The pipe name without prefix.</returns>
    public string GetControlPipeName(string? explicitPipe) =>
        explicitPipe ?? InstanceNames.GetControlPipeName(UserSid, SessionId, Instance);

    /// <summary>The path of the engine executable that ships next to this one.</summary>
    /// <returns>The path; the file may be missing in development layouts.</returns>
    public string GetHostExecutablePath() => Path.Combine(BaseDirectory, "Drivio.Host.exe");

    private static string GetUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? Environment.UserName;
    }
}

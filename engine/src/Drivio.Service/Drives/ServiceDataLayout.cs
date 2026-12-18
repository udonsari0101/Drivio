using System.Security.Principal;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;

namespace Drivio.Service.Drives;

/// <summary>
/// Where the service keeps its data below the machine-wide data root (<c>%ProgramData%\Drivio</c>):
/// <c>owners\&lt;owner SID&gt;\</c> holds one owner's public drives (configuration, protected secrets, cache)
/// with the usual per-engine layout; <c>logs</c> the service's log; <c>run</c> its mount journal. The root is
/// open to the operating system and the administrators only.
/// </summary>
public sealed class ServiceDataLayout
{
    /// <summary>The folder of the owners' workspaces.</summary>
    public const string OwnersFolderName = "owners";

    /// <summary>The file in a workspace that records whose it is.</summary>
    public const string OwnerFileName = "owner.json";

    /// <summary>Creates the layout.</summary>
    /// <param name="root">The machine-wide data root; absolute.</param>
    /// <exception cref="ArgumentException"><paramref name="root"/> is not an absolute path.</exception>
    public ServiceDataLayout(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        if (!Path.IsPathFullyQualified(root))
        {
            throw new ArgumentException("The data root must be an absolute path.", nameof(root));
        }

        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    /// <summary>The machine-wide data root.</summary>
    public string Root { get; }

    /// <summary>The folder of the owners' workspaces.</summary>
    public string OwnersDirectory => Path.Combine(Root, OwnersFolderName);

    /// <summary>The service's log folder.</summary>
    public string LogsDirectory => Path.Combine(Root, AppPathLayout.LogsFolderName);

    /// <summary>The service's run folder (mount journal).</summary>
    public string RuntimeDirectory => Path.Combine(Root, AppPathLayout.RuntimeFolderName);

    /// <summary>The service's log file template.</summary>
    public string LogFileTemplate => Path.Combine(LogsDirectory, AppPathLayout.FileNamePrefix + AppPathLayout.GetRoleName(ProcessRole.Service) + "-" + AppPathLayout.LogFileExtension);

    /// <summary>The default machine-wide data root of this machine.</summary>
    /// <returns><c>%ProgramData%\Drivio</c>.</returns>
    public static string DefaultRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppPathLayout.ProductFolderName);

    /// <summary>The workspace folder of an owner.</summary>
    /// <param name="ownerSid">The owner; must be a valid security identifier in text form.</param>
    /// <returns>The folder.</returns>
    /// <exception cref="ArgumentException"><paramref name="ownerSid"/> is not a security identifier.</exception>
    public string GetWorkspaceDirectory(string ownerSid) => Path.Combine(OwnersDirectory, NormalizeSid(ownerSid));

    /// <summary>The path layout of an owner's workspace, in the form the engine uses.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <returns>The paths: data root = the workspace folder; the machine-wide root = <see cref="Root"/>.</returns>
    public AppPaths GetWorkspacePaths(string ownerSid)
    {
        string workspace = GetWorkspaceDirectory(ownerSid);
        return AppPaths.Create(workspace, workspace, Root);
    }

    /// <summary>Lists the owners that have a workspace.</summary>
    /// <returns>The owners' security identifiers.</returns>
    public IReadOnlyList<string> ListOwners()
    {
        if (!Directory.Exists(OwnersDirectory))
        {
            return [];
        }

        var owners = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(OwnersDirectory))
        {
            string name = Path.GetFileName(directory);
            if (TryNormalizeSid(name, out string? sid) && File.Exists(Path.Combine(directory, OwnerFileName)))
            {
                owners.Add(sid);
            }
        }

        return owners;
    }

    /// <summary>The settings the service applies to an owner's engine: the owner's own, without what belongs to the owner's desktop.</summary>
    /// <param name="settings">The owner's settings document; must not be <see langword="null"/>.</param>
    /// <returns>
    /// The document with the owner's cache location and encryption request intact (the service encrypts with
    /// its own Windows identity after the cache path passes its security check), no application lock,
    /// no start-up entry, no automatic update check, and no language file of the owner's profile.
    /// </returns>
    public static AppSettings SanitizeForService(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with
        {
            General = settings.General with { StartWithWindows = false, OpenFileManagerOnConnect = false, OpenFileManagerOnAutomaticConnect = false },
            Lock = new LockSettings(),
            Update = settings.Update with { CheckAutomatically = false, InstallOnExit = false, AvailableVersion = null },
            Language = settings.Language with { CustomLanguageFile = null },
        };
    }

    /// <summary>Checks and normalises a security identifier in text form.</summary>
    /// <param name="text">The text.</param>
    /// <param name="sid">The normalised form when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> for a valid security identifier.</returns>
    public static bool TryNormalizeSid(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? sid)
    {
        sid = null;
        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith("S-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            sid = new SecurityIdentifier(text).Value;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string NormalizeSid(string ownerSid) =>
        TryNormalizeSid(ownerSid, out string? sid) ? sid : throw new ArgumentException("Not a security identifier.", nameof(ownerSid));
}

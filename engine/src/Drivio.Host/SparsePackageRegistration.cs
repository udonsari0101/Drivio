using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Drivio.Core.Hosting;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace Drivio.Host;

/// <summary>Registers the optional Windows 11 context menu package for the current user.</summary>
internal interface ISparsePackageRegistration
{
    /// <summary>Registers or updates the signed package when one is installed beside the shell DLL.</summary>
    SparsePackageResult Register();

    /// <summary>Removes this user's package registration when it exists.</summary>
    SparsePackageResult Unregister();
}

/// <summary>The result of an optional package operation. A failure never removes the classic menu.</summary>
internal readonly record struct SparsePackageResult(SparsePackageOutcome Outcome, int ErrorCode = 0);

/// <summary>Whether an optional package operation was unavailable, successful, or refused by Windows.</summary>
internal enum SparsePackageOutcome
{
    Unavailable,
    Success,
    Failed,
}

/// <summary>A package registration returned for one verified Windows user.</summary>
internal sealed record InstalledUserSparsePackage(string FullName, string Name, string Publisher, string? ExternalPath);

/// <summary>Enumerates registrations for a specific user without changing deployment state.</summary>
internal interface IUserSparsePackageCatalog
{
    IReadOnlyList<InstalledUserSparsePackage> FindPackagesForUser(string sid);
}

/// <summary>Runs selective package removal for exactly one user and one package full name.</summary>
internal interface IUserSparsePackageRemovalRunner
{
    bool Remove(string sid, string packageFullName);
}

internal sealed class WindowsUserSparsePackageCatalog : IUserSparsePackageCatalog
{
    private readonly PackageManager _manager = new();

    public IReadOnlyList<InstalledUserSparsePackage> FindPackagesForUser(string sid) =>
        [.. _manager.FindPackagesForUser(sid).Select(package => new InstalledUserSparsePackage(
            package.Id.FullName, package.Id.Name, package.Id.Publisher, package.EffectiveExternalPath))];
}

/// <summary>Uses the documented per-SID Appx command from a fixed Windows PowerShell executable.</summary>
internal sealed class PowerShellUserSparsePackageRemovalRunner : IUserSparsePackageRemovalRunner
{
    private const int RemovalTimeoutMilliseconds = 300_000;
    private const string PackageEnvironmentName = "DRIVIO_UNINSTALL_PACKAGE_FULL_NAME";
    private const string SidEnvironmentName = "DRIVIO_UNINSTALL_USER_SID";
    private const string RemovalScript =
        "$ErrorActionPreference = 'Stop'; try { Remove-AppxPackage -Package $env:"
        + PackageEnvironmentName + " -User $env:" + SidEnvironmentName
        + " -Confirm:$false -ErrorAction Stop; exit 0 } catch { exit 1 }";

    public bool Remove(string sid, string packageFullName)
    {
        using var process = new Process { StartInfo = CreateStartInfo(sid, packageFullName) };
        if (!process.Start())
            return false;
        if (process.WaitForExit(RemovalTimeoutMilliseconds))
            return process.ExitCode == 0;

        process.Kill(entireProcessTree: true);
        process.WaitForExit(5_000);
        return false;
    }

    internal static ProcessStartInfo CreateStartInfo(string sid, string packageFullName)
    {
        if (!Regex.IsMatch(sid, @"^S-1-5-21-(?:\d+-){3}\d+$", RegexOptions.CultureInvariant)
            || string.IsNullOrWhiteSpace(packageFullName) || packageFullName.Any(char.IsControl))
        {
            throw new ArgumentException("The user SID or package full name is invalid.");
        }

        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string systemDirectory = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
            ? "Sysnative" : "System32";
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(windowsDirectory, systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = Path.Combine(windowsDirectory, systemDirectory),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(RemovalScript)));
        start.Environment[PackageEnvironmentName] = packageFullName;
        start.Environment[SidEnvironmentName] = sid;
        return start;
    }
}

/// <summary>Used by tests of the legacy Host overload; it never contacts package deployment.</summary>
internal sealed class UnavailableSparsePackageRegistration : ISparsePackageRegistration
{
    public SparsePackageResult Register() => new(SparsePackageOutcome.Unavailable);

    public SparsePackageResult Unregister() => new(SparsePackageOutcome.Unavailable);
}

/// <summary>
/// Uses the signed sparse package in the installed shell folder. Removal compares the product's package name
/// and either its publisher or its exact external installation folder before touching a current-user package.
/// </summary>
internal sealed class SparsePackageRegistration : ISparsePackageRegistration
{
    internal const string PackageName = "Drivio.Shell";
    internal const string PackageFileName = ExplorerIntegrationIdentity.SparsePackageFileName;
    internal const string IdentityFileName = "Drivio.Shell.identity.xml";

    private readonly string _packagePath;
    private readonly string _identityPath;
    private readonly string _externalLocation;

    public SparsePackageRegistration()
        : this(Path.Combine(AppContext.BaseDirectory, "shell", PackageFileName), AppContext.BaseDirectory)
    {
    }

    internal SparsePackageRegistration(string packagePath, string externalLocation)
    {
        _packagePath = Path.GetFullPath(packagePath);
        _identityPath = Path.Combine(Path.GetDirectoryName(_packagePath)!, IdentityFileName);
        _externalLocation = Path.GetFullPath(externalLocation);
    }

    public SparsePackageResult Register()
    {
        if (!CanUsePackage() || !File.Exists(_packagePath))
        {
            return new(SparsePackageOutcome.Unavailable);
        }

        try
        {
            SparsePackageIdentity identity = ReadIdentity(_packagePath);
            var manager = new PackageManager();
            List<Package> installed = CurrentUserPackages(manager, identity);
            if (installed.Any(package => IsSameOrNewerVersion(package, identity.Version)
                && IsExternalLocation(package.EffectiveExternalPath, _externalLocation)))
            {
                return new(SparsePackageOutcome.Success);
            }

            var options = new AddPackageOptions
            {
                ExternalLocationUri = new Uri(EnsureDirectorySeparator(_externalLocation)),
            };
            var addition = manager.AddPackageByUriAsync(new Uri(_packagePath), options).GetAwaiter().GetResult();
            return addition.ExtendedErrorCode is null
                ? new(SparsePackageOutcome.Success)
                : new(SparsePackageOutcome.Failed, addition.ExtendedErrorCode.HResult);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(SparsePackageOutcome.Failed, exception.HResult);
        }
    }

    public SparsePackageResult Unregister()
    {
        if (!CanUsePackage())
        {
            return new(SparsePackageOutcome.Unavailable);
        }

        try
        {
            SparsePackageIdentity? identity = File.Exists(_packagePath) || File.Exists(_identityPath)
                ? ReadIdentityForRemoval(_packagePath, _identityPath)
                : null;
            var manager = new PackageManager();
            foreach (Package package in CurrentInstallationPackages(manager, identity, _externalLocation))
            {
                var removal = manager.RemovePackageAsync(package.Id.FullName).GetAwaiter().GetResult();
                if (removal.ExtendedErrorCode is not null)
                {
                    return new(SparsePackageOutcome.Failed, removal.ExtendedErrorCode.HResult);
                }
            }

            return new(SparsePackageOutcome.Success);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(SparsePackageOutcome.Failed, exception.HResult);
        }
    }

    /// <summary>
    /// Removes this installation's sparse shell package only for profiles that passed cleanup safety checks.
    /// A matching package must have the exact installed name, publisher and external installation path.
    /// The selective Windows command still needs a disposable-VM integration check before it can be verified live.
    /// </summary>
    internal static bool RemoveOwnedPackagesForUsers(IReadOnlyList<string> sids, string installationRoot,
        Action<string> report, Func<string, bool> isLoaded)
    {
        if (!CanUsePackage())
        {
            return true;
        }

        string packagePath = Path.Combine(installationRoot, "shell", PackageFileName);
        string identityPath = Path.Combine(installationRoot, "shell", IdentityFileName);
        if (!File.Exists(packagePath) && !File.Exists(identityPath))
        {
            report("No installed shell package identity was found; other-user package cleanup was skipped.");
            return true;
        }

        SparsePackageIdentity identity = ReadIdentityForRemoval(packagePath, identityPath);
        return RemoveOwnedPackagesForUsers(sids, installationRoot, identity,
            new WindowsUserSparsePackageCatalog(), new PowerShellUserSparsePackageRemovalRunner(), report, isLoaded);
    }

    internal static bool RemoveOwnedPackagesForUsers(IReadOnlyList<string> sids, string installationRoot,
        SparsePackageIdentity identity, IUserSparsePackageCatalog catalog, IUserSparsePackageRemovalRunner runner,
        Action<string> report, Func<string, bool>? isLoaded = null)
    {
        bool complete = true;
        foreach (string sid in sids)
        {
            try
            {
                if (!Regex.IsMatch(sid, @"^S-1-5-21-(?:\d+-){3}\d+$", RegexOptions.CultureInvariant))
                {
                    report("Skipped shell package removal for an invalid user SID.");
                    complete = false;
                    continue;
                }

                if (isLoaded?.Invoke(sid) == true)
                {
                    report("Skipped shell package removal for a newly loaded user profile " + sid + ".");
                    complete = false;
                    continue;
                }

                foreach (InstalledUserSparsePackage package in catalog.FindPackagesForUser(sid))
                {
                    if (!string.Equals(package.Name, identity.Name, StringComparison.Ordinal)
                        || !string.Equals(package.Publisher, identity.Publisher, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!IsInstalledPackageOwnedByThisInstallation(
                        package.Name, package.Publisher, package.ExternalPath, identity, installationRoot))
                    {
                        report("Preserved a shell package with an unverified external installation path for user " + sid + ".");
                        complete = false;
                        continue;
                    }

                    if (isLoaded?.Invoke(sid) == true)
                    {
                        report("Skipped shell package removal for a newly loaded user profile " + sid + ".");
                        complete = false;
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(package.FullName) || package.FullName.Any(char.IsControl)
                        || !runner.Remove(sid, package.FullName))
                    {
                        report("Could not remove this installation's shell package for user " + sid + ".");
                        complete = false;
                        continue;
                    }

                    if (catalog.FindPackagesForUser(sid).Any(remaining =>
                        string.Equals(remaining.FullName, package.FullName, StringComparison.Ordinal)))
                    {
                        report("Shell package registration remained after removal for user " + sid + ".");
                        complete = false;
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                report("Could not inspect or remove shell packages for user " + sid + ": " + exception.Message);
                complete = false;
            }
        }

        return complete;
    }

    internal static bool IsInstalledPackageOwnedByThisInstallation(
        string name, string publisher, string? externalPath, SparsePackageIdentity identity, string installationRoot) =>
        string.Equals(name, identity.Name, StringComparison.Ordinal)
        && string.Equals(publisher, identity.Publisher, StringComparison.Ordinal)
        && IsExternalLocation(externalPath, installationRoot);

    internal static SparsePackageIdentity ReadIdentity(string packagePath)
    {
        using ZipArchive archive = ZipFile.OpenRead(packagePath);
        ZipArchiveEntry manifest = archive.GetEntry("AppxManifest.xml")
            ?? throw new InvalidDataException("The shell package has no AppxManifest.xml.");
        using Stream content = manifest.Open();
        return ParseIdentity(XDocument.Load(content));
    }

    internal static SparsePackageIdentity ReadIdentityForRemoval(string packagePath, string identityPath) =>
        File.Exists(packagePath) ? ReadIdentity(packagePath) : ParseIdentity(XDocument.Load(identityPath));

    private static SparsePackageIdentity ParseIdentity(XDocument document)
    {
        XNamespace ns = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        XElement identity = document.Root?.Element(ns + "Identity")
            ?? throw new InvalidDataException("The shell package has no identity.");
        string? name = (string?)identity.Attribute("Name");
        string? publisher = (string?)identity.Attribute("Publisher");
        string? versionText = (string?)identity.Attribute("Version");
        if (!string.Equals(name, PackageName, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(publisher)
            || !Version.TryParse(versionText, out Version? version)
            || version.Build < 0 || version.Revision < 0)
        {
            throw new InvalidDataException("The shell package identity is invalid.");
        }

        return new SparsePackageIdentity(PackageName, publisher, version);
    }

    private static List<Package> CurrentUserPackages(PackageManager manager, SparsePackageIdentity identity) =>
        [.. manager.FindPackagesForUser("").Where(package =>
            string.Equals(package.Id.Name, identity.Name, StringComparison.Ordinal)
            && string.Equals(package.Id.Publisher, identity.Publisher, StringComparison.Ordinal))];

    private static List<Package> CurrentInstallationPackages(PackageManager manager, SparsePackageIdentity? identity, string externalLocation) =>
        [.. manager.FindPackagesForUser("").Where(package =>
            string.Equals(package.Id.Name, PackageName, StringComparison.Ordinal)
            && (string.Equals(package.Id.Publisher, identity?.Publisher, StringComparison.Ordinal)
                || IsExternalLocation(package.EffectiveExternalPath, externalLocation)))];

    internal static bool IsExternalLocation(string? packagePath, string installationPath)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
            return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(packagePath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(installationPath)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsSameOrNewerVersion(Package package, Version version)
    {
        PackageVersion installed = package.Id.Version;
        return new Version(installed.Major, installed.Minor, installed.Build, installed.Revision) >= version;
    }

    private static string EnsureDirectorySeparator(string path) =>
        Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

    private static bool CanUsePackage() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
}

/// <summary>The name, publisher and version read from the signed package's manifest.</summary>
internal sealed record SparsePackageIdentity(string Name, string Publisher, Version Version);

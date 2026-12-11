using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;
using Drivio.Core.Policy;
using Drivio.Core.Settings;
using Drivio.Engine.Stores;

namespace Drivio.Engine;

/// <summary>
/// Loads the machine policy from <c>%ProgramData%\Drivio\policy.json</c>, a file only administrators can
/// write. Reads only; never writes <c>%ProgramData%</c>. The path is fixed and independent of
/// <see cref="IAppPaths.MachineDataRoot"/> (which is absent when the optional service is not installed), so the
/// policy works without the service.
/// </summary>
/// <remarks>An absent, untrusted or malformed file loads as <see langword="null"/> at startup.
/// A running engine retains its last valid policy when a present replacement is invalid.</remarks>
internal sealed class ProgramDataMachinePolicySource : IMachinePolicySource
{
    /// <summary>The file name of the policy document.</summary>
    public const string FileName = "policy.json";

    private readonly string _path;
    private readonly string _baseDirectory;
    private readonly Func<string, bool> _isAdminWriteOnly;
    private readonly ILogger _logger;

    /// <summary>Creates a source for the real <c>%ProgramData%</c> location.</summary>
    /// <param name="logger">Where warnings about an untrusted or malformed file go; must not be <see langword="null"/>.</param>
    /// <param name="baseDirectory">The directory that holds the product folder; <see langword="null"/> uses <see cref="Environment.SpecialFolder.CommonApplicationData"/>. Tests pass a temporary folder.</param>
    /// <param name="isAdminWriteOnly">The admin-write-only check; <see langword="null"/> uses the real access-control check. Tests pass a fake.</param>
    /// <param name="productDirectory">Overrides the product folder name for a different platform's naming convention.</param>
    public ProgramDataMachinePolicySource(ILogger logger, string? baseDirectory = null, Func<string, bool>? isAdminWriteOnly = null,
        string? productDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        string root = baseDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        _baseDirectory = root;
        _path = Path.Combine(root, productDirectory ?? AppPathLayout.ProductFolderName, FileName);
        if (isAdminWriteOnly is not null)
        {
            _isAdminWriteOnly = isAdminWriteOnly;
        }
        else if (OperatingSystem.IsWindows())
        {
            _isAdminWriteOnly = IsAdminWriteOnly;
        }
        else
        {
            throw new PlatformNotSupportedException("A platform-specific machine policy access check is required.");
        }
    }

    /// <inheritdoc />
    public MachinePolicy? Load() => Read().Policy;

    /// <summary>Reads the policy and reports whether a present document had to be ignored.</summary>
    internal MachinePolicyRead Read()
    {
        if (!File.Exists(_path))
        {
            return new MachinePolicyRead(null, false);
        }

        try
        {
            if (!_isAdminWriteOnly(_path))
            {
                _logger.LogWarning("The machine policy file is writable by non-administrators and is ignored.");
                return new MachinePolicyRead(null, true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The machine policy file's access control could not be read; the file is ignored.");
            return new MachinePolicyRead(null, true);
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(_path);
            ReadOnlySpan<byte> utf8 = bytes.AsSpan();
            if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                utf8 = utf8[3..];
            }

            MachinePolicy? policy = JsonSerializer.Deserialize<MachinePolicy>(utf8, StoreJson.Options);
            if (policy is null || !IsWellFormed(policy))
            {
                _logger.LogWarning("The machine policy file is empty or has invalid values and is ignored.");
                return new MachinePolicyRead(null, true);
            }

            return new MachinePolicyRead(policy, false);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Fail open: a corrupt administrator file must not permanently lock a machine out of adding drives.
            _logger.LogWarning(exception, "The machine policy file could not be read and is ignored.");
            return new MachinePolicyRead(null, true);
        }
    }

    private static bool IsWellFormed(MachinePolicy policy)
    {
        static bool ValidLifetime(int? value) => value is null or >= 0 and <= AppCacheSettings.MaxLifetimeSeconds;
        if (!ValidLifetime(policy.ForceReadCacheLifetimeSeconds)
            || !ValidLifetime(policy.ForceWriteCacheLifetimeSeconds)
            || policy.StorageKinds is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, StorageKindPolicy> entry in policy.StorageKinds)
        {
            StorageKindPolicy? kind = entry.Value;
            if (string.IsNullOrWhiteSpace(entry.Key) || kind is null
                || kind.AddressAllowList is null || kind.PredefinedAddresses is null
                || kind.AddressAllowList.Count > 256 || kind.PredefinedAddresses.Count > 256
                || kind.AddressAllowList.Any(address => string.IsNullOrWhiteSpace(address) || address.Length > 253)
                || kind.PredefinedAddresses.Any(address => string.IsNullOrWhiteSpace(address) || address.Length > 2048)
                || kind.ForceAppearance is { } appearance && !Enum.IsDefined(appearance)
                || kind.ForceScope is { } scope && !Enum.IsDefined(scope))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Watches only this policy path, including creation or removal of its product directory.</summary>
    internal IDisposable? Watch(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (!Directory.Exists(_baseDirectory))
        {
            return null;
        }

        return new PolicyWatch(_baseDirectory, _path, changed, _logger);
    }

    private sealed class PolicyWatch : IDisposable
    {
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private readonly object _gate = new();
        private readonly string _productDirectory;
        private readonly string _policyPath;
        private readonly Action _changed;
        private readonly ILogger _logger;
        private readonly FileSystemWatcher _parent;
        private readonly Timer _productRetry;
        private FileSystemWatcher? _product;
        private bool _disposed;

        public PolicyWatch(string baseDirectory, string policyPath, Action changed, ILogger logger)
        {
            _productDirectory = Path.GetDirectoryName(policyPath)!;
            _policyPath = policyPath;
            _changed = changed;
            _logger = logger;
            _productRetry = new Timer(_ => RetryProductWatch());
            // Watch only direct children of ProgramData to catch creation, replacement or removal of Drivio.
            // The much busier ProgramData subtree is never recursively watched.
            _parent = new FileSystemWatcher(baseDirectory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.Security,
            };
            _parent.Created += OnParentChanged;
            _parent.Deleted += OnParentChanged;
            _parent.Renamed += OnParentRenamed;
            _parent.Error += OnError;
            _parent.EnableRaisingEvents = true;
            RearmProduct();
        }

        private void OnParentChanged(object? _, FileSystemEventArgs e)
        {
            if (!string.Equals(e.FullPath, _productDirectory, PathComparison))
            {
                return;
            }

            RearmProduct();
            _changed();
        }

        private void OnParentRenamed(object? _, RenamedEventArgs e)
        {
            if (string.Equals(e.FullPath, _productDirectory, PathComparison)
                || string.Equals(e.OldFullPath, _productDirectory, PathComparison))
            {
                RearmProduct();
                _changed();
            }
        }

        private void RearmProduct()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _product?.Dispose();
                _product = null;
                if (!Directory.Exists(_productDirectory))
                {
                    _productRetry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    return;
                }

                FileSystemWatcher? watcher = null;
                try
                {
                    watcher = new FileSystemWatcher(_productDirectory, FileName)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Security | NotifyFilters.Size,
                    };
                    watcher.Changed += OnPolicyChanged;
                    watcher.Created += OnPolicyChanged;
                    watcher.Deleted += OnPolicyChanged;
                    watcher.Renamed += OnPolicyRenamed;
                    watcher.Error += OnProductError;
                    watcher.EnableRaisingEvents = true;
                    _product = watcher;
                    _productRetry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    watcher?.Dispose();
                    if (!Directory.Exists(_productDirectory))
                        return;

                    _logger.LogDebug(exception, "The machine policy directory could not be watched; retrying.");
                    ScheduleProductRetry();
                }
            }
        }

        private void OnPolicyChanged(object? _, FileSystemEventArgs e)
        {
            if (string.Equals(e.FullPath, _policyPath, PathComparison))
            {
                _changed();
            }
        }

        private void OnPolicyRenamed(object? _, RenamedEventArgs e)
        {
            if (string.Equals(e.FullPath, _policyPath, PathComparison)
                || string.Equals(e.OldFullPath, _policyPath, PathComparison))
            {
                _changed();
            }
        }

        private void ScheduleProductRetry() =>
            _productRetry.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

        private void RetryProductWatch()
        {
            RearmProduct();
            lock (_gate)
            {
                if (_disposed)
                    return;
            }
            _changed();
        }

        private void OnProductError(object? sender, ErrorEventArgs e)
        {
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(sender, _product))
                    return;
                ScheduleProductRetry();
            }
            _logger.LogWarning(e.GetException(), "The machine policy watcher stopped; restarting it.");
        }

        private void OnError(object? _, ErrorEventArgs e) =>
            _logger.LogWarning(e.GetException(), "The machine policy watcher stopped; refresh machine facts to reload the policy.");

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _parent.Dispose();
                _productRetry.Dispose();
                _product?.Dispose();
                _product = null;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsAdminWriteOnly(string path)
    {
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        FileSecurity security = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);

        // The owner implicitly holds WRITE_DAC and WRITE_OWNER (absent an OWNER RIGHTS ACE), so a non-admin who
        // owns the file could grant write only to administrators in the DACL and still alter it at will. Require
        // the owner itself to be a trusted administrator, not only the DACL's write grants.
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrustedAdmin(owner))
        {
            return false;
        }

        const FileSystemRights ReplaceRights = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.TakeOwnership | FileSystemRights.ChangePermissions
            | (FileSystemRights)0x10000000; // GENERIC_ALL
        const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData
            | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes
            | ReplaceRights | (FileSystemRights)0x40000000; // GENERIC_WRITE

        foreach (AuthorizationRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule is not FileSystemAccessRule { AccessControlType: AccessControlType.Allow } access)
            {
                continue;
            }

            if ((access.PropagationFlags & PropagationFlags.InheritOnly) != 0
                || (access.FileSystemRights & WriteRights) == 0)
            {
                // A read-only grant for anyone is allowed.
                continue;
            }

            if (access.IdentityReference is not SecurityIdentifier sid || !IsTrustedAdmin(sid))
            {
                return false;
            }
        }

        bool product = true;
        for (DirectoryInfo? directory = info.Directory; directory is not null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            DirectorySecurity parentSecurity = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            if (parentSecurity.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier parentOwner
                || !IsTrustedPolicyOwner(parentOwner))
            {
                return false;
            }

            FileSystemRights forbidden = product ? WriteRights : ReplaceRights;
            foreach (AuthorizationRule rule in parentSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule is FileSystemAccessRule { AccessControlType: AccessControlType.Allow } access
                    && (access.PropagationFlags & PropagationFlags.InheritOnly) == 0
                    && (access.FileSystemRights & forbidden) != 0
                    && (access.IdentityReference is not SecurityIdentifier sid || !IsTrustedAdmin(sid)))
                {
                    return false;
                }
            }

            product = false;
        }

        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedAdmin(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid);

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedPolicyOwner(SecurityIdentifier sid) => IsTrustedAdmin(sid)
        || string.Equals(sid.Value,
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", StringComparison.Ordinal);
}

/// <summary>A policy read and whether a present policy was ignored for security or syntax.</summary>
internal sealed record MachinePolicyRead(MachinePolicy? Policy, bool Ignored);

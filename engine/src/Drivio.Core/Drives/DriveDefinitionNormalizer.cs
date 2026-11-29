using System.Collections.ObjectModel;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>
/// Brings a definition into its canonical form before it is stored. Pure and thread-safe; never changes an
/// option the user chose, except values an administrator policy forces, which are coerced to the forced value.
/// </summary>
public static class DriveDefinitionNormalizer
{
    /// <summary>Normalises a definition.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><see cref="DriveDefinition.Name"/>, <see cref="DriveMountOptions.FolderPath"/>, UNC parts and <see cref="DriveDefinition.StorageKey"/> are trimmed; a folder path loses trailing backslashes.</description></item>
    /// <item><description><see cref="DriveMountOptions.Letter"/> becomes upper case.</description></item>
    /// <item><description>Settings with a blank value are removed; the other values are kept verbatim, except that a
    /// region or endpoint choice equal to an older code of the entry's <see cref="ProviderPreset.RegionAliases"/>
    /// becomes the code that serves it now.</description></item>
    /// <item><description><see cref="DriveDefinition.SubKind"/> is set to <see cref="DriveDefinition.ResolveSubKind"/>.</description></item>
    /// <item><description>Entries of the process access policy that are bound to a process id are removed.</description></item>
    /// <item><description>A section or collection that is <see langword="null"/> (possible after reading a hand-edited
    /// document) is replaced by its default, so that every other function of these contracts can rely on
    /// the sections being present.</description></item>
    /// <item><description><see cref="DriveDefinition.SchemaVersion"/> is left alone (the store sets it when it writes).</description></item>
    /// <item><description>When an administrator policy forces an axis for the drive's storage kind
    /// (<see cref="StorageKindPolicy.ForceReadOnly"/>, <see cref="StorageKindPolicy.ForceFileLock"/>,
    /// <see cref="StorageKindPolicy.ForceAppearance"/>, <see cref="StorageKindPolicy.ForceScope"/>), the stored
    /// value is coerced to the forced value. This is the one case in which the normaliser changes an option the
    /// user chose, because a forced-and-locked managed value is meant to be written.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="definition">The definition; must not be <see langword="null"/>.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <param name="machinePolicy">The machine policy whose forced axes are coerced; <see langword="null"/> (the default) coerces nothing.</param>
    /// <returns>The normalised definition, always a new instance; compare with <see cref="DriveDefinitionComparer"/> to find out whether anything changed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static DriveDefinition Normalize(DriveDefinition definition, ProviderDescriptor? descriptor = null, MachinePolicy? machinePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (definition.Settings is not null)
        {
            foreach (KeyValuePair<string, string> pair in definition.Settings)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                {
                    settings[pair.Key] = pair.Value;
                }
            }
        }

        descriptor ??= definition.FindDescriptor();
        if (descriptor is { Preset.RegionAliases.Count: > 0 })
        {
            foreach (string key in (ReadOnlySpan<string>)[FieldKeys.EndpointChoice, FieldKeys.Region])
            {
                if (settings.TryGetValue(key, out string? code) && descriptor.Preset.ResolveRegion(code) is { } target)
                {
                    settings[key] = target;
                }
            }
        }

        // A document read from JSON may carry an explicit null where a section is expected.
        DriveMountOptions mount = definition.Mount ?? new DriveMountOptions();
        DriveNetworkOptions network = definition.Network ?? new DriveNetworkOptions();
        DriveAdvancedOptions advanced = definition.Advanced ?? new DriveAdvancedOptions();

        string? folder = mount.FolderPath?.Trim();
        if (!OperatingSystem.IsWindows() && PosixMountPath.TryCanonical(folder, out string absolute))
        {
            folder = absolute;
        }
        else if (folder is { Length: > 3 })
        {
            folder = folder.TrimEnd('\\');
        }

        ProcessAccessPolicy policy = advanced.ProcessAccess ?? ProcessAccessPolicy.Unrestricted;
        IReadOnlyList<ProcessAccessEntry> granted = policy.Granted ?? [];
        IReadOnlyList<ProcessAccessEntry> denied = policy.Denied ?? [];
        if (policy.Granted is null || policy.Denied is null || HasProcessBoundEntry(granted) || HasProcessBoundEntry(denied))
        {
            policy = policy with
            {
                Granted = [.. granted.Where(entry => entry is { ProcessId: null })],
                Denied = [.. denied.Where(entry => entry is { ProcessId: null })],
            };
        }

        DriveDefinition normalized = definition with
        {
            Name = (definition.Name ?? string.Empty).Trim(),
            StorageKey = (definition.StorageKey ?? string.Empty).Trim(),
            LabelAlias = string.IsNullOrWhiteSpace(definition.LabelAlias) ? null : definition.LabelAlias,
            Settings = settings.AsReadOnly(),
            Mount = mount with
            {
                Letter = mount.Letter is { } letter ? char.ToUpperInvariant(letter) : null,
                FolderPath = string.IsNullOrEmpty(folder) ? null : folder,
                UncServerName = string.IsNullOrWhiteSpace(mount.UncServerName) ? null : mount.UncServerName.Trim(),
                UncShareName = string.IsNullOrWhiteSpace(mount.UncShareName) ? null : mount.UncShareName.Trim(),
            },
            Behavior = definition.Behavior ?? new DriveBehaviorOptions(),
            Network = network with { CustomProxy = network.CustomProxy ?? new ProxyEndpoint() },
            Advanced = advanced with
            {
                Bandwidth = advanced.Bandwidth ?? new DriveBandwidthOptions(),
                Icon = advanced.Icon ?? new DriveIconOptions(),
                Tuning = advanced.Tuning ?? DriveEngineTuning.Default,
                ProcessAccess = policy,
            },
        };

        if (machinePolicy?.ForStorage(normalized.StorageKey) is { } kindPolicy)
        {
            normalized = Coerce(normalized, kindPolicy);
        }

        return normalized with { SubKind = normalized.ResolveSubKind(descriptor) };
    }

    private static DriveDefinition Coerce(DriveDefinition definition, StorageKindPolicy policy)
    {
        DriveBehaviorOptions behavior = definition.Behavior ?? new DriveBehaviorOptions();
        if (policy.ForceReadOnly is { } readOnly)
        {
            behavior = behavior with { ReadOnly = readOnly };
        }

        if (policy.ForceFileLock is { } fileLock)
        {
            behavior = behavior with { FileLock = fileLock };
        }

        DriveMountOptions mount = definition.Mount ?? new DriveMountOptions();
        if (policy.ForceAppearance is { } appearance)
        {
            mount = mount with { Appearance = appearance };
        }

        if (policy.ForceScope is { } scope)
        {
            mount = mount with { Scope = scope };
        }

        DriveAdvancedOptions advanced = definition.Advanced ?? new DriveAdvancedOptions();
        advanced = advanced with
        {
            AllowPreviews = policy.ForceAllowPreviews ?? advanced.AllowPreviews,
            InstantFileProperties = policy.ForceInstantFileProperties ?? advanced.InstantFileProperties,
            AsynchronousRefresh = policy.ForceAsynchronousRefresh ?? advanced.AsynchronousRefresh,
            KeepModifiedTime = policy.ForceKeepModifiedTime ?? advanced.KeepModifiedTime,
            MonitorProcessAccess = policy.ForceMonitorProcessAccess ?? advanced.MonitorProcessAccess,
            QuickOperations = policy.ForceQuickOperations ?? advanced.QuickOperations,
        };

        return definition with { Behavior = behavior, Mount = mount, Advanced = advanced };
    }

    private static bool HasProcessBoundEntry(IReadOnlyList<ProcessAccessEntry> entries)
    {
        foreach (ProcessAccessEntry entry in entries)
        {
            if (entry is not { ProcessId: null })
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Compares <see cref="DriveDefinition"/> documents by content, including <see cref="DriveDefinition.Settings"/>
/// and the lists of the process access policy, which the compiler-generated record equality compares by
/// reference. Pure and thread-safe.
/// </summary>
public sealed class DriveDefinitionComparer : IEqualityComparer<DriveDefinition>
{
    private static readonly IReadOnlyList<ProcessAccessEntry> NoEntries = Array.Empty<ProcessAccessEntry>();

    private DriveDefinitionComparer()
    {
    }

    /// <summary>The single instance.</summary>
    public static DriveDefinitionComparer Instance { get; } = new();

    /// <summary>
    /// Tells whether two definitions have the same content. Settings are compared as sets of key and value
    /// (ordinal); the granted and denied lists of the process access policy in order.
    /// </summary>
    /// <param name="x">First definition; may be <see langword="null"/>.</param>
    /// <param name="y">Second definition; may be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when both are <see langword="null"/> or equal by content.</returns>
    public bool Equals(DriveDefinition? x, DriveDefinition? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null)
        {
            return false;
        }

        return WithoutCollections(x) == WithoutCollections(y)
            && StructuralEquality.DictionaryEquals(x.Settings, y.Settings)
            && PolicyEquals(x.Advanced?.ProcessAccess, y.Advanced?.ProcessAccess);
    }

    /// <summary>A hash code consistent with <see cref="Equals(DriveDefinition, DriveDefinition)"/>.</summary>
    /// <param name="obj">The definition; must not be <see langword="null"/>.</param>
    /// <returns>The hash code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="obj"/> is <see langword="null"/>.</exception>
    public int GetHashCode(DriveDefinition obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return HashCode.Combine(WithoutCollections(obj), StructuralEquality.GetDictionaryHashCode(obj.Settings));
    }

    /// <summary>
    /// The definition with its reference-compared members replaced by shared constants, so that the
    /// compiler-generated equality of the remainder covers every scalar member without listing them here.
    /// </summary>
    private static DriveDefinition WithoutCollections(DriveDefinition definition) => definition with
    {
        Settings = ReadOnlyDictionary<string, string>.Empty,
        Advanced = definition.Advanced is { } advanced
            ? advanced with { ProcessAccess = ProcessAccessPolicy.Unrestricted }
            : definition.Advanced,
    };

    private static bool PolicyEquals(ProcessAccessPolicy? x, ProcessAccessPolicy? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null)
        {
            return false;
        }

        return (x with { Granted = NoEntries, Denied = NoEntries }) == (y with { Granted = NoEntries, Denied = NoEntries })
            && StructuralEquality.SequenceEquals(x.Granted, y.Granted)
            && StructuralEquality.SequenceEquals(x.Denied, y.Denied);
    }
}

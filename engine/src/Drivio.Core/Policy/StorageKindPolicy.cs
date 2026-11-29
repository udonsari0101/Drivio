using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Core.Policy;

/// <summary>
/// The administrator policy for one storage kind (keyed by <see cref="ProviderDescriptor.Key"/> in
/// <see cref="MachinePolicy.StorageKinds"/>): the four drive axes an administrator can force and lock, and a
/// list of server addresses drives of the kind are restricted to.
/// </summary>
/// <remarks>
/// <para>Immutable data without behaviour that touches the system; plain <c>System.Text.Json</c> round-trips
/// it, enumerations as their member names.</para>
/// <para><b>Subtract only.</b> A forced axis never makes an impossible mount possible: forcing an axis to its
/// permissive value (read-write, file-lock on, local disk, public) only locks the control, and the technical
/// facts of the <see cref="Capabilities.CapabilityProfile"/> still decide whether the mount can happen. The
/// <see cref="Drives.DriveDefinitionNormalizer"/> coerces the stored value to each non-null force; the live
/// form shows the control locked at the forced value; and the restrict directions (read-only, file-lock off,
/// network drive, private) additionally turn the matching capability answer into
/// <see cref="Capabilities.CapabilityReason.DisabledByPolicy"/>.</para>
/// </remarks>
public sealed record StorageKindPolicy
{
    /// <summary>Hides this storage tile from the add-drive gallery, without disconnecting existing drives.</summary>
    public bool Hidden { get; init; }

    /// <summary>Shows this storage tile disabled and refuses new connections of existing drives.</summary>
    public bool Disabled { get; init; }

    /// <summary>Addresses offered in the drive form as administrator presets; unlike <see cref="AddressAllowList"/>, these are suggestions rather than a restriction.</summary>
    public IReadOnlyList<string> PredefinedAddresses { get; init; } = [];

    /// <summary>
    /// Forces the drive's read-only switch and locks the control: <see langword="true"/> forces read-only,
    /// <see langword="false"/> forces read-write; <see langword="null"/> (the default) lets the user choose.
    /// The <see langword="true"/> direction also makes <see cref="Capabilities.AppFeature.WriteStorage"/>
    /// answer <see cref="Capabilities.CapabilityReason.DisabledByPolicy"/>.
    /// </summary>
    public bool? ForceReadOnly { get; init; }

    /// <summary>
    /// Forces the drive's file-lock switch and locks the control: <see langword="true"/> forces it on,
    /// <see langword="false"/> forbids it; <see langword="null"/> (the default) lets the user choose. The
    /// <see langword="false"/> direction also makes <see cref="Capabilities.AppFeature.FileLock"/> answer
    /// <see cref="Capabilities.CapabilityReason.DisabledByPolicy"/>.
    /// </summary>
    public bool? ForceFileLock { get; init; }

    /// <summary>
    /// Forces the drive's appearance and locks the control: <see cref="MountAppearance.NetworkDrive"/> forbids
    /// local disk, <see cref="MountAppearance.LocalDisk"/> forces local disk; <see langword="null"/> (the
    /// default) lets the user choose. The network-drive direction also makes
    /// <see cref="Capabilities.AppFeature.LocalDisk"/> answer
    /// <see cref="Capabilities.CapabilityReason.DisabledByPolicy"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MountAppearance>))]
    public MountAppearance? ForceAppearance { get; init; }

    /// <summary>
    /// Forces the drive's scope and locks the control: <see cref="MountScope.Private"/> forbids public,
    /// <see cref="MountScope.Public"/> forces public; <see langword="null"/> (the default) lets the user
    /// choose. The private direction also makes <see cref="Capabilities.AppFeature.PublicScope"/> answer
    /// <see cref="Capabilities.CapabilityReason.DisabledByPolicy"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MountScope>))]
    public MountScope? ForceScope { get; init; }

    /// <summary>Locks the file-preview advanced option at this value when present.</summary>
    public bool? ForceAllowPreviews { get; init; }

    /// <summary>Locks the instant-file-properties advanced option at this value when present.</summary>
    public bool? ForceInstantFileProperties { get; init; }

    /// <summary>Locks the asynchronous-refresh advanced option at this value when present.</summary>
    public bool? ForceAsynchronousRefresh { get; init; }

    /// <summary>Locks the keep-modified-time advanced option at this value when present.</summary>
    public bool? ForceKeepModifiedTime { get; init; }

    /// <summary>Locks the process-monitoring advanced option at this value when present.</summary>
    public bool? ForceMonitorProcessAccess { get; init; }

    /// <summary>Locks the quick-operations advanced option at this value when present.</summary>
    public bool? ForceQuickOperations { get; init; }

    /// <summary>
    /// The server addresses drives of this kind may connect to; empty (the default) for no restriction. An
    /// entry is matched against the candidate host ordinally ignoring case, either as an exact host or, when
    /// the entry starts with <c>*.</c>, as a suffix wildcard that matches the host and any sub-domain of it
    /// (<c>*.corp.example</c> matches <c>corp.example</c> and <c>nas.corp.example</c>). The candidate hosts
    /// come from the drive definition: for an address-based kind the <see cref="FieldKeys.Host"/> value and
    /// the host of every <see cref="DriveDefinition.GetAlternateAddresses"/> entry; for an object store the
    /// host of the resolved endpoint (<see cref="FieldKeys.Endpoint"/>). For a kind with no address field the
    /// list is meaningless and ignored.
    /// </summary>
    public IReadOnlyList<string> AddressAllowList { get; init; } = [];

    /// <summary>
    /// Tells whether a host is allowed by <see cref="AddressAllowList"/>.
    /// </summary>
    /// <param name="host">The candidate host; <see langword="null"/> or blank is allowed (there is nothing to check).</param>
    /// <returns>
    /// <see langword="true"/> when the allow-list is empty, when <paramref name="host"/> is blank, or when
    /// <paramref name="host"/> matches an entry (ordinal ignore-case exact match, or a leading-<c>*.</c>
    /// suffix match).
    /// </returns>
    public bool IsAddressAllowed(string? host)
    {
        if (AddressAllowList.Count == 0 || string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        string candidate = host.Trim();
        foreach (string entry in AddressAllowList)
        {
            if (Matches(entry, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(string? pattern, string host)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        string trimmed = pattern.Trim();
        if (trimmed.StartsWith("*.", StringComparison.Ordinal))
        {
            string suffix = trimmed[2..];
            return suffix.Length > 0
                && (string.Equals(host, suffix, StringComparison.OrdinalIgnoreCase)
                    || (host.Length > suffix.Length
                        && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                        && host[host.Length - suffix.Length - 1] == '.'));
        }

        return string.Equals(host, trimmed, StringComparison.OrdinalIgnoreCase);
    }
}

using System.Text.Json.Serialization;

namespace Drivio.Core.Capabilities;

/// <summary>
/// The technical reason a capability is not available. Reasons are facts about this machine, this build or
/// the storage in question.
/// </summary>
/// <remarks>The numeric values are stable: answers travel between processes and are kept in drive status.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<CapabilityReason>))]
public enum CapabilityReason
{
    /// <summary>No reason: the capability is available. Also the value of an answer that was never filled in, which counts as unavailable for an unknown reason.</summary>
    None = 0,

    /// <summary>Unavailable, and the cause could not be determined (for example the facts about the machine are not known yet).</summary>
    Unknown = 1,

    /// <summary>The file-system driver is not installed.</summary>
    DriverNotInstalled = 10,

    /// <summary>The installed file-system driver is older than the oldest supported version.</summary>
    DriverVersionUnsupported = 11,

    /// <summary>The file-system driver was installed or updated and Windows must restart before it works.</summary>
    DriverRebootRequired = 12,

    /// <summary>The file-system driver is installed but cannot be loaded.</summary>
    DriverUnusable = 13,

    /// <summary>Needs the optional background service component, which is not installed or not running.</summary>
    RequiresService = 20,

    /// <summary>Needs administrator rights that the engine process does not have, and no service component is there to help.</summary>
    RequiresElevation = 21,

    /// <summary>Windows or the file-system driver cannot do this at all on this machine.</summary>
    NotSupportedByWindows = 22,

    /// <summary>Possible in principle, but this build of the product does not contain it yet.</summary>
    NotImplemented = 23,

    /// <summary>Needs the Explorer integration, which is not registered for this user.</summary>
    RequiresShellExtension = 24,

    /// <summary>This edition of Windows has no file-encryption facility.</summary>
    FileEncryptionUnavailable = 25,

    /// <summary>The storage key names nothing in the catalogue of this build (for example a drive imported from a newer version). Argument: the key.</summary>
    StorageUnknown = 30,

    /// <summary>The storage service was discontinued or never had a working interface; no provider exists or will exist.</summary>
    StorageRetired = 31,

    /// <summary>The catalogue knows the storage, but this build contains no provider for it. Argument: the name of the storage type.</summary>
    StorageNotImplemented = 32,

    /// <summary>The storage, the share or the credentials cannot be written to.</summary>
    StorageReadOnly = 33,

    /// <summary>The storage (or the server that was found) does not offer what the capability needs.</summary>
    StorageLacksFeature = 34,

    /// <summary>The option does not apply to this kind of storage.</summary>
    NotApplicableToStorage = 35,

    /// <summary>The storage reports its own capacity, so there is nothing to declare.</summary>
    StorageReportsCapacity = 36,

    /// <summary>Only possible for a drive with public scope.</summary>
    RequiresPublicScope = 40,

    /// <summary>Only possible for a drive that appears as a local disk.</summary>
    RequiresLocalDisk = 41,

    /// <summary>The drive asks for the application's proxy, but no proxy is configured in the settings.</summary>
    ProxyNotConfigured = 50,

    /// <summary>The application-wide switch for quick copy, move and delete is off.</summary>
    QuickOperationsDisabled = 51,

    /// <summary>The master switch for boot-time connections is off in the settings.</summary>
    BootConnectionsDisabled = 52,

    /// <summary>
    /// A local administrator policy (<see cref="Drivio.Core.Policy.MachinePolicy"/>) fixed or hid this
    /// option. Such a policy is a file on this machine that only administrators can write - never an account.
    /// The profile gives this reason when the policy forces an axis to its restrictive value (read-only,
    /// file-lock off, network drive, private) or forbids export or import.
    /// </summary>
    DisabledByPolicy = 60,
}

/// <summary>
/// The answer to a capability question: available, or unavailable with a technical reason.
/// </summary>
/// <remarks>
/// <para>A value type with value equality. The default value is <b>unavailable</b> with the reason
/// <see cref="CapabilityReason.None"/>, which <see cref="ReasonKey"/> reports as "unknown" - so an answer
/// that somebody forgot to fill in never passes as available.</para>
/// <para>User interfaces use an unavailable answer in three ways and never as an invitation to buy
/// anything: a control is disabled and its tool-tip shows the text of <see cref="ReasonKey"/>; a section is
/// hidden when its reason is <see cref="CapabilityReason.NotImplemented"/>; a drive row shows the
/// "option unavailable on this system" indicator when a stored option cannot be honoured.</para>
/// </remarks>
public readonly record struct CapabilityAnswer
{
    /// <summary>True when the capability can be used now.</summary>
    public bool IsAvailable { get; init; }

    /// <summary>Why not; <see cref="CapabilityReason.None"/> when available.</summary>
    public CapabilityReason Reason { get; init; }

    /// <summary>
    /// One value to insert into the reason's message (the storage key, the provider family), as invariant
    /// text; <see langword="null"/> when the message takes none.
    /// </summary>
    public string? Argument { get; init; }

    /// <summary>
    /// The string key of the reason's message (<see cref="CapabilityStringKeys.Reasons"/>);
    /// <see langword="null"/> when available.
    /// </summary>
    [JsonIgnore]
    public string? ReasonKey => IsAvailable ? null : CapabilityStringKeys.Reason(Reason);

    /// <summary>The answer "available".</summary>
    public static CapabilityAnswer Available => new() { IsAvailable = true };

    /// <summary>Creates the answer "unavailable".</summary>
    /// <param name="reason">The technical reason; <see cref="CapabilityReason.None"/> is stored as <see cref="CapabilityReason.Unknown"/>.</param>
    /// <param name="argument">The value for the reason's message, when it takes one.</param>
    /// <returns>An unavailable answer.</returns>
    public static CapabilityAnswer Unavailable(CapabilityReason reason, string? argument = null) => new()
    {
        IsAvailable = false,
        Reason = reason == CapabilityReason.None ? CapabilityReason.Unknown : reason,
        Argument = argument,
    };

    /// <summary>Returns this answer when it is unavailable, otherwise <paramref name="next"/>: the conjunction of two requirements, keeping the first reason.</summary>
    /// <param name="next">The second requirement.</param>
    /// <returns>The first unavailable answer of the two, or "available".</returns>
    public CapabilityAnswer And(CapabilityAnswer next) => IsAvailable ? next : this;

    /// <summary>Returns <c>Available</c> or <c>Unavailable(reason)</c>, for logs.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        IsAvailable ? "Available" : Argument is null ? $"Unavailable({Reason})" : $"Unavailable({Reason}: {Argument})";
}

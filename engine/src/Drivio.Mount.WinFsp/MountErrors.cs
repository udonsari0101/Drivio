using Drivio.Core.FileSystem;

namespace Drivio.Mount.WinFsp;

/// <summary>Factories for <see cref="MountError"/> values.</summary>
internal static class MountErrors
{
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);
    private const int StatusObjectNameInvalid = unchecked((int)0xC0000033);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusObjectPathInvalid = unchecked((int)0xC0000039);
    private const int StatusNoSuchDevice = unchecked((int)0xC000000E);
    private const int StatusWin32FileExists = unchecked((int)0x80070050);
    private const int StatusWin32AlreadyExists = unchecked((int)0x800700B7);

    /// <summary>Creates an error.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="message">Diagnostic text.</param>
    /// <param name="ntStatus">The NTSTATUS, when there is one.</param>
    /// <param name="win32">The Win32 error, when there is one.</param>
    /// <param name="requiresElevation">Whether elevation or the service would help.</param>
    /// <returns>The error.</returns>
    public static MountError Create(MountErrorKind kind, string message, int? ntStatus = null, int? win32 = null, bool requiresElevation = false) => new()
    {
        Kind = kind,
        Message = message,
        NtStatus = ntStatus,
        Win32Error = win32 ?? (ntStatus is { } status && NtStatusMap.TryFromNtStatus(status, out VfsStatus known) ? NtStatusMap.ToWin32Error(known) : null),
        RequiresElevation = requiresElevation,
    };

    /// <summary>Translates the failure of the driver's mount call.</summary>
    /// <param name="status">The NTSTATUS.</param>
    /// <param name="isFolder">True for a folder mount.</param>
    /// <param name="letterNowTaken">For a letter mount: whether the letter is occupied after the failure.</param>
    /// <param name="isNetwork">True for a network-drive mount.</param>
    /// <param name="viaMountManager">True when the mount point was a Mount Manager letter.</param>
    /// <returns>The error.</returns>
    public static MountError FromMountStatus(int status, bool isFolder, bool letterNowTaken, bool isNetwork, bool viaMountManager)
    {
        string text = $"The driver refused the mount (0x{status:X8}).";

        // The driver reports some failures as Win32 errors wrapped in an NTSTATUS (0x8007xxxx); "file exists" and
        // "already exists" mean the same as a name collision.
        int? win32 = (status & 0xFFFF0000) == unchecked((int)0x80070000) ? status & 0xFFFF : null;
        int normalized = status is StatusWin32FileExists or StatusWin32AlreadyExists ? StatusObjectNameCollision : status;

        MountErrorKind kind = normalized switch
        {
            StatusObjectNameCollision when isFolder => MountErrorKind.MountPointInUse,
            StatusObjectNameCollision when !letterNowTaken && isNetwork => MountErrorKind.UncPrefixInUse,
            StatusObjectNameCollision => MountErrorKind.MountPointInUse,
            StatusAccessDenied => MountErrorKind.AccessDenied,
            StatusObjectPathNotFound or StatusObjectNameNotFound when isFolder => MountErrorKind.FolderNotFound,
            StatusObjectNameInvalid or StatusObjectPathInvalid or StatusObjectPathNotFound or StatusObjectNameNotFound => MountErrorKind.InvalidMountPoint,
            StatusNoSuchDevice => MountErrorKind.DriverFailure,
            _ => MountErrorKind.DriverFailure,
        };

        return Create(kind, text, status, win32, requiresElevation: kind == MountErrorKind.AccessDenied && viaMountManager);
    }

    /// <summary>Translates a driver state that prevents mounting.</summary>
    /// <param name="driver">The driver's status.</param>
    /// <returns>The error, or <see langword="null"/> when the driver is ready.</returns>
    public static MountError? FromDriver(DriverStatus driver) => driver.State switch
    {
        DriverState.Ready => null,
        DriverState.NotInstalled => Create(MountErrorKind.DriverNotInstalled, driver.Detail ?? "The driver is not installed."),
        DriverState.VersionUnsupported => Create(MountErrorKind.DriverVersionUnsupported, driver.Detail ?? "The driver is too old."),
        DriverState.RebootRequired => Create(MountErrorKind.DriverRebootRequired, driver.Detail ?? "Windows must be restarted."),
        _ => Create(MountErrorKind.DriverFailure, driver.Detail ?? "The driver cannot be used."),
    };

    /// <summary>Translates an unavailable mount kind.</summary>
    /// <param name="support">The kind's support entry.</param>
    /// <returns>The error, or <see langword="null"/> when the kind is available.</returns>
    public static MountError? FromAvailability(MountKindSupport support) => support.Availability switch
    {
        MountAvailability.Available => null,
        MountAvailability.RequiresElevation => Create(MountErrorKind.AccessDenied, support.Detail ?? "Administrator rights are needed.", requiresElevation: true),
        MountAvailability.RequiresService => Create(MountErrorKind.NotSupported, support.Detail ?? "The background service is needed.", requiresElevation: true),
        MountAvailability.DriverUnavailable => Create(MountErrorKind.DriverFailure, support.Detail ?? "The driver cannot be used."),
        _ => Create(MountErrorKind.NotSupported, support.Detail ?? "This kind of mount is not possible here."),
    };
}

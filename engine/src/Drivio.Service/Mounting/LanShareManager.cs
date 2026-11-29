using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Ipc.Messages;
using Drivio.Service.Interop;

namespace Drivio.Service.Mounting;

/// <summary>The Windows file-sharing functions the service uses.</summary>
public interface INetShareApi
{
    /// <summary>Creates a disk share.</summary>
    /// <param name="shareName">The share name.</param>
    /// <param name="path">The folder shared, for example <c>P:\</c>.</param>
    /// <param name="remark">A remark; may be <see langword="null"/>.</param>
    /// <param name="maxConnections">The connection limit; <see langword="null"/> for none.</param>
    /// <param name="securityDescriptorSddl">The share's own permissions in SDDL.</param>
    /// <returns>0 on success; otherwise the network API or Win32 error.</returns>
    int Add(string shareName, string path, string? remark, int? maxConnections, string securityDescriptorSddl);

    /// <summary>Removes a share.</summary>
    /// <param name="shareName">The share name.</param>
    /// <returns>0 on success; otherwise the error.</returns>
    int Delete(string shareName);

    /// <summary>Reads the folder a share exposes.</summary>
    /// <param name="shareName">The share name.</param>
    /// <returns>The path, or <see langword="null"/> when there is no such share.</returns>
    string? GetPath(string shareName);
}

/// <summary>
/// Shares public local-disk drives on the local network with the ordinary Windows file sharing and removes
/// the shares again: a share is created after the mount and removed before the unmount, and only a share the
/// service created itself is ever removed.
/// </summary>
/// <remarks>
/// The share's own permissions give authenticated users change rights and administrators full control; what
/// a user may do on the drive is decided by the drive's own descriptor (modify rights for authenticated users
/// on a public drive). Thread-safe.
/// </remarks>
public sealed class LanShareManager
{
    /// <summary>The share permissions: change for authenticated users, full control for administrators.</summary>
    public const string ShareSddl = "D:(A;;0x1301bf;;;AU)(A;;FA;;;BA)";

    private readonly INetShareApi _api;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (string Name, string Path, LanShareOptions Options)> _shares = [];

    /// <summary>Creates the manager.</summary>
    /// <param name="api">The file-sharing functions.</param>
    /// <param name="logger">The logger.</param>
    public LanShareManager(INetShareApi api, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(logger);
        _api = api;
        _logger = logger;
    }

    /// <summary>The network name of a share of this machine.</summary>
    /// <param name="shareName">The share name.</param>
    /// <returns><c>\\computer\share</c>.</returns>
    public static string GetSharePath(string shareName) => $@"\\{Environment.MachineName}\{shareName}";

    /// <summary>Tells whether a drive is shared by the service.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The share name, or <see langword="null"/>.</returns>
    public string? GetShareName(Guid driveId)
    {
        lock (_gate)
        {
            return _shares.TryGetValue(driveId, out (string Name, string Path, LanShareOptions Options) share) ? share.Name : null;
        }
    }

    /// <summary>The options a drive was shared with by the service.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The options, or <see langword="null"/> when the drive is not shared.</returns>
    public LanShareOptions? GetOptions(Guid driveId)
    {
        lock (_gate)
        {
            return _shares.TryGetValue(driveId, out (string Name, string Path, LanShareOptions Options) share) ? share.Options : null;
        }
    }

    /// <summary>Shares a mounted drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="rootPath">The drive's root as programs address it (<c>P:\</c>).</param>
    /// <param name="options">The share's name, remark and limit.</param>
    /// <returns>The answer.</returns>
    public LanShareResult Create(Guid driveId, string rootPath, LanShareOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        ArgumentNullException.ThrowIfNull(options);
        string name = options.ShareName.Trim();
        if (name.Length is 0 or > 80 || name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            return Failed("The share name is not valid.", NativeMethods.ErrorInvalidParameter);
        }

        lock (_gate)
        {
            if (_shares.TryGetValue(driveId, out (string Name, string Path, LanShareOptions Options) existing))
            {
                if (string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return new LanShareResult(null, GetSharePath(name));
                }

                return Failed("The drive is already shared under another name.", NativeMethods.ErrorAlreadyExists);
            }

            if (_api.GetPath(name) is { } taken)
            {
                return Failed($"The share name is already used for {(string.Equals(taken, rootPath, StringComparison.OrdinalIgnoreCase) ? "this drive by someone else" : "another folder")}.", NativeMethods.NerrDuplicateShare);
            }

            int error = _api.Add(name, rootPath, options.Description, options.MaxConnections, ShareSddl);
            if (error != 0)
            {
                _logger.LogWarning("A public drive could not be shared on the network (error {Error}).", error);
                return Failed("The share could not be created.", error);
            }

            _shares[driveId] = (name, rootPath, options);
        }

        _logger.LogInformation("A public drive is shared on the network.");
        return new LanShareResult(null, GetSharePath(name));
    }

    /// <summary>Removes the share of a drive, when the service created one.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The answer; success also when the drive was not shared.</returns>
    public LanShareResult Remove(Guid driveId)
    {
        (string Name, string Path, LanShareOptions Options) share;
        lock (_gate)
        {
            if (!_shares.Remove(driveId, out share))
            {
                return new LanShareResult();
            }
        }

        // Only the share that still exposes the drive's root is removed.
        string? current = _api.GetPath(share.Name);
        if (current is null || !string.Equals(current, share.Path, StringComparison.OrdinalIgnoreCase))
        {
            return new LanShareResult();
        }

        int error = _api.Delete(share.Name);
        if (error is not 0 and not NativeMethods.NerrNetNameNotFound)
        {
            _logger.LogWarning("The network share of a public drive could not be removed (error {Error}).", error);
            return Failed("The share could not be removed.", error);
        }

        return new LanShareResult();
    }

    /// <summary>Removes every share the service created (service stop).</summary>
    public void RemoveAll()
    {
        List<Guid> drives;
        lock (_gate)
        {
            drives = [.. _shares.Keys];
        }

        foreach (Guid drive in drives)
        {
            Remove(drive);
        }
    }

    private static LanShareResult Failed(string message, int error) =>
        new(new MountError { Kind = MountErrorKind.LanShareFailed, Message = message, Win32Error = error });
}

/// <summary>The real file-sharing functions (needs the rights of an administrator or the operating system).</summary>
public sealed class Win32NetShareApi : INetShareApi
{
    /// <inheritdoc />
    public int Add(string shareName, string path, string? remark, int? maxConnections, string securityDescriptorSddl)
    {
        var descriptor = new RawSecurityDescriptor(securityDescriptorSddl);
        byte[] binary = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(binary, 0);

        IntPtr name = Marshal.StringToHGlobalUni(shareName);
        IntPtr folder = Marshal.StringToHGlobalUni(path);
        IntPtr note = remark is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(remark);
        IntPtr sd = Marshal.AllocHGlobal(binary.Length);
        IntPtr info = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.ShareInfo502>());
        try
        {
            Marshal.Copy(binary, 0, sd, binary.Length);
            Marshal.StructureToPtr(new NativeMethods.ShareInfo502
            {
                NetName = name,
                Type = NativeMethods.StypeDisktree,
                Remark = note,
                MaxUses = maxConnections ?? -1,
                Path = folder,
                SecurityDescriptor = sd,
            }, info, fDeleteOld: false);
            return NativeMethods.NetShareAdd(IntPtr.Zero, NativeMethods.ShareInfoLevel502, info, out _);
        }
        finally
        {
            Marshal.FreeHGlobal(info);
            Marshal.FreeHGlobal(sd);
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(folder);
            if (note != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(note);
            }
        }
    }

    /// <inheritdoc />
    public int Delete(string shareName) => NativeMethods.NetShareDel(IntPtr.Zero, shareName, 0);

    /// <inheritdoc />
    public string? GetPath(string shareName)
    {
        int result = NativeMethods.NetShareGetInfo(IntPtr.Zero, shareName, 2, out IntPtr buffer);
        try
        {
            if (result != 0 || buffer == IntPtr.Zero)
            {
                return null;
            }

            NativeMethods.ShareInfo2 info = Marshal.PtrToStructure<NativeMethods.ShareInfo2>(buffer);
            return Marshal.PtrToStringUni(info.Path);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                NativeMethods.NetApiBufferFree(buffer);
            }
        }
    }
}

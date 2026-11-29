using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;

namespace Drivio.Testing.FileSystem;

/// <summary>How a <see cref="RamVirtualVolume"/> behaves.</summary>
public sealed record RamVolumeOptions
{
    /// <summary>The volume label. Default "RAM".</summary>
    public string Label { get; init; } = "RAM";

    /// <summary>The drive the volume stands for; its serial number is derived from it. Default a fixed id.</summary>
    public Guid DriveId { get; init; } = new("0f0e0d0c-0b0a-0908-0706-050403020100");

    /// <summary>The volume refuses every change with <see cref="VfsStatus.MediaWriteProtected"/>.</summary>
    public bool IsReadOnly { get; init; }

    /// <summary>Names differing only in letter case are different items. Default false: case-insensitive, case-preserving.</summary>
    public bool CaseSensitive { get; init; }

    /// <summary>The storage's capacity in bytes; <see langword="null"/> for "no capacity information" (space requests then answer <see cref="VfsStatus.NotSupported"/>). Default 1 GiB.</summary>
    public long? CapacityBytes { get; init; } = 1L << 30;

    /// <summary>The largest file the storage accepts; <see langword="null"/> for no limit.</summary>
    public long? MaxFileSize { get; init; }

    /// <summary>The largest number of handles open at once; more fail with <see cref="VfsStatus.TooManyOpenedFiles"/>.</summary>
    public int MaxOpenHandles { get; init; } = 100_000;

    /// <summary>
    /// Whether share modes are checked between opens that state one (<see cref="OpenRequest.ShareAccess"/>).
    /// An open without a share mode shares everything. Default true.
    /// </summary>
    public bool EnforceShareModes { get; init; } = true;

    /// <summary>The clock for time stamps and <see cref="RamVolumeFaults.Delay"/>; <see langword="null"/> for the system clock.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>Receives the failures of change receivers, which the volume otherwise ignores as the contract prescribes.</summary>
    public ILogger? Logger { get; init; }
}

/// <summary>The operations of a <see cref="RamVirtualVolume"/>, as its fault injection names them.</summary>
public enum RamVolumeOperation
{
    /// <summary>Every operation.</summary>
    Any = 0,

    /// <summary><see cref="IVirtualVolume.LookupAsync"/>.</summary>
    Lookup,

    /// <summary><see cref="IVirtualVolume.OpenAsync"/>.</summary>
    Open,

    /// <summary><see cref="IVirtualFile.ReadAsync"/>.</summary>
    Read,

    /// <summary><see cref="IVirtualFile.WriteAsync"/>, <see cref="IVirtualFile.OverwriteAsync"/>, <see cref="IVirtualFile.SetLengthAsync"/>, <see cref="IVirtualFile.SetAllocationSizeAsync"/>.</summary>
    Write,

    /// <summary><see cref="IVirtualFile.GetInfoAsync"/> and <see cref="IVirtualFile.SetBasicInfoAsync"/>.</summary>
    Info,

    /// <summary><see cref="IVirtualFile.ReadDirectoryAsync"/> and <see cref="IVirtualFile.GetChildAsync"/>.</summary>
    Directory,

    /// <summary><see cref="IVirtualFile.RenameAsync"/>.</summary>
    Rename,

    /// <summary><see cref="IVirtualFile.CanDeleteAsync"/> and <see cref="IVirtualFile.SetDeleteOnCleanupAsync"/>.</summary>
    Delete,

    /// <summary><see cref="IVirtualFile.CleanupAsync"/>.</summary>
    Cleanup,

    /// <summary>The flush members of volume and handle.</summary>
    Flush,

    /// <summary>The volume-level members: space, label, mount notifications.</summary>
    Volume,
}

/// <summary>Fault injection for a <see cref="RamVirtualVolume"/>: a delay for every call and failures by operation and count. Thread-safe.</summary>
public sealed class RamVolumeFaults
{
    private readonly object _gate = new();
    private readonly List<(RamVolumeOperation Operation, VfsStatus Status, int Remaining)> _rules = [];

    /// <summary>
    /// The time every call takes before it does anything, so that callers meet tasks that complete later.
    /// Waited on the volume's clock. Default none: calls complete synchronously.
    /// </summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Makes the next <paramref name="count"/> calls of one operation fail with a status.</summary>
    /// <param name="operation">The operation; <see cref="RamVolumeOperation.Any"/> for every call.</param>
    /// <param name="status">The failure; not <see cref="VfsStatus.Success"/>.</param>
    /// <param name="count">How many calls fail; at least 1.</param>
    public void FailNext(RamVolumeOperation operation, VfsStatus status, int count = 1)
    {
        if (status == VfsStatus.Success)
        {
            throw new ArgumentException("A failure needs a failure status.", nameof(status));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        lock (_gate)
        {
            _rules.Add((operation, status, count));
        }
    }

    /// <summary>Removes every rule and the delay.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _rules.Clear();
        }

        Delay = TimeSpan.Zero;
    }

    internal VfsStatus? Take(RamVolumeOperation operation)
    {
        lock (_gate)
        {
            for (int i = 0; i < _rules.Count; i++)
            {
                (RamVolumeOperation candidate, VfsStatus status, int remaining) = _rules[i];
                if (candidate != RamVolumeOperation.Any && candidate != operation)
                {
                    continue;
                }

                if (remaining <= 1)
                {
                    _rules.RemoveAt(i);
                }
                else
                {
                    _rules[i] = (candidate, status, remaining - 1);
                }

                return status;
            }

            return null;
        }
    }
}

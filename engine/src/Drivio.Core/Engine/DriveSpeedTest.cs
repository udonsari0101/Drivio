using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Core.Engine;

/// <summary>A sequence of equal-size temporary files uploaded to and downloaded from a single drive.</summary>
public sealed record DriveSpeedTestRequest
{
    /// <summary>Maximum number of files in a single test.</summary>
    public const int MaxFileCount = 128;
    /// <summary>Minimum size of each synthetic file.</summary>
    public const long MinFileSizeBytes = 1024;
    /// <summary>Maximum size of each synthetic file before provider limits are applied.</summary>
    public const long MaxFileSizeBytes = 16L * 1024 * 1024 * 1024;
    /// <summary>Maximum total size of the files uploaded in one run.</summary>
    public const long MaxTotalBytes = 500_000_000_000;

    /// <summary>The mounted drive to test.</summary>
    public required Guid DriveId { get; init; }
    /// <summary>A fresh identifier also used for progress and cleanup controls.</summary>
    public required Guid RunId { get; init; }
    /// <summary>How many synthetic files to transfer in each direction.</summary>
    public required int FileCount { get; init; }
    /// <summary>Length in bytes of each file in the test.</summary>
    public required long FileSizeBytes { get; init; }

    /// <summary>Existing test folder within the mounted storage, using slash-separated provider names.</summary>
    public string FolderPath { get; init; } = "/";

    /// <summary>Accepts only canonical paths within this drive; never normalizes a traversal to the root.</summary>
    public static bool IsValidFolderPath(string? path) => path == "/"
        || path is { Length: > 1 and <= 4096 } && path[0] == '/' && !path.Contains('\\')
        && !path.Any(char.IsControl) && path[1..].Split('/').All(StoragePath.IsValidSegment);

    /// <summary>The user confirmed the server's own recycle bin is disabled at the test location.</summary>
    public bool ServerTrashDisabled { get; init; }

    /// <summary>Eligibility uses the connected provider's actual capabilities, not the storage catalog defaults.</summary>
    public static bool CanRun(DriveSnapshot snapshot) => snapshot.Status.IsConnected && snapshot.Status.IsMounted
        && snapshot.Status.Access == DriveAccessMode.ReadWrite
        && SupportsPermanentCleanup(snapshot.Definition, snapshot.Status.Capabilities);

    /// <summary>Generic protocol deletes cannot inspect a server's independent recycle-bin policy.</summary>
    public static bool RequiresServerTrashConfirmation(DriveDefinition definition) =>
        definition.FindDescriptor()?.Family is ProviderFamilies.Sftp or ProviderFamilies.WebDav;

    /// <summary>The initial allowlist covers file transports with a recoverable direct-upload path.</summary>
    public static bool SupportsPermanentCleanup(DriveDefinition definition, ProviderCapabilities? capabilities)
    {
        const ProviderCapabilities required = ProviderCapabilities.Write | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.RealFolders;
        return capabilities is { } offered && (offered & required) == required && RequiresServerTrashConfirmation(definition);
    }
}

/// <summary>Names an existing speed-test run for cancellation or cleanup. It carries no storage paths.</summary>
public sealed record DriveSpeedTestControlRequest
{
    /// <summary>The drive on which the run created its files.</summary>
    public required Guid DriveId { get; init; }
    /// <summary>The active run, or the preserved run identifier returned for pending cleanup.</summary>
    public required Guid RunId { get; init; }
    /// <summary>The current server recycle bin policy was confirmed for a cleanup retry.</summary>
    public bool ServerTrashDisabled { get; init; }
}

/// <summary>The current phase of a drive speed test.</summary>
public enum DriveSpeedTestPhase
{
    /// <summary>Checking the storage location and reading any reported quota.</summary>
    Preparing = 0,
    /// <summary>Generating synthetic data and writing it to the selected storage.</summary>
    Uploading = 1,
    /// <summary>Reading the generated files directly from the storage.</summary>
    Downloading = 2,
    /// <summary>Verifying ownership and permanently deleting the generated files.</summary>
    CleaningUp = 3,
}

/// <summary>Progress within one transfer phase, with independent counters for upload and download.</summary>
public sealed record DriveSpeedTestProgress
{
    /// <summary>Time since this transfer direction started, measured on the engine.</summary>
    public TimeSpan Elapsed { get; init; }
    /// <summary>Bytes transferred per second since the previous timed sample, including zero during stalls.</summary>
    public double? BytesPerSecond { get; init; }
    /// <summary>Final or partial measurement when this direction stops, before cleanup begins.</summary>
    public DriveSpeedTestMeasurement? Measurement { get; init; }
    /// <summary>Phase to which the counters apply.</summary>
    public DriveSpeedTestPhase Phase { get; init; }
    /// <summary>Transferred bytes in the current direction so far.</summary>
    public long BytesCompleted { get; init; }
    /// <summary>Requested byte count for each direction.</summary>
    public long TotalBytes { get; init; }
    /// <summary>Files completely transferred in this phase.</summary>
    public int FilesCompleted { get; init; }
    /// <summary>Number of files in the test.</summary>
    public int TotalFiles { get; init; }
}

/// <summary>The bytes and elapsed transfer time for one completed direction.</summary>
/// <param name="Bytes">Bytes transferred in that direction.</param>
/// <param name="Elapsed">Time spent in transfer calls for that direction.</param>
public sealed record DriveSpeedTestMeasurement(long Bytes, TimeSpan Elapsed)
{
    /// <summary>Average bytes per second across the completed files.</summary>
    [JsonIgnore]
    public double BytesPerSecond => Elapsed.TotalSeconds > 0 ? Bytes / Elapsed.TotalSeconds : 0;
}

/// <summary>Measurements, cleanup outcome and provider-reported space readings for a benchmark.</summary>
public sealed record DriveSpeedTestResult
{
    /// <summary>Upload measurement, when that direction completed.</summary>
    public DriveSpeedTestMeasurement? Upload { get; init; }
    /// <summary>Download measurement, when that direction completed.</summary>
    public DriveSpeedTestMeasurement? Download { get; init; }
    /// <summary>A preparation or transfer error, independent of the cleanup result.</summary>
    public EngineError? Error { get; init; }
    /// <summary>The reason the engine could not finish or verify cleanup, when applicable.</summary>
    public EngineError? CleanupError { get; init; }
    /// <summary>Whether the user or caller stopped the test before it completed.</summary>
    public bool Cancelled { get; init; }
    /// <summary>The persisted run to retry when cleanup is pending.</summary>
    public Guid? CleanupRunId { get; init; }
    /// <summary>The generated file-name prefix when the test requires cleanup.</summary>
    public string? TemporaryLocation { get; init; }

    /// <summary>The original folder whose server trash policy must be confirmed for a pending cleanup.</summary>
    public string? CleanupFolderPath { get; init; }
    /// <summary>Fresh provider space information from before any test file was created, if reported.</summary>
    public SpaceInfo? SpaceBefore { get; init; }
    /// <summary>Fresh provider space information after cleanup, if reported. Quotas may be delayed.</summary>
    public SpaceInfo? SpaceAfter { get; init; }
}

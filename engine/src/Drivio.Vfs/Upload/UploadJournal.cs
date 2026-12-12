using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Upload;

/// <summary>A provider session is bound to one destination, conflict rule and part layout.</summary>
internal sealed record UploadSessionBinding(
    string? Parent, string? Name, string? Existing, string? IfVersion, ConflictPolicy Conflict, long Size, long PartSize);

/// <summary>
/// The durable form of one pending upload (<c>staging\&lt;id&gt;.json</c>, next to its data in
/// <c>staging\&lt;id&gt;.dat</c>). Contains no secret except the resume token of an upload session, which
/// stays in the per-user cache folder and is never logged.
/// </summary>
internal sealed class UploadRecordData
{
    public long UploadId { get; set; }

    public string Path { get; set; } = string.Empty;

    public string RemoteName { get; set; } = string.Empty;

    public string? RemoteParentId { get; set; }

    public string? RemoteItemId { get; set; }

    public string? BaseVersion { get; set; }

    /// <summary>The content version of the base (equal to <see cref="BaseVersion"/> on storages without a separate one).</summary>
    public string? BaseContentVersion { get; set; }

    public long LocalSize { get; set; }

    public long? RemoteSize { get; set; }

    public DateTimeOffset LocalModifiedTime { get; set; }

    public DateTimeOffset? RemoteModifiedTime { get; set; }

    /// <summary>The last-write time a program set explicitly; uploaded with the content when the drive keeps dates.</summary>
    public DateTimeOffset? RequestedModifiedTime { get; set; }

    public DateTimeOffset? CreationTime { get; set; }

    public NodeAttributes Attributes { get; set; }

    public int ProcessId { get; set; }

    public string? ProcessName { get; set; }

    public PendingUploadCauses Causes { get; set; }

    public DateTimeOffset AddedAt { get; set; }

    public PendingUploadState State { get; set; }

    public int RetryCount { get; set; }

    public VfsStatus? ErrorStatus { get; set; }

    public string? ErrorMessage { get; set; }

    public long BaseLimit { get; set; }

    public List<long[]> Valid { get; set; } = [];

    public string? ResumeToken { get; set; }

    public UploadSessionBinding? ResumeBinding { get; set; }

    /// <summary>
    /// The ranges that differ from the remote version the changes are based on (see <c>StagedContent.BeginSend</c>);
    /// <see langword="null"/> when they are not tracked, and then only a whole-file upload is possible.
    /// </summary>
    public List<long[]>? Changed { get; set; }

    /// <summary>The lowest length the file had since that remote version; with <see cref="Changed"/>.</summary>
    public long ChangedLowWater { get; set; }

    /// <summary>
    /// True from the moment an in-place save of this record starts changing the remote file until an upload
    /// succeeded: the remote file may hold part of this drive's own change, so its new version is no conflict.
    /// </summary>
    public bool InPlacePending { get; set; }

    public UploadRecordData Clone() => (UploadRecordData)MemberwiseClone();
}

/// <summary>
/// The upload journal of one drive: one record file per file with unsent changes, plus the counter that
/// makes upload ids unique across restarts. Written through a temporary file and a rename, so that a crash
/// leaves the previous or the new record.
/// </summary>
/// <remarks>Thread-safe.</remarks>
internal sealed class UploadJournal
{
    private const string CounterFileName = "journal.next";
    private const int ReservationSize = 64;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private long _nextId;
    private long _reservedUntil;

    public UploadJournal(string directory, ILogger logger)
    {
        _directory = directory;
        _logger = logger;
        _nextId = ReadCounter();
    }

    public string Directory => _directory;

    public string GetDataPath(long uploadId) => System.IO.Path.Combine(_directory, uploadId.ToString(CultureInfo.InvariantCulture) + ".dat");

    private string GetRecordPath(long uploadId) => System.IO.Path.Combine(_directory, uploadId.ToString(CultureInfo.InvariantCulture) + ".json");

    /// <summary>Allocates an id from a range reserved on disk before it is used.</summary>
    public long Allocate()
    {
        lock (_gate)
        {
            if (_nextId >= _reservedUntil)
            {
                long limit = checked(_nextId + ReservationSize);
                AtomicFile.WriteAllBytes(System.IO.Path.Combine(_directory, CounterFileName),
                    System.Text.Encoding.ASCII.GetBytes(limit.ToString(CultureInfo.InvariantCulture)));
                _reservedUntil = limit;
            }

            return _nextId++;
        }
    }

    public void Save(UploadRecordData record) =>
        AtomicFile.WriteJson(GetRecordPath(record.UploadId), record, JsonOptions);

    /// <summary>Removes a record and its data.</summary>
    public void Delete(long uploadId)
    {
        AtomicFile.TryDelete(GetRecordPath(uploadId));
        AtomicFile.TryDelete(GetDataPath(uploadId));
    }

    /// <summary>Removes only the record (the data file was moved away).</summary>
    public void DeleteRecord(long uploadId) => AtomicFile.TryDelete(GetRecordPath(uploadId));

    /// <summary>Reads every record; damaged ones are reported and left for inspection.</summary>
    public (List<UploadRecordData> Records, int Damaged) LoadAll()
    {
        var records = new List<UploadRecordData>();
        int damaged = 0;
        if (!System.IO.Directory.Exists(_directory))
            return (records, 0);

        // Temporary files of writes a crash interrupted; the record they were meant to replace is still there.
        AtomicFile.DeleteLeftovers(_directory);
        long highest = 0;
        foreach (string file in System.IO.Directory.EnumerateFiles(_directory))
        {
            string extension = System.IO.Path.GetExtension(file);
            bool isRecord = extension == ".json";
            if (!isRecord && extension != ".dat")
                continue;

            // An interrupted checkpoint can leave just the data file. Reserve its number even
            // if journal.next was lost or reset and the JSON record cannot be recovered.
            string stem = System.IO.Path.GetFileNameWithoutExtension(file);
            if (long.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out long id)
                && id is > 0 and < long.MaxValue - ReservationSize)
                highest = Math.Max(highest, id);
            if (!isRecord)
                continue;

            UploadRecordData? record;
            try
            {
                record = JsonSerializer.Deserialize<UploadRecordData>(File.ReadAllBytes(file), JsonOptions);
            }
            catch (JsonException)
            {
                record = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sharing violations and temporary I/O failures do not prove corruption.
                _logger.LogWarning("An upload journal record is unavailable. It will be retried on reconnect.");
                damaged++;
                continue;
            }

            if (record is null || record.UploadId is <= 0 or >= long.MaxValue - ReservationSize
                || stem != record.UploadId.ToString(CultureInfo.InvariantCulture)
                || !VfsPath.IsWellFormed(record.Path) || VfsPath.IsRoot(record.Path) || string.IsNullOrEmpty(record.RemoteName)
                || record.LocalSize < 0 || record.BaseLimit < 0 || record.BaseLimit > record.LocalSize
                || !ValidRanges(record.Valid, record.LocalSize)
                || (record.Changed is not null && !ValidRanges(record.Changed, record.LocalSize)))
            {
                _logger.LogWarning("An upload journal record could not be read and was set aside.");
                MoveAside(file);
                damaged++;
                continue;
            }

            // Replay opens the file with FileMode.Open and verifies its exact length.
            records.Add(record);
        }

        lock (_gate)
            _nextId = Math.Max(_nextId, highest + 1);
        records.Sort((a, b) => a.UploadId.CompareTo(b.UploadId));
        return (records, damaged);
    }

    private static bool ValidRanges(List<long[]>? ranges, long size)
    {
        if (ranges is null)
            return false;
        long previousEnd = 0;
        foreach (long[] pair in ranges)
        {
            if (pair is not { Length: 2 } || pair[0] < previousEnd || pair[0] >= pair[1] || pair[1] > size)
                return false;
            previousEnd = pair[1];
        }
        return true;
    }

    /// <summary>Total bytes of staged data and number of records, read from disk (for a drive that is not connected).</summary>
    public static (long Bytes, int Files) Measure(string directory)
    {
        if (!System.IO.Directory.Exists(directory))
            return (0, 0);
        long bytes = 0;
        int files = 0;
        foreach (string record in System.IO.Directory.EnumerateFiles(directory, "*.json"))
        {
            string data = System.IO.Path.ChangeExtension(record, ".dat");
            try
            {
                if (File.Exists(data))
                {
                    bytes += new FileInfo(data).Length;
                    files++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file that disappears while it is measured is simply not counted.
            }
        }

        return (bytes, files);
    }

    private long ReadCounter()
    {
        try
        {
            string path = System.IO.Path.Combine(_directory, CounterFileName);
            if (File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                && value is > 0 and <= long.MaxValue - ReservationSize)
                return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The upload id counter could not be read; ids continue after the highest record.");
        }

        return 1;
    }

    private static void MoveAside(string file)
    {
        try
        {
            File.Move(file, file + ".damaged", overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave it in place; it is skipped again next time.
        }
    }
}

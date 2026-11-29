using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Drivio.Mount.WinFsp.Windows;

namespace Drivio.Mount.WinFsp;

/// <summary>One mount made by a mounter of this product, as recorded for the clean-up after a crash.</summary>
internal sealed record MountJournalEntry
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The process that made the mount.</summary>
    public required int ProcessId { get; init; }

    /// <summary>When that process started (UTC), to tell a reused process id apart.</summary>
    public required DateTime ProcessStartUtc { get; init; }

    /// <summary>The letter of a letter mount.</summary>
    public char? Letter { get; init; }

    /// <summary>The folder of a folder mount.</summary>
    public string? FolderPath { get; init; }

    /// <summary>Where the letter or folder leads (DOS device target or link target).</summary>
    public string? DeviceTarget { get; init; }

    /// <summary>The attributes of an empty mount folder that existed before the mount and must be put back.</summary>
    public FileAttributes? RecreateFolderAttributes { get; init; }

    /// <summary>The shell registrations of the mount.</summary>
    public ShellRegistrationRecord? Registrations { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<MountJournalEntry>))]
internal sealed partial class MountJournalJsonContext : JsonSerializerContext;

/// <summary>
/// The record of the mounts this product made in the current Windows session, kept in a small file so
/// that leftovers of a crashed run can be proven to be this product's own. Thread-safe. A journal without
/// a directory records nothing.
/// </summary>
internal sealed class MountJournal
{
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly string? _file;
    private readonly ILogger _logger;

    /// <summary>Creates the journal.</summary>
    /// <param name="directory">The folder of the journal file; <see langword="null"/> disables the journal.</param>
    /// <param name="sessionId">The Windows session id, part of the file name.</param>
    /// <param name="logger">The logger.</param>
    public MountJournal(string? directory, int sessionId, ILogger logger)
    {
        _logger = logger;
        _file = directory is null ? null : Path.Combine(directory, $"mounter-session{sessionId}.json");
    }

    /// <summary>The journal file, or <see langword="null"/> when disabled.</summary>
    public string? FilePath => _file;

    /// <summary>Reads every entry.</summary>
    /// <returns>The entries; empty when the journal is disabled, absent or unreadable.</returns>
    public IReadOnlyList<MountJournalEntry> Load()
    {
        lock (_gate)
            return LoadLocked();
    }

    /// <summary>Adds or replaces the entry of a drive made by this process.</summary>
    /// <param name="entry">The entry.</param>
    public void Upsert(MountJournalEntry entry)
    {
        lock (_gate)
        {
            if (_file is null)
                return;

            List<MountJournalEntry> entries = LoadLocked();
            entries.RemoveAll(existing => existing.DriveId == entry.DriveId && existing.ProcessId == entry.ProcessId);
            entries.Add(entry);
            SaveLocked(entries);
        }
    }

    /// <summary>Removes entries.</summary>
    /// <param name="match">Selects the entries to remove.</param>
    public void Remove(Predicate<MountJournalEntry> match)
    {
        lock (_gate)
        {
            if (_file is null)
                return;

            List<MountJournalEntry> entries = LoadLocked();
            if (entries.RemoveAll(match) > 0)
                SaveLocked(entries);
        }
    }

    /// <summary>Tells whether the process that wrote an entry is still running.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="true"/> when a process with the same id and start time exists.</returns>
    public static bool IsOwnerAlive(MountJournalEntry entry)
    {
        try
        {
            using Process process = Process.GetProcessById(entry.ProcessId);
            if (process.HasExited)
                return false;
            return (process.StartTime.ToUniversalTime() - entry.ProcessStartUtc).Duration() <= StartTimeTolerance;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // A process we may not inspect is not one of ours.
            return false;
        }
    }

    private List<MountJournalEntry> LoadLocked()
    {
        if (_file is null || !File.Exists(_file))
            return [];

        try
        {
            using FileStream stream = File.OpenRead(_file);
            return JsonSerializer.Deserialize(stream, MountJournalJsonContext.Default.ListMountJournalEntry) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.JournalUnreadable(_logger, ex);
            return [];
        }
    }

    private void SaveLocked(List<MountJournalEntry> entries)
    {
        if (_file is null)
            return;

        try
        {
            if (entries.Count == 0)
            {
                File.Delete(_file);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string temporary = _file + ".tmp";
            using (FileStream stream = File.Create(temporary))
                JsonSerializer.Serialize(stream, entries, MountJournalJsonContext.Default.ListMountJournalEntry);
            File.Move(temporary, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.JournalUnwritable(_logger, ex);
        }
    }
}

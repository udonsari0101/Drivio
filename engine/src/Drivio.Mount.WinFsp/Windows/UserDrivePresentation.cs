using System.Runtime.Versioning;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>Registers the current user's icon and network label for volumes mounted by the machine service.</summary>
/// <remarks>
/// The service cannot write the interactive user's shell settings. The records are kept separately from the
/// mount journal so the user's engine can restore prior values after a crash without touching a service mount.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class UserDrivePresentation
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ShellRegistrationRecord> _records = [];
    private readonly Dictionary<Guid, PresentationSignature> _signatures = [];
    private readonly ILogger _logger;
    private readonly string _journal;

    /// <summary>Creates the presenter and removes registrations left by a crashed user engine.</summary>
    /// <param name="runtimeDirectory">The current user's runtime directory.</param>
    /// <param name="logger">The logger.</param>
    public UserDrivePresentation(string runtimeDirectory, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeDirectory);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _journal = Path.Combine(runtimeDirectory, "public-shell.json");
        foreach (ShellRegistrationRecord record in ReadJournal())
        {
            ShellRegistrations.Remove(record, _logger);
        }

        WriteJournal();
    }

    /// <summary>Applies the icon and label of a service-hosted drive in this user's shell.</summary>
    /// <param name="drive">The drive and its live mount.</param>
    /// <param name="icon">The icon selected by the drive's settings, or <see langword="null"/>.</param>
    public void Apply(DriveSnapshot drive, DriveIcon? icon)
    {
        ArgumentNullException.ThrowIfNull(drive);
        lock (_gate)
        {
            Guid id = drive.Definition.Id;
            DriveMountInfo? currentMount = drive.Status.State == DriveState.Connected ? drive.Status.Mount : null;
            var signature = new PresentationSignature(currentMount?.Letter, currentMount?.UncPath, icon, drive.Definition.DisplayLabel);
            if (_signatures.TryGetValue(id, out PresentationSignature? old) && old == signature)
            {
                return;
            }

            RemoveLocked(id);
            if (drive.Status.State != DriveState.Connected || drive.Status.Mount is not { Letter: { } letter } mount)
            {
                // Nothing to register for a drive that is not connected: this state is fully applied.
                _signatures[id] = signature;
                WriteJournal();
                return;
            }

            var record = new ShellRegistrationRecord { DriveId = id };
            bool complete = true;
            if (icon is not null)
            {
                try
                {
                    record = ShellRegistrations.RegisterIcon(record, letter, icon);
                }
                catch (IOException exception)
                {
                    complete = false;
                    _logger.LogWarning(exception, "The icon of public drive {DriveId} could not be registered.", id);
                }
            }

            if (mount.Kind.Appearance == MountAppearance.NetworkDrive && mount.UncPath is { } unc && TryPrefix(unc, out UncPrefix? prefix))
            {
                try
                {
                    record = ShellRegistrations.RegisterLabel(record, prefix, drive.Definition.DisplayLabel);
                }
                catch (IOException exception)
                {
                    complete = false;
                    _logger.LogWarning(exception, "The label of public drive {DriveId} could not be registered.", id);
                }
            }

            if (!record.IsEmpty)
            {
                _records[id] = record;
            }

            // Cache the signature only when every part registered, so a transient failure is retried on the
            // next apply of the same drive instead of being treated as already applied.
            if (complete)
            {
                _signatures[id] = signature;
            }

            WriteJournal();
        }
    }

    /// <summary>Restores the shell values that were present before one drive was registered.</summary>
    public void Remove(Guid driveId)
    {
        lock (_gate)
        {
            RemoveLocked(driveId);
            WriteJournal();
        }
    }

    /// <summary>Restores every value this presenter registered.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            foreach (Guid id in _records.Keys.ToArray())
            {
                RemoveLocked(id);
            }

            WriteJournal();
        }
    }

    private void RemoveLocked(Guid id)
    {
        _signatures.Remove(id);
        if (_records.Remove(id, out ShellRegistrationRecord? record))
        {
            ShellRegistrations.Remove(record, _logger);
        }
    }

    private IReadOnlyList<ShellRegistrationRecord> ReadJournal()
    {
        try
        {
            if (!File.Exists(_journal))
            {
                return [];
            }

            using FileStream stream = File.OpenRead(_journal);
            return JsonSerializer.Deserialize(stream, UserDrivePresentationJsonContext.Default.ListShellRegistrationRecord) ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(exception, "The public-drive shell journal could not be read.");
            return [];
        }
    }

    private void WriteJournal()
    {
        try
        {
            if (_records.Count == 0)
            {
                try
                {
                    File.Delete(_journal);
                }
                catch (DirectoryNotFoundException)
                {
                    // A fresh profile has no journal directory yet.
                }
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_journal)!);
            string temporary = _journal + ".tmp";
            using (FileStream stream = File.Create(temporary))
            {
                JsonSerializer.Serialize(stream, _records.Values.ToList(), UserDrivePresentationJsonContext.Default.ListShellRegistrationRecord);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _journal, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The public-drive shell journal could not be written.");
        }
    }

    private static bool TryPrefix(string unc, [NotNullWhen(true)] out UncPrefix? prefix)
    {
        prefix = null;
        string[] parts = unc.TrimStart('\\').Split('\\');
        return parts.Length == 2 && UncPrefix.TryCreate(parts[0], parts[1], out prefix);
    }

    private sealed record PresentationSignature(char? Letter, string? UncPath, DriveIcon? Icon, string Label);
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<ShellRegistrationRecord>))]
internal sealed partial class UserDrivePresentationJsonContext : JsonSerializerContext;

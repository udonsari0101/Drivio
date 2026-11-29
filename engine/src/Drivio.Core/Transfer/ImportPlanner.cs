using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;

namespace Drivio.Core.Transfer;

/// <summary>
/// The identity by which an import recognises a drive it already has: storage kind, account part, mount
/// mode (letter or folder), drive name and account. Two drives with equal keys are duplicates.
/// </summary>
/// <remarks>
/// Storage key and sub-kind are compared ordinally; name and account ignoring case and surrounding white
/// space. The mount point itself (which letter, which folder) is deliberately not part of the key - only
/// whether it is a letter or a folder - so that the same drive on another letter is still recognised.
/// </remarks>
public readonly struct DriveDuplicateKey : IEquatable<DriveDuplicateKey>
{
    /// <summary>Creates a key from its parts.</summary>
    /// <param name="storageKey">The catalogue key of the storage kind; <see langword="null"/> counts as empty.</param>
    /// <param name="subKind">The account part; <see langword="null"/> or empty for none.</param>
    /// <param name="isLetterMount">True for a letter mount, false for a folder mount.</param>
    /// <param name="name">The drive name; <see langword="null"/> counts as empty.</param>
    /// <param name="account">The account identity; <see langword="null"/> counts as empty.</param>
    public DriveDuplicateKey(string? storageKey, string? subKind, bool isLetterMount, string? name, string? account)
    {
        StorageKey = storageKey ?? string.Empty;
        SubKind = string.IsNullOrEmpty(subKind) ? null : subKind;
        IsLetterMount = isLetterMount;
        Name = (name ?? string.Empty).Trim();
        Account = (account ?? string.Empty).Trim();
    }

    /// <summary>The catalogue key of the storage kind.</summary>
    public string StorageKey { get; }

    /// <summary>The account part; <see langword="null"/> when the kind has none.</summary>
    public string? SubKind { get; }

    /// <summary>True for a letter mount, false for a folder mount.</summary>
    public bool IsLetterMount { get; }

    /// <summary>The drive name, trimmed.</summary>
    public string Name { get; }

    /// <summary>The account identity (<see cref="DriveDefinition.GetAccountIdentity"/>), trimmed; empty when the drive names none.</summary>
    public string Account { get; }

    /// <summary>The key of a drive definition.</summary>
    /// <param name="definition">The definition; must not be <see langword="null"/>.</param>
    /// <returns>The key built from <see cref="DriveDefinition.StorageKey"/>, <see cref="DriveDefinition.SubKind"/>, the mount target, <see cref="DriveDefinition.Name"/> and <see cref="DriveDefinition.GetAccountIdentity"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static DriveDuplicateKey From(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new DriveDuplicateKey(
            definition.StorageKey,
            definition.SubKind,
            definition.Mount.IsLetterMount,
            definition.Name,
            definition.GetAccountIdentity());
    }

    /// <summary>Compares two keys by the rules in the type remarks.</summary>
    /// <param name="other">The other key.</param>
    /// <returns><see langword="true"/> when the two keys denote the same drive.</returns>
    public bool Equals(DriveDuplicateKey other) =>
        IsLetterMount == other.IsLetterMount
        && string.Equals(StorageKey ?? string.Empty, other.StorageKey ?? string.Empty, StringComparison.Ordinal)
        && string.Equals(SubKind, other.SubKind, StringComparison.Ordinal)
        && string.Equals(Name ?? string.Empty, other.Name ?? string.Empty, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Account ?? string.Empty, other.Account ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DriveDuplicateKey other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(
        IsLetterMount,
        StringComparer.Ordinal.GetHashCode(StorageKey ?? string.Empty),
        SubKind is null ? 0 : StringComparer.Ordinal.GetHashCode(SubKind),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Name ?? string.Empty),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Account ?? string.Empty));

    /// <summary>Compares two keys.</summary>
    /// <param name="left">First key.</param>
    /// <param name="right">Second key.</param>
    /// <returns><see langword="true"/> when equal.</returns>
    public static bool operator ==(DriveDuplicateKey left, DriveDuplicateKey right) => left.Equals(right);

    /// <summary>Compares two keys.</summary>
    /// <param name="left">First key.</param>
    /// <param name="right">Second key.</param>
    /// <returns><see langword="true"/> when different.</returns>
    public static bool operator !=(DriveDuplicateKey left, DriveDuplicateKey right) => !left.Equals(right);

    /// <summary>Returns the parts separated by vertical bars, for logs. Contains the account text.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        $"{StorageKey}|{SubKind}|{(IsLetterMount ? "letter" : "folder")}|{Name}|{Account}";
}

/// <summary>What the import planner needs to know about this installation.</summary>
public sealed record ImportEnvironment
{
    /// <summary>The drives that exist. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveDefinition> ExistingDrives { get; init; } = [];

    /// <summary>
    /// The state of the machine's drive letters (<see cref="IVolumeMounter.GetDriveLettersAsync"/>);
    /// <see langword="null"/> when unknown - only letters named by drives then count as taken.
    /// </summary>
    public IReadOnlyList<DriveLetterInfo>? Letters { get; init; }

    /// <summary>The capability profile, for the notes about options that cannot be honoured here; <see langword="null"/> skips those notes.</summary>
    public ICapabilityProfile? Capabilities { get; init; }

    /// <summary>The application settings that will be in force after the import, for the same notes; <see langword="null"/> skips the checks that depend on them.</summary>
    public AppSettings? Settings { get; init; }
}

/// <summary>The decisions of the import planner.</summary>
public sealed record ImportPlan
{
    /// <summary>One entry per drive of the bundle, in bundle order, with outcome <see cref="ImportDriveOutcome.Imported"/> (to be stored) or one of the skip outcomes. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ImportDriveResult> Drives { get; init; } = [];

    /// <summary>The ids of the existing drives to remove before anything is stored (all of them in replace-all mode, none otherwise). Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> DrivesToRemove { get; init; } = [];

    /// <summary>The definitions to store, in the order to store them.</summary>
    public IEnumerable<DriveDefinition> DrivesToStore =>
        Drives.Where(drive => drive is { Outcome: ImportDriveOutcome.Imported, Definition: not null }).Select(drive => drive.Definition!);
}

/// <summary>
/// Decides, without touching anything, which drives of a bundle are imported and how they are adjusted to
/// this installation. Pure and thread-safe; the engine's import and its preview both run it.
/// </summary>
public static class ImportPlanner
{
    /// <summary>Plans the import of a list of drive definitions.</summary>
    /// <remarks>
    /// For each incoming drive, in bundle order:
    /// <list type="number">
    /// <item><description>The definition is normalised (<see cref="DriveDefinitionNormalizer"/>) and its owner is cleared.</description></item>
    /// <item><description><b>Duplicate.</b> When its <see cref="DriveDuplicateKey"/> equals that of an existing drive (merge mode
    /// only) or of a drive accepted earlier in this plan, it is skipped as
    /// <see cref="ImportDriveOutcome.SkippedDuplicate"/>.</description></item>
    /// <item><description><b>Validity.</b> The definition is checked by <see cref="DriveDefinitionValidator"/> on its own
    /// (unknown storage kinds allowed, connection form not checked). Errors skip it as
    /// <see cref="ImportDriveOutcome.SkippedInvalid"/>; warnings become notes.</description></item>
    /// <item><description><b>Id.</b> An id that an existing or accepted drive already has is replaced by a new one.</description></item>
    /// <item><description><b>Name.</b> A name that a different drive already has gets a counter
    /// (<see cref="DriveNaming.GetUniqueName"/>), with a note.</description></item>
    /// <item><description><b>Letter.</b> A letter mount with a fixed letter keeps it when the letter is free on the machine and
    /// not named by another drive; otherwise it gets the highest free offered letter, with a note. When
    /// no offered letter is free - also for a drive with an automatic letter - the drive is skipped as
    /// <see cref="ImportDriveOutcome.SkippedNoFreeLetter"/>. In replace-all mode the letters of the drives
    /// that will be removed count as free.</description></item>
    /// <item><description><b>Folder.</b> A folder mount whose folder another drive already names is skipped as invalid.</description></item>
    /// <item><description><b>Position.</b> Accepted drives are appended to the list in bundle order.</description></item>
    /// <item><description><b>Capabilities.</b> With a capability profile, every option the machine cannot honour
    /// (<see cref="DriveOptionResolver.Resolve"/>) and an unusable storage kind become notes. The stored
    /// options are not changed.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="incoming">The drives of the bundle, in bundle order; must not be <see langword="null"/>.</param>
    /// <param name="mode">Merge or replace.</param>
    /// <param name="environment">This installation; <see langword="null"/> means an empty one.</param>
    /// <param name="newId">Creates the ids for drives whose id is taken; <see langword="null"/> uses <see cref="Guid.NewGuid"/>.</param>
    /// <returns>The plan. No entry has the outcome <see cref="ImportDriveOutcome.Failed"/>: that can only happen while storing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="incoming"/> is <see langword="null"/>.</exception>
    public static ImportPlan Plan(
        IReadOnlyList<DriveDefinition> incoming,
        ImportMode mode,
        ImportEnvironment? environment = null,
        Func<Guid>? newId = null)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        environment ??= new ImportEnvironment();
        newId ??= Guid.NewGuid;

        bool replaceAll = mode == ImportMode.ReplaceAll;
        IReadOnlyList<DriveDefinition> kept = replaceAll ? [] : environment.ExistingDrives;

        var byKey = new Dictionary<DriveDuplicateKey, Guid>();
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var takenLetters = new HashSet<char>();
        int nextOrder = 0;

        foreach (DriveDefinition existing in kept)
        {
            byKey.TryAdd(DriveDuplicateKey.From(existing), existing.Id);
            ids.Add(existing.Id);
            names.Add((existing.Name ?? string.Empty).Trim());
            nextOrder = Math.Max(nextOrder, existing.Order + 1);
            if (existing.Mount is { Target: MountTargetKind.Folder, FolderPath: { } folder })
            {
                folders.Add(folder.Trim().TrimEnd('\\'));
            }
            else if (existing.Mount is { Target: MountTargetKind.DriveLetter, Letter: { } letter })
            {
                takenLetters.Add(char.ToUpperInvariant(letter));
            }
        }

        if (environment.Letters is { } machineLetters)
        {
            foreach (DriveLetterInfo info in machineLetters)
            {
                // In replace-all mode the product's own mounts disappear before anything is stored.
                bool free = info.IsAvailable || (replaceAll && info.Use == DriveLetterUse.OwnMount);
                if (!free)
                {
                    takenLetters.Add(char.ToUpperInvariant(info.Letter));
                }
            }
        }

        var results = new List<ImportDriveResult>(incoming.Count);
        foreach (DriveDefinition source in incoming)
        {
            results.Add(PlanOne(source, environment, newId, byKey, ids, names, folders, takenLetters, ref nextOrder));
        }

        return new ImportPlan
        {
            Drives = results,
            DrivesToRemove = replaceAll ? [.. environment.ExistingDrives.Select(drive => drive.Id)] : [],
        };
    }

    private static ImportDriveResult PlanOne(
        DriveDefinition source,
        ImportEnvironment environment,
        Func<Guid> newId,
        Dictionary<DriveDuplicateKey, Guid> byKey,
        HashSet<Guid> ids,
        HashSet<string> names,
        HashSet<string> folders,
        HashSet<char> takenLetters,
        ref int nextOrder)
    {
        ImportDriveResult Result(ImportDriveOutcome outcome) => new()
        {
            SourceId = source.Id,
            Name = source.Name ?? string.Empty,
            StorageKey = source.StorageKey ?? string.Empty,
            Outcome = outcome,
        };

        Drivio.Core.Policy.MachinePolicy? policy = environment.Capabilities?.Facts.Policy;
        DriveDefinition definition = DriveDefinitionNormalizer.Normalize(source with { OwnerSid = null }, machinePolicy: policy);
        DriveDuplicateKey key = DriveDuplicateKey.From(definition);
        if (byKey.TryGetValue(key, out Guid duplicateOf))
        {
            return Result(ImportDriveOutcome.SkippedDuplicate) with { DuplicateOf = duplicateOf };
        }

        var notes = new List<ImportNote>();
        DriveValidationResult validation = DriveDefinitionValidator.Validate(
            definition,
            new DriveValidationContext { AllowUnknownStorage = true, ValidateProviderSettings = false, Policy = policy });
        if (!validation.IsValid)
        {
            return Result(ImportDriveOutcome.SkippedInvalid) with { ValidationErrors = [.. validation.Errors] };
        }

        foreach (DriveValidationError warning in validation.Warnings)
        {
            if (warning.Code == DriveValidationCode.UnknownStorage)
            {
                continue; // reported below as StorageUnavailable, with the capability reason
            }

            notes.Add(new ImportNote
            {
                Kind = ImportNoteKind.Warning,
                MessageKey = warning.MessageKey,
                Arguments = warning.Arguments,
                OptionKey = warning.Key,
            });
        }

        DriveMountOptions mount = definition.Mount;
        if (mount.Target == MountTargetKind.Folder)
        {
            string folder = (mount.FolderPath ?? string.Empty).Trim().TrimEnd('\\');
            if (folders.Contains(folder))
            {
                return Result(ImportDriveOutcome.SkippedInvalid) with
                {
                    ValidationErrors =
                    [
                        new DriveValidationError
                        {
                            Key = DriveOptionKeys.MountFolder,
                            Code = DriveValidationCode.Duplicate,
                            MessageKey = DriveStringKeys.Validation.FolderDuplicate,
                            Arguments = [folder],
                        },
                    ],
                };
            }

            folders.Add(folder);
        }
        else
        {
            char? free = DriveLetters.ChooseDefault(null, takenLetters);
            if (free is null)
            {
                return Result(ImportDriveOutcome.SkippedNoFreeLetter);
            }

            if (mount.Letter is { } wanted)
            {
                if (takenLetters.Contains(wanted))
                {
                    notes.Add(new ImportNote
                    {
                        Kind = ImportNoteKind.LetterReassigned,
                        MessageKey = TransferStringKeys.Notes.LetterReassigned,
                        Arguments = [wanted.ToString(), free.Value.ToString()],
                        OptionKey = DriveOptionKeys.MountLetter,
                    });
                    definition = definition with { Mount = mount with { Letter = free } };
                    wanted = free.Value;
                }

                takenLetters.Add(wanted);
            }
        }

        if (definition.Id == Guid.Empty || ids.Contains(definition.Id))
        {
            definition = definition with { Id = newId() };
        }

        if (names.Contains(definition.Name))
        {
            string unique = DriveNaming.GetUniqueName(definition.Name, names);
            notes.Add(new ImportNote
            {
                Kind = ImportNoteKind.NameChanged,
                MessageKey = TransferStringKeys.Notes.NameChanged,
                Arguments = [definition.Name, unique],
                OptionKey = DriveOptionKeys.Name,
            });
            definition = definition with { Name = unique };
        }

        definition = definition with { Order = nextOrder++ };

        if (environment.Capabilities is { } capabilities)
        {
            EffectiveDriveOptions effective = DriveOptionResolver.Resolve(definition, capabilities, environment.Settings);
            if (!effective.Storage.IsAvailable)
            {
                notes.Add(new ImportNote
                {
                    Kind = ImportNoteKind.StorageUnavailable,
                    MessageKey = TransferStringKeys.Notes.StorageUnavailable,
                    Arguments = [definition.StorageKey],
                    OptionKey = DriveOptionKeys.Storage,
                    Reason = effective.Storage,
                });
            }

            foreach (UnhonouredOption option in effective.Unhonoured)
            {
                notes.Add(new ImportNote
                {
                    Kind = ImportNoteKind.OptionNotHonoured,
                    MessageKey = TransferStringKeys.Notes.OptionNotHonoured,
                    OptionKey = option.OptionKey,
                    Reason = option.Reason,
                    FallbackKey = option.FallbackKey,
                });
            }
        }

        byKey[key] = definition.Id;
        ids.Add(definition.Id);
        names.Add(definition.Name);

        return Result(ImportDriveOutcome.Imported) with { Definition = definition, Notes = notes };
    }
}

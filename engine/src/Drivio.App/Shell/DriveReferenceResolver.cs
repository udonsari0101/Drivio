using Drivio.Core.Drives;
using Drivio.Core.Hosting;

namespace Drivio.App.Shell;

/// <summary>Finds the drive a command line names. Pure.</summary>
internal static class DriveReferenceResolver
{
    /// <summary>Resolves a reference against the drive list.</summary>
    /// <param name="reference">The reference as parsed from the command line.</param>
    /// <param name="drives">The drives.</param>
    /// <returns>
    /// The drive, or the string key of the refusal: <see cref="HostingStringKeys.Activation.RefusedDriveNotFound"/>
    /// when nothing matches, <see cref="HostingStringKeys.Activation.RefusedDriveAmbiguous"/> when several drives
    /// match a name or a one-letter text matches both a letter and a name.
    /// </returns>
    public static (DriveSnapshot? Drive, string? RefusalKey) Resolve(DriveReference reference, IReadOnlyList<DriveSnapshot> drives)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(drives);

        if (reference.Id is { } id)
        {
            DriveSnapshot? byId = drives.FirstOrDefault(drive => drive.Definition.Id == id);
            return byId is null ? (null, HostingStringKeys.Activation.RefusedDriveNotFound) : (byId, null);
        }

        var byName = drives
            .Where(drive => string.Equals(drive.Definition.Name, reference.Text, StringComparison.OrdinalIgnoreCase)
                || string.Equals(drive.Definition.DisplayLabel, reference.Text, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (reference.Letter is { } letter)
        {
            var byLetter = drives.Where(drive => GetLetter(drive) == letter).ToList();
            if (byLetter.Count == 1 && byName.Count == 0)
            {
                return (byLetter[0], null);
            }

            if (byLetter.Count + byName.Count > 1 || (byLetter.Count == 1 && byName.Count > 0 && !ReferenceEquals(byLetter[0], byName[0])))
            {
                return (null, HostingStringKeys.Activation.RefusedDriveAmbiguous);
            }

            if (byLetter.Count == 0 && byName.Count == 0)
            {
                return (null, HostingStringKeys.Activation.RefusedDriveNotFound);
            }

            return (byLetter.Count == 1 ? byLetter[0] : byName[0], null);
        }

        return byName.Count switch
        {
            0 => (null, HostingStringKeys.Activation.RefusedDriveNotFound),
            1 => (byName[0], null),
            _ => (null, HostingStringKeys.Activation.RefusedDriveAmbiguous),
        };
    }

    private static char? GetLetter(DriveSnapshot drive) =>
        drive.Status.Mount?.Letter ?? (drive.Definition.Mount.Letter is { } stored ? char.ToUpperInvariant(stored) : null);
}

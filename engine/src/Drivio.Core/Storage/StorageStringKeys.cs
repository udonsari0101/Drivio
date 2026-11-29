namespace Drivio.Core.Storage;

/// <summary>
/// Every string key the storage contracts produce: one message per <see cref="StorageErrorKind"/>, shown
/// wherever a failure of a storage is reported - in a drive's status, in the connection-error dialog, next
/// to a field of the drive form, in a notice.
/// </summary>
/// <remarks>
/// The keys are derived from the kinds (<see cref="StorageErrorKindExtensions.GetMessageKey"/>): the prefix
/// <see cref="ErrorPrefix"/> followed by the dot-separated lower-case words of the kind. The contracts carry
/// keys only; the user interface owns the texts.
/// </remarks>
public static class StorageStringKeys
{
    /// <summary>The prefix of every storage error key.</summary>
    public const string ErrorPrefix = "error.storage.";

    /// <summary>The SSH server refused to start the SFTP subsystem.</summary>
    public const string SftpSubsystemUnavailable = "error.storage.sftp.subsystem.unavailable";

    /// <summary>Every key the storage contracts produce, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The message key of a storage error kind; the same as <see cref="StorageErrorKindExtensions.GetMessageKey"/>.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The key; <c>error.storage.unknown</c> for <see cref="StorageErrorKind.Unknown"/> and undefined values.</returns>
    public static string Error(StorageErrorKind kind) => kind.GetMessageKey();

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (StorageErrorKind kind in Enum.GetValues<StorageErrorKind>())
        {
            keys.Add(kind.GetMessageKey());
        }
        keys.Add(SftpSubsystemUnavailable);

        return Array.AsReadOnly(keys.ToArray());
    }
}

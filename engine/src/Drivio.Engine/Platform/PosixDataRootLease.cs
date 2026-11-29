using System.Runtime.Versioning;

namespace Drivio.Engine.Platform;

internal static class PosixDataRootLease
{
    [UnsupportedOSPlatform("windows")]
    public static FileStream Open(string root)
    {
        DirectoryInfo directory = PrivateDirectory.EnsureExists(root);
        if (!PrivateDirectory.IsRestrictedToCurrentUser(directory.FullName))
        {
            throw new UnauthorizedAccessException("The Drivio data folder must belong to a private user profile.");
        }

        string file = Path.Combine(directory.FullName, ".engine.lock");
        if (new FileInfo(file).LinkTarget is not null)
        {
            throw new UnauthorizedAccessException("The Drivio data lock may not be a symbolic link.");
        }

        try
        {
            return new FileStream(file, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (IOException exception)
        {
            throw new IOException("The Drivio data folder is in use or its lock could not be opened.", exception);
        }
    }
}

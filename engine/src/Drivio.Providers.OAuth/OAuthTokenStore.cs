using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth;

/// <summary>Writes tokens through <see cref="ISecretAccessor"/>, the only place they are kept.</summary>
internal static class OAuthTokenStore
{
    /// <summary>Replaces every token key of the drive with <paramref name="token"/> (a sign-in that issued no refresh token must not keep an old one).</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the secrets cannot be written.</exception>
    public static void Replace(ISecretAccessor secrets, OAuthToken token)
    {
        try
        {
            OAuthToken.Clear(secrets);
            token.Save(secrets);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StorageException)
        {
            throw new StorageException(StorageErrorKind.Unknown, "The tokens of the sign-in could not be stored.", exception);
        }
    }

    /// <summary>Removes every token of the drive.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the secrets cannot be written.</exception>
    public static void Clear(ISecretAccessor secrets)
    {
        try
        {
            OAuthToken.Clear(secrets);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StorageException)
        {
            throw new StorageException(StorageErrorKind.Unknown, "The tokens of the drive could not be removed.", exception);
        }
    }
}

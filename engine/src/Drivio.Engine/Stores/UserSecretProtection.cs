using System.Security.Cryptography;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Stores;

internal static class UserSecretProtection
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 1 + NonceSize + TagSize;
    private const byte Version = 1;
    private const UnixFileMode KeyPermissions = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static byte[] Protect(string directory, byte[] plaintext, byte[] context)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(plaintext, context, DataProtectionScope.CurrentUser);
        }

        byte[] key = ReadKey(directory, create: true);
        try
        {
            byte[] protectedBytes = new byte[HeaderSize + plaintext.Length];
            protectedBytes[0] = Version;
            Span<byte> nonce = protectedBytes.AsSpan(1, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(nonce, plaintext, protectedBytes.AsSpan(HeaderSize), protectedBytes.AsSpan(1 + NonceSize, TagSize), context);
            return protectedBytes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] Unprotect(string directory, byte[] protectedBytes, byte[] context)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(protectedBytes, context, DataProtectionScope.CurrentUser);
        }

        if (protectedBytes.Length <= HeaderSize || protectedBytes[0] != Version)
        {
            throw new CryptographicException("The protected secret has an unknown format.");
        }

        byte[] key = ReadKey(directory, create: false);
        byte[] plaintext = new byte[protectedBytes.Length - HeaderSize];
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(protectedBytes.AsSpan(1, NonceSize), protectedBytes.AsSpan(HeaderSize),
                protectedBytes.AsSpan(1 + NonceSize, TagSize), plaintext, context);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static byte[] ReadKey(string directory, bool create)
    {
        if (!PrivateDirectory.IsRestrictedToCurrentUser(directory))
        {
            throw new UnauthorizedAccessException("The secret directory must be private.");
        }

        string path = Path.Combine(directory, "key.v1");
        if (create && !File.Exists(path))
        {
            CreateKey(path);
        }

        var info = new FileInfo(path);
        if (info.LinkTarget is not null || !info.Exists || info.Length != KeySize
            || File.GetUnixFileMode(path) != KeyPermissions)
        {
            throw new UnauthorizedAccessException("The secret key is missing or has unsafe permissions.");
        }

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] key = new byte[KeySize];
        try
        {
            stream.ReadExactly(key);
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void CreateKey(string path)
    {
        string scratch = path + "." + Guid.NewGuid().ToString("N");
        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            using (var stream = new FileStream(scratch, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = KeyPermissions,
                Options = FileOptions.WriteThrough,
            }))
            {
                stream.Write(key);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(scratch, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A second process won publication. The caller verifies the published key.
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            File.Delete(scratch);
        }
    }
}

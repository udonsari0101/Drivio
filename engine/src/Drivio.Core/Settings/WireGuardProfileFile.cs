using System.Security.Cryptography;
using System.Text;

namespace Drivio.Core.Settings;

/// <summary>Reads a selected WireGuard client profile before it goes to the drive secret store.</summary>
public static class WireGuardProfileFile
{
    /// <summary>The maximum size of an imported profile, before decoding UTF-8.</summary>
    public const int MaxBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Returns the selected profile text, or null for a file that isn't a WireGuard configuration.</summary>
    public static async Task<string?> TryReadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (length is <= 0 or > MaxBytes)
        {
            return null;
        }

        byte[] buffer = new byte[(int)length];
        try
        {
            int count = await file.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false);
            if (count != buffer.Length)
            {
                return null;
            }

            string text = Utf8.GetString(buffer).TrimStart('\uFEFF');
            return text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase)
                && text.Contains("[Peer]", StringComparison.OrdinalIgnoreCase)
                && !text.Contains('\0') ? text : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}

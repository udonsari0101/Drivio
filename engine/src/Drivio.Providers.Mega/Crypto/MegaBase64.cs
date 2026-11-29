using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;

namespace Drivio.Providers.Mega.Crypto;

/// <summary>
/// The service's text form of binary values: URL-safe Base64 ('-' and '_') without padding. Decoding also
/// accepts padding and the standard alphabet, which some answers use.
/// </summary>
internal static class MegaBase64
{
    /// <summary>Encodes bytes without padding.</summary>
    public static string Encode(ReadOnlySpan<byte> data) => Base64Url.EncodeToString(data);

    /// <summary>Decodes text; fails with <see cref="FormatException"/> for text that is not Base64.</summary>
    public static byte[] Decode(string text) =>
        TryDecode(text, out byte[]? bytes) ? bytes : throw new FormatException("The value is not URL-safe Base64.");

    /// <summary>Decodes text; <c>false</c> for <c>null</c> or text that is not Base64.</summary>
    public static bool TryDecode([NotNullWhen(true)] string? text, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (text is null)
        {
            return false;
        }

        Span<char> normalized = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        int length = 0;
        foreach (char c in text)
        {
            switch (c)
            {
                case '=':
                    break;
                case '+':
                    normalized[length++] = '-';
                    break;
                case '/':
                    normalized[length++] = '_';
                    break;
                case ',':
                    // Some answers separate values with commas; such text is not one value.
                    return false;
                default:
                    if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    {
                        return false;
                    }

                    normalized[length++] = c;
                    break;
            }
        }

        if (length % 4 == 1)
        {
            return false;
        }

        try
        {
            bytes = Base64Url.DecodeFromChars(normalized[..length]);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

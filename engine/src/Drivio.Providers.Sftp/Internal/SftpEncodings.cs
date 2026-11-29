using System.Globalization;
using System.Text;
using Drivio.Core.Providers;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// Resolves the drive's file-name encoding (the catalogue's <see cref="FieldKeys.Charset"/> choice) to an
/// <see cref="Encoding"/> for file names on the wire.
/// </summary>
/// <remarks>
/// Names that cannot be written in the encoding fail instead of being replaced by '?', so that a file is
/// never created under a name the user did not choose. Bytes from the server that are not valid in the
/// encoding are decoded with the replacement character.
/// </remarks>
internal static class SftpEncodings
{
    private static readonly Lazy<bool> ProviderRegistered = new(static () =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    });

    /// <summary>The default when the setting is empty.</summary>
    public const string DefaultName = "utf-8";

    /// <summary>Bytes that are not valid in the encoding become U+FFFD, the Unicode replacement character.</summary>
    private static readonly DecoderFallback Replacement = new DecoderReplacementFallback("�");

    /// <summary>
    /// The encoding with the given name, or with the code page the catalogue lists for that name.
    /// <c>null</c> when neither is known on this machine.
    /// </summary>
    /// <param name="name">The stored choice value, for example <c>euc-kr</c>.</param>
    /// <param name="descriptor">The catalogue entry, whose choice list names the code page of each value.</param>
    public static Encoding? Resolve(string? name, ProviderDescriptor? descriptor)
    {
        string value = string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim();
        if (string.Equals(value, "utf-8", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "utf8", StringComparison.OrdinalIgnoreCase))
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        }

        _ = ProviderRegistered.Value;
        try
        {
            return Encoding.GetEncoding(value, EncoderFallback.ExceptionFallback, Replacement);
        }
        catch (ArgumentException)
        {
            // Not a name this machine knows; the catalogue states the code page next to each name.
        }

        string? detail = descriptor?.GetField(FieldKeys.Charset)?.Choices
            .FirstOrDefault(choice => string.Equals(choice.Value, value, StringComparison.OrdinalIgnoreCase))?.Detail;
        if (int.TryParse(detail, NumberStyles.None, CultureInfo.InvariantCulture, out int codePage))
        {
            try
            {
                return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, Replacement);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>Whether the encoding is UTF-8 (names are then limited to 255 bytes like on common servers).</summary>
    public static bool IsUtf8(Encoding encoding) => encoding.CodePage == Encoding.UTF8.CodePage;
}

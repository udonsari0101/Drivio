using System.Globalization;
using System.Security.Authentication;
using System.Text;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Providers.WebDav;

/// <summary>
/// How the WebDAV provider reads the fields of the WebDAV-style forms, for providers of other families that
/// share the form or compose the WebDAV provider (<see cref="WebDavProviderFactory.CreateComposed"/>) and must
/// address the same folder, trust the same TLS versions and apply the same time limit.
/// </summary>
/// <remarks>Pure functions; thread-safe.</remarks>
public static class WebDavConventions
{
    /// <summary>
    /// The path field as the WebDAV provider reads it: '\' as '/', empty, "." and ".." segments resolved, and a
    /// path pasted in percent-encoded form (copied from an address bar) decoded first - only when the whole
    /// text is encoded, so that a decoded name that merely contains '%' stays as it is.
    /// </summary>
    /// <param name="path">The value of the path field; <c>null</c> or blank for the server's root.</param>
    /// <returns>The decoded segments, in order; empty for the root.</returns>
    public static IReadOnlyList<string> SplitPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        string text = path.Trim().Replace('\\', '/');
        if (LooksPercentEncoded(text))
        {
            text = Uri.UnescapeDataString(text);
        }

        return ResolveSegments(text);
    }

    /// <summary>
    /// The path field as a decoded absolute path that starts and ends with '/' (<see cref="SplitPath"/> joined).
    /// </summary>
    /// <param name="path">The value of the path field; <c>null</c> or blank for the server's root.</param>
    public static string NormalizeRootPath(string? path) => Join(SplitPath(path));

    /// <summary>
    /// The TLS versions the WebDAV provider allows for a TLS choice of the form (<see cref="FieldKeys.TlsVersion"/>):
    /// the chosen minimum and every later version. <see cref="ChoiceValues.TlsAuto"/>, an unknown value and
    /// <c>null</c> give <see cref="SslProtocols.None"/>, which leaves the choice to the system.
    /// </summary>
    /// <param name="choice">The stored choice value.</param>
#pragma warning disable SYSLIB0039, CS0618 // Explicit legacy choice; Windows can still disable the protocol.
    public static SslProtocols ToSslProtocols(string? choice) => choice switch
    {
        ChoiceValues.Tls13 => SslProtocols.Tls13,
        ChoiceValues.Tls12 => SslProtocols.Tls12 | SslProtocols.Tls13,
        ChoiceValues.Tls11 => SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
        ChoiceValues.Tls10 => SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
        ChoiceValues.Ssl30 => SslProtocols.Ssl3 | SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
        _ => SslProtocols.None,
    };
#pragma warning restore SYSLIB0039, CS0618

    /// <summary>
    /// A certificate thumbprint as the drive stores it (<see cref="FieldKeys.CertificateThumbprint"/>): the hex
    /// digits only, upper case, so that <c>ab:cd:ef</c> and <c>ABCDEF</c> name the same certificate.
    /// </summary>
    /// <param name="thumbprint">The thumbprint in any common spelling.</param>
    /// <exception cref="ArgumentNullException"><paramref name="thumbprint"/> is <c>null</c>.</exception>
    public static string NormalizeThumbprint(string thumbprint)
    {
        ArgumentNullException.ThrowIfNull(thumbprint);
        var builder = new StringBuilder(thumbprint.Length);
        foreach (char c in thumbprint)
        {
            if (Uri.IsHexDigit(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The request time limit: the drive's own time-out field (<see cref="FieldKeys.TimeoutSeconds"/>) when it
    /// holds a positive number, otherwise the context's request limit (the field's catalogue default for
    /// drives, shorter for form requests), otherwise the engine's default.
    /// </summary>
    /// <param name="context">The drive's context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
    public static TimeSpan ResolveRequestTimeout(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Settings.TryGetValue(FieldKeys.TimeoutSeconds, out string? raw)
            && int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds)
            && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return context.Timeouts.Request > TimeSpan.Zero
            ? context.Timeouts.Request
            : TimeSpan.FromMilliseconds(EngineLimits.DefaultRemoteRequestTimeoutMilliseconds);
    }

    /// <summary>
    /// An already decoded path as an absolute path that starts and ends with '/': '\' as '/', empty, "." and
    /// ".." segments resolved, nothing decoded.
    /// </summary>
    internal static string NormalizeDecodedPath(string path) => Join(ResolveSegments(path.Trim().Replace('\\', '/')));

    private static string Join(IReadOnlyList<string> segments) =>
        segments.Count == 0 ? "/" : "/" + string.Join('/', segments) + "/";

    private static List<string> ResolveSegments(string text)
    {
        var segments = new List<string>();
        foreach (string segment in text.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        return segments;
    }

    private static bool LooksPercentEncoded(string text)
    {
        bool sawEscape = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length || !Uri.IsHexDigit(text[i + 1]) || !Uri.IsHexDigit(text[i + 2]))
                {
                    return false;
                }

                sawEscape = true;
            }
            else if (c == ' ' || c > '~')
            {
                // Spaces or non-ASCII next to escapes: the text is already decoded and merely contains '%'.
                return false;
            }
        }

        return sawEscape;
    }
}

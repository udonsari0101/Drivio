namespace Drivio.Providers.WebDav.Protocol;

/// <summary>
/// Turns the <c>href</c> of a multistatus response into a decoded absolute path. Accepts the three styles
/// servers use: an encoded absolute path (<c>/dav/a%20b/</c>), a full URL (<c>http://host/dav/a%20b/</c>,
/// IIS and some NAS firmwares) and an unencoded path (<c>/dav/a b/</c>, sloppy embedded servers).
/// </summary>
/// <remarks>
/// Once a server has been seen to send unencoded addresses, every later address of that server is taken as
/// sent, so that a name such as <c>100%25</c> is not decoded by mistake. Thread-safe.
/// </remarks>
internal sealed class HrefDecoder
{
    private int _unencoded;

    /// <summary>Whether the server was seen to send unencoded addresses.</summary>
    public bool ServerSendsUnencoded => Volatile.Read(ref _unencoded) == 1;

    /// <summary>
    /// Decodes an href. Relative references are resolved against <paramref name="requestPath"/>.
    /// The result starts with '/' and keeps a trailing slash when the href had one.
    /// </summary>
    /// <param name="href">The text of the <c>href</c> element.</param>
    /// <param name="requestPath">The decoded absolute path of the request, used for relative references.</param>
    /// <param name="learnedUnencoded">Set when this call was the first to see an unencoded address.</param>
    public string Decode(string href, string requestPath, out bool learnedUnencoded)
    {
        learnedUnencoded = false;
        string text = href.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            int authority = text.IndexOf("://", StringComparison.Ordinal) + 3;
            int pathStart = text.IndexOf('/', authority);
            text = pathStart < 0 ? "/" : text[pathStart..];
        }

        bool raw = ServerSendsUnencoded;
        if (!raw && ContainsCharactersAnEncodedUrlCannotHave(text))
        {
            raw = true;
            learnedUnencoded = Interlocked.Exchange(ref _unencoded, 1) == 0;
        }

        if (!raw)
        {
            int cut = text.AsSpan().IndexOfAny('?', '#');
            if (cut >= 0)
            {
                text = text[..cut];
            }

            text = Uri.UnescapeDataString(text);
        }

        if (text.Length == 0)
        {
            return requestPath;
        }

        if (text[0] != '/')
        {
            string folder = requestPath.EndsWith('/') ? requestPath : requestPath[..(requestPath.LastIndexOf('/') + 1)];
            text = folder + text;
        }

        return CollapseSlashes(text);
    }

    /// <summary>The path without its trailing slash; "/" stays "/".</summary>
    public static string TrimTrailingSlash(string path)
    {
        if (path.Length <= 1)
        {
            return path.Length == 0 ? "/" : path;
        }

        string trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    /// <summary>The parent of a path without trailing slash; "/" for top-level entries.</summary>
    public static string ParentOf(string trimmedPath)
    {
        int index = trimmedPath.LastIndexOf('/');
        return index <= 0 ? "/" : trimmedPath[..index];
    }

    /// <summary>The last segment of a path without trailing slash.</summary>
    public static string LastSegment(string trimmedPath) => trimmedPath[(trimmedPath.LastIndexOf('/') + 1)..];

    private static bool ContainsCharactersAnEncodedUrlCannotHave(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c <= ' ' || c > '~' || c is '"' or '<' or '>' or '\\' or '^' or '`' or '{' or '|' or '}')
            {
                return true;
            }

            if (c == '%' && (i + 2 >= text.Length || !Uri.IsHexDigit(text[i + 1]) || !Uri.IsHexDigit(text[i + 2])))
            {
                return true;
            }
        }

        return false;
    }

    private static string CollapseSlashes(string path)
    {
        if (!path.Contains("//", StringComparison.Ordinal))
        {
            return path;
        }

        var builder = new System.Text.StringBuilder(path.Length);
        char previous = '\0';
        foreach (char c in path)
        {
            if (c == '/' && previous == '/')
            {
                continue;
            }

            builder.Append(c);
            previous = c;
        }

        return builder.ToString();
    }
}

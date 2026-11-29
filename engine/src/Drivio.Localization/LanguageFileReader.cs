using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Localization;

/// <summary>
/// Reads language files: the format of the built-in languages and of the custom language file a user can
/// supply (<see cref="LanguageSettings.CustomLanguageFile"/>). The format is described in
/// <c>docs/custom-language-files.md</c>.
/// </summary>
/// <remarks>
/// <para><b>Format.</b> One JSON object in UTF-8 with three entries: <c>culture</c> (the culture name the
/// texts are written in, for example <c>ko</c> or <c>pt-BR</c>), <c>displayName</c> (the name to show for
/// the file; optional) and <c>strings</c> (an object that maps string keys to texts). Other top-level
/// entries are ignored. Comments and trailing commas are accepted. A byte-order mark is accepted, and so is
/// a file saved as UTF-16 with one.</para>
/// <para><b>Validation.</b> Reading never throws for anything the file contains or for the file being
/// missing or unreadable: the outcome says what happened, with one <see cref="LanguageFileProblem"/> per
/// finding. A problem of the file as a whole (not JSON, no culture, no <c>strings</c>) keeps it from being
/// used. A problem of one entry costs that entry only: an unknown key, a value that is not text and an
/// empty text are ignored; a text with a placeholder it cannot have is used and shows the placeholder as
/// written.</para>
/// <para>Stateless and thread-safe.</para>
/// </remarks>
public static class LanguageFileReader
{
    /// <summary>The largest file that is read, in bytes (4 MiB). The built-in languages are about a fortieth of it.</summary>
    public const int MaxFileBytes = 4 * 1024 * 1024;

    /// <summary>The largest number of problems one outcome lists.</summary>
    public const int MaxReportedProblems = 200;

    /// <summary>The name of the top-level entry with the culture name.</summary>
    public const string CultureProperty = "culture";

    /// <summary>The name of the top-level entry with the name to show for the file.</summary>
    public const string DisplayNameProperty = "displayName";

    /// <summary>The name of the top-level entry with the map from string key to text.</summary>
    public const string StringsProperty = "strings";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 16,
    };

    /// <summary>Reads a custom language file from disk.</summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>The outcome. A missing file is <see cref="LanguageFileState.NotFound"/>; a file that cannot be opened, or is too large, is <see cref="LanguageFileState.Unreadable"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is <see langword="null"/> or empty.</exception>
    public static LanguageFileReadResult ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        byte[] content;
        try
        {
            // Shared generously: the file is typically open in the editor its author is working in.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxFileBytes)
            {
                return TooLarge();
            }

            content = new byte[(int)stream.Length];
            stream.ReadExactly(content);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failed(LanguageFileState.NotFound, LanguageFileProblemKind.NotFound, [], $"The language file does not exist: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
            or NotSupportedException or ArgumentException)
        {
            return Failed(LanguageFileState.Unreadable, LanguageFileProblemKind.Unreadable, [], $"The language file could not be read: {exception.Message}");
        }

        return Parse(content, builtIn: false);
    }

    /// <summary>Reads a custom language file from disk without blocking the calling thread on the read.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The outcome, as for <see cref="ReadFile"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException">The read was cancelled.</exception>
    public static async ValueTask<LanguageFileReadResult> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] content;
        try
        {
            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > MaxFileBytes)
                {
                    return TooLarge();
                }

                content = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failed(LanguageFileState.NotFound, LanguageFileProblemKind.NotFound, [], $"The language file does not exist: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
            or NotSupportedException or ArgumentException)
        {
            return Failed(LanguageFileState.Unreadable, LanguageFileProblemKind.Unreadable, [], $"The language file could not be read: {exception.Message}");
        }

        return Parse(content, builtIn: false);
    }

    /// <summary>Reads a custom language file from a stream.</summary>
    /// <param name="stream">The content of the file; read to its end, not closed.</param>
    /// <returns>The outcome. A stream that fails while it is read is <see cref="LanguageFileState.Unreadable"/>.</returns>
    public static LanguageFileReadResult Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var buffer = new MemoryStream();
        try
        {
            byte[] chunk = new byte[81920];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > MaxFileBytes)
                {
                    return TooLarge();
                }

                buffer.Write(chunk, 0, read);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or ObjectDisposedException)
        {
            return Failed(LanguageFileState.Unreadable, LanguageFileProblemKind.Unreadable, [], $"The language file could not be read: {exception.Message}");
        }

        return Parse(buffer.ToArray(), builtIn: false);
    }

    /// <summary>Reads a custom language file from its bytes.</summary>
    /// <param name="content">The content of the file.</param>
    /// <returns>The outcome.</returns>
    public static LanguageFileReadResult Parse(ReadOnlyMemory<byte> content) =>
        content.Length > MaxFileBytes ? TooLarge() : Parse(content, builtIn: false);

    /// <summary>Reads a custom language file from its text.</summary>
    /// <param name="json">The content of the file.</param>
    /// <returns>The outcome.</returns>
    public static LanguageFileReadResult Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Parse(Encoding.UTF8.GetBytes(json).AsMemory());
    }

    /// <summary>
    /// Reads a language file. For a built-in language every entry with a text is kept as it stands - whether
    /// its key is known is what the tests of the resources establish - and no placeholder is checked.
    /// </summary>
    internal static LanguageFileReadResult Parse(ReadOnlyMemory<byte> content, bool builtIn)
    {
        var problems = new ProblemList();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(ToUtf8(content), DocumentOptions);
        }
        catch (JsonException exception)
        {
            string line = ((exception.LineNumber ?? 0) + 1).ToString(CultureInfo.InvariantCulture);
            string position = ((exception.BytePositionInLine ?? 0) + 1).ToString(CultureInfo.InvariantCulture);
            return Failed(
                LanguageFileState.InvalidFormat,
                LanguageFileProblemKind.NotJson,
                [line, position],
                $"The language file is not valid JSON (line {line}, position {position}): {exception.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Failed(
                    LanguageFileState.InvalidFormat, LanguageFileProblemKind.RootNotObject, [], "The top level of the language file is not a JSON object.");
            }

            if (!root.TryGetProperty(CultureProperty, out JsonElement cultureElement)
                || cultureElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(cultureElement.GetString()))
            {
                return Failed(
                    LanguageFileState.InvalidFormat, LanguageFileProblemKind.CultureMissing, [], $"The language file has no \"{CultureProperty}\" entry.");
            }

            string cultureText = cultureElement.GetString()!.Trim();
            if (!TryGetCulture(cultureText, out CultureInfo? culture))
            {
                return Failed(
                    LanguageFileState.InvalidFormat,
                    LanguageFileProblemKind.CultureInvalid,
                    [cultureText],
                    $"The \"{CultureProperty}\" entry of the language file is not a culture name: '{cultureText}'.");
            }

            string? displayName = null;
            if (root.TryGetProperty(DisplayNameProperty, out JsonElement displayElement))
            {
                if (displayElement.ValueKind == JsonValueKind.String)
                {
                    displayName = displayElement.GetString();
                }
                else
                {
                    problems.Add(LanguageFileProblemKind.DisplayNameInvalid, null, [], $"The \"{DisplayNameProperty}\" entry of the language file is not text.");
                }
            }

            if (!root.TryGetProperty(StringsProperty, out JsonElement stringsElement) || stringsElement.ValueKind != JsonValueKind.Object)
            {
                return Failed(
                    LanguageFileState.InvalidFormat,
                    LanguageFileProblemKind.StringsMissing,
                    [],
                    $"The language file has no \"{StringsProperty}\" object.");
            }

            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int unknown = 0;
            int ignored = 0;
            foreach (JsonProperty entry in stringsElement.EnumerateObject())
            {
                string key = entry.Name;
                if (!seen.Add(key))
                {
                    problems.Add(LanguageFileProblemKind.DuplicateKey, key, [key], $"The key '{key}' appears more than once; the last text is used.");
                }

                if (entry.Value.ValueKind != JsonValueKind.String)
                {
                    ignored++;
                    problems.Add(LanguageFileProblemKind.NotText, key, [key], $"The value of '{key}' is not text; the entry is ignored.");
                    continue;
                }

                string text = entry.Value.GetString()!;
                if (string.IsNullOrWhiteSpace(text))
                {
                    ignored++;
                    problems.Add(LanguageFileProblemKind.EmptyText, key, [key], $"The text of '{key}' is empty; the entry is ignored.");
                    continue;
                }

                if (!builtIn)
                {
                    if (!TextKeys.Contains(key))
                    {
                        unknown++;
                        ignored++;
                        problems.Add(LanguageFileProblemKind.UnknownKey, key, [key], $"The key '{key}' is not known; the entry is ignored.");
                        continue;
                    }

                    CheckPlaceholders(key, text, problems);
                }

                texts[key] = text;
            }

            return new LanguageFileReadResult
            {
                State = LanguageFileState.Loaded,
                Pack = new LanguagePack(culture, displayName, texts),
                Problems = problems.ToList(),
                UnknownKeyCount = unknown,
                IgnoredEntryCount = ignored,
            };
        }
    }

    /// <summary>Tells whether a text is the name of a culture a language file can be written in.</summary>
    /// <param name="name">The name as written; <c>_</c> is accepted in place of <c>-</c>.</param>
    /// <param name="culture">The culture, when the name is one.</param>
    /// <returns>False for the invariant culture, for a name longer than <see cref="LanguageSettings.MaxLanguageLength"/>, for a name that is not letters, digits and hyphens starting with a language code, and for a name the system rejects.</returns>
    internal static bool TryGetCulture(string? name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CultureInfo? culture)
    {
        culture = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string candidate = name.Trim().Replace('_', '-');
        if (candidate.Length > LanguageSettings.MaxLanguageLength || !IsCultureNameShape(candidate))
        {
            return false;
        }

        try
        {
            CultureInfo found = CultureInfo.GetCultureInfo(candidate);
            if (found.Name.Length == 0)
            {
                return false;
            }

            culture = found;
            return true;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    // "ko", "pt-BR", "zh-Hans-CN": a language code of two to eight letters, then parts of letters and digits.
    private static bool IsCultureNameShape(string name)
    {
        string[] parts = name.Split('-');
        if (parts[0].Length is < 2 or > 8 || !parts[0].All(char.IsAsciiLetter))
        {
            return false;
        }

        for (int index = 1; index < parts.Length; index++)
        {
            if (parts[index].Length is < 1 or > 8 || !parts[index].All(char.IsAsciiLetterOrDigit))
            {
                return false;
            }
        }

        return true;
    }

    private static void CheckPlaceholders(string key, string text, ProblemList problems)
    {
        TextTemplateInfo info = TextTemplate.Analyze(text);
        if (info.HasMalformedBrace)
        {
            problems.Add(
                LanguageFileProblemKind.MalformedPlaceholder, key, [key], $"The text of '{key}' has a brace that is not part of a placeholder.");
        }

        IReadOnlyList<string> names = TextKeys.GetArguments(key);
        int allowed = Math.Max(names.Count, BuiltInLanguages.GetPlaceholderCount(key));
        foreach (int index in info.Indexes)
        {
            if (index >= allowed)
            {
                string placeholder = "{" + index.ToString(CultureInfo.InvariantCulture) + "}";
                problems.Add(
                    LanguageFileProblemKind.UnknownPlaceholder,
                    key,
                    [key, placeholder],
                    $"The text of '{key}' uses the placeholder {placeholder}, but the text takes {allowed} value(s).");
            }
        }

        foreach (string name in info.Names)
        {
            if (!names.Contains(name, StringComparer.Ordinal))
            {
                string placeholder = "{" + name + "}";
                problems.Add(
                    LanguageFileProblemKind.UnknownPlaceholder,
                    key,
                    [key, placeholder],
                    $"The text of '{key}' uses the placeholder {placeholder}, which is not a value of this text.");
            }
        }
    }

    // Removes a UTF-8 byte-order mark and converts a UTF-16 file (as some editors save "Unicode") to UTF-8.
    private static ReadOnlyMemory<byte> ToUtf8(ReadOnlyMemory<byte> content)
    {
        ReadOnlySpan<byte> bytes = content.Span;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return content[3..];
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.UTF8.GetBytes(Encoding.Unicode.GetString(bytes[2..]));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.UTF8.GetBytes(Encoding.BigEndianUnicode.GetString(bytes[2..]));
        }

        return content;
    }

    private static LanguageFileReadResult TooLarge()
    {
        string limit = (MaxFileBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB";
        return Failed(
            LanguageFileState.Unreadable, LanguageFileProblemKind.TooLarge, [limit], $"The language file is larger than {limit}.");
    }

    private static LanguageFileReadResult Failed(LanguageFileState state, LanguageFileProblemKind kind, string[] arguments, string detail) => new()
    {
        State = state,
        Problems = [new LanguageFileProblem { Kind = kind, Arguments = Array.AsReadOnly(arguments), Detail = detail }],
    };

    private sealed class ProblemList
    {
        private readonly List<LanguageFileProblem> _problems = [];

        public void Add(LanguageFileProblemKind kind, string? key, string[] arguments, string detail)
        {
            if (_problems.Count < MaxReportedProblems)
            {
                _problems.Add(new LanguageFileProblem { Kind = kind, Key = key, Arguments = Array.AsReadOnly(arguments), Detail = detail });
            }
        }

        public IReadOnlyList<LanguageFileProblem> ToList() => _problems.AsReadOnly();
    }
}

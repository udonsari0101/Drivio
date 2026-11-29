using System.Security;
using System.Text;
using System.Text.Json;
using Drivio.Core.Engine;
using Drivio.Core.Localization;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Settings;

/// <summary>
/// Reads a user-supplied language file in the format the contract describes for
/// <c>LanguageSettings.CustomLanguageFile</c>: one JSON object in UTF-8 (a byte-order mark, also of UTF-16,
/// is accepted) with <c>culture</c> (the culture name the texts are written in), an optional
/// <c>displayName</c>, and <c>strings</c>, a map from string key to text. Comments and trailing commas are
/// accepted. Stateless and thread-safe.
/// </summary>
/// <remarks>
/// The engine only checks and counts; the user interface renders the texts. A file is usable when it is a
/// JSON object with a culture name and a <c>strings</c> object; entries with an unknown key are counted in
/// <see cref="LanguageFileResult.UnknownKeyCount"/>, entries with a known key and a non-blank text in
/// <see cref="LanguageFileResult.EntryCount"/>.
/// </remarks>
public sealed class JsonLanguageFileLoader : ILanguageFileLoader
{
    /// <summary>The largest file that is read, in bytes (4 MiB).</summary>
    public const int MaxFileBytes = 4 * 1024 * 1024;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 16,
    };

    private readonly Func<string, bool> _isKnownKey;

    /// <summary>Creates the loader.</summary>
    /// <param name="isKnownKey">
    /// Tells whether the product has a text with a key; <see langword="null"/> accepts the keys of
    /// <see cref="StringKeyCatalog"/> and every well-formed key of the user interface (<c>ui.</c>).
    /// </param>
    public JsonLanguageFileLoader(Func<string, bool>? isKnownKey = null)
    {
        _isKnownKey = isKnownKey ?? IsKnownByDefault;
    }

    /// <inheritdoc />
    public async ValueTask<LanguageFileResult> LoadAsync(string filePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        byte[] content;
        try
        {
            var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > MaxFileBytes)
                {
                    return Failed(LanguageFileState.Unreadable, "The language file is larger than 4 MiB.");
                }

                content = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (FileErrors.IsNotFound(exception))
        {
            return Failed(LanguageFileState.NotFound, "The language file does not exist.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or ArgumentException)
        {
            return Failed(LanguageFileState.Unreadable, "The language file could not be read: " + exception.Message);
        }

        return Parse(content);
    }

    /// <summary>Checks the content of a language file. Pure.</summary>
    internal LanguageFileResult Parse(byte[] content)
    {
        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(content), new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            return Failed(LanguageFileState.InvalidFormat, "The language file is not UTF-8 text.");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text, DocumentOptions);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Failed(LanguageFileState.InvalidFormat, "The language file is not a JSON object.");
            }

            if (!root.TryGetProperty("culture", out JsonElement culture) || culture.ValueKind != JsonValueKind.String
                || !IsCultureName(culture.GetString()))
            {
                return Failed(LanguageFileState.InvalidFormat, "The language file names no valid culture.");
            }

            if (!root.TryGetProperty("strings", out JsonElement strings) || strings.ValueKind != JsonValueKind.Object)
            {
                return Failed(LanguageFileState.InvalidFormat, "The language file has no strings object.");
            }

            int entries = 0;
            int unknown = 0;
            var counted = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in strings.EnumerateObject())
            {
                if (!_isKnownKey(property.Name))
                {
                    unknown++;
                    continue;
                }

                if (property.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(property.Value.GetString())
                    && counted.Add(property.Name))
                {
                    entries++;
                }
            }

            return new LanguageFileResult { State = LanguageFileState.Loaded, EntryCount = entries, UnknownKeyCount = unknown };
        }
        catch (JsonException exception)
        {
            return Failed(LanguageFileState.InvalidFormat, "The language file is not valid JSON: " + exception.Message);
        }
    }

    private static bool IsKnownByDefault(string key) =>
        StringKeyCatalog.Contains(key) || (key.StartsWith("ui.", StringComparison.Ordinal) && StringKeyCatalog.IsWellFormed(key));

    private static bool IsCultureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 35 || name[0] == '-' || name[^1] == '-')
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static LanguageFileResult Failed(LanguageFileState state, string detail) => new() { State = state, Detail = detail };
}

using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// The handles of this provider. Files and folders live in two separate slug spaces with separate endpoints,
/// so the handle carries the kind: <c>d:{slug}</c> for a folder, <c>f:{slug}</c> for a file. Slugs survive
/// rename and move; a new upload of content gets a new slug.
/// </summary>
internal static class UlozToIds
{
    /// <summary>The handle of a folder.</summary>
    public static ItemId Folder(string slug) => new("d:" + slug);

    /// <summary>The handle of a file.</summary>
    public static ItemId File(string slug) => new("f:" + slug);

    /// <summary>Reads a handle this provider issued.</summary>
    /// <param name="id">The handle.</param>
    /// <param name="isFolder">Whether it names a folder.</param>
    /// <param name="slug">The slug.</param>
    /// <returns>Whether the handle is well formed.</returns>
    public static bool TryParse(ItemId id, out bool isFolder, out string slug)
    {
        string text = id.Value;
        isFolder = false;
        slug = string.Empty;
        if (text.Length < 3 || text[1] != ':' || (text[0] != 'd' && text[0] != 'f'))
        {
            return false;
        }

        string candidate = text[2..];
        if (!IsValidSlug(candidate))
        {
            return false;
        }

        isFolder = text[0] == 'd';
        slug = candidate;
        return true;
    }

    /// <summary>
    /// Whether a slug can be part of a handle and of an address: letters, digits, '-' and '_' only (the
    /// documented examples are alphanumeric or UUID-like), at most 128 characters.
    /// </summary>
    public static bool IsValidSlug(string? slug)
    {
        if (string.IsNullOrEmpty(slug) || slug.Length > 128)
        {
            return false;
        }

        foreach (char c in slug)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')
            {
                return false;
            }
        }

        return true;
    }
}

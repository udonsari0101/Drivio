using System.Text.RegularExpressions;

namespace Drivio.Providers.GoogleDrive;

/// <summary>What a pasted address names.</summary>
/// <param name="Id">The Drive id in it.</param>
/// <param name="ResourceKey">The resource key of a link-shared item (<c>resourcekey=</c>), when the address carries one.</param>
/// <param name="IsFileAddress">The address is the one of a file or a native document, not of a folder.</param>
internal sealed record DriveLinkTarget(string Id, string? ResourceKey, bool IsFileAddress);

/// <summary>Reads the addresses the Drive web interface hands out (folder links, sharing links, bare ids).</summary>
internal static partial class DriveLinks
{
    /// <summary>
    /// Takes the id out of a pasted Drive address: <c>/drive/folders/ID</c> (also below <c>/drive/u/N/</c>,
    /// <c>/drive/mobile/</c> and <c>/corp/</c>), <c>/open?id=ID</c>, <c>/folderview?id=ID</c>, <c>/file/d/ID</c>, the
    /// document addresses of <c>docs.google.com</c>, or a bare id. <c>null</c> when the text is none of these.
    /// </summary>
    public static DriveLinkTarget? Parse(string? text, Uri? webBase = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        if (DriveHandle.IsValidFileId(value) && value.Length >= 10)
        {
            return new DriveLinkTarget(value, null, false);
        }

        if (!value.Contains("://", StringComparison.Ordinal) && (value.StartsWith("drive.google.com/", StringComparison.OrdinalIgnoreCase) || value.StartsWith("docs.google.com/", StringComparison.OrdinalIgnoreCase)))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? address) || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        bool driveHost = string.Equals(address.Host, "drive.google.com", StringComparison.OrdinalIgnoreCase)
            || (webBase is not null && string.Equals(address.Host, webBase.Host, StringComparison.OrdinalIgnoreCase) && address.Port == webBase.Port);
        bool docsHost = string.Equals(address.Host, "docs.google.com", StringComparison.OrdinalIgnoreCase);
        if (!driveHost && !docsHost)
        {
            return null;
        }

        string? resourceKey = GetQuery(address, "resourcekey");
        string path = address.AbsolutePath;
        if (driveHost)
        {
            if (FolderPath().Match(path) is { Success: true } folder)
            {
                return new DriveLinkTarget(folder.Groups["id"].Value, resourceKey, false);
            }

            if (FilePath().Match(path) is { Success: true } file)
            {
                return new DriveLinkTarget(file.Groups["id"].Value, resourceKey, true);
            }

            if ((path.EndsWith("/open", StringComparison.Ordinal) || path.EndsWith("/folderview", StringComparison.Ordinal))
                && GetQuery(address, "id") is { } id && DriveHandle.IsValidFileId(id))
            {
                return new DriveLinkTarget(id, resourceKey, false);
            }

            return null;
        }

        return DocumentPath().Match(path) is { Success: true } document
            ? new DriveLinkTarget(document.Groups["id"].Value, resourceKey, true)
            : null;
    }

    /// <summary>The resource key in a stored folder address, or <c>null</c>.</summary>
    public static string? TryGetResourceKey(string? webUrl) =>
        Uri.TryCreate(webUrl, UriKind.Absolute, out Uri? address) && GetQuery(address, "resourcekey") is { } key && DriveHandle.IsValidFileId(key) ? key : null;

    private static string? GetQuery(Uri address, string name)
    {
        string query = address.Query;
        if (query.Length <= 1)
        {
            return null;
        }

        foreach (string pair in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            string key = Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
        }

        return null;
    }

    [GeneratedRegex(@"^(?:/corp)?/drive(?:/u/\d+)?(?:/mobile)?/folders/(?<id>[A-Za-z0-9_-]{2,256})(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FolderPath();

    [GeneratedRegex(@"^(?:/u/\d+)?/file/d/(?<id>[A-Za-z0-9_-]{2,256})(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FilePath();

    [GeneratedRegex(@"^(?:/u/\d+)?/(?:document|spreadsheets|presentation|drawings|forms)/d/(?<id>[A-Za-z0-9_-]{2,256})(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentPath();
}

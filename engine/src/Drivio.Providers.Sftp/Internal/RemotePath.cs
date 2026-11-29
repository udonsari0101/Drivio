using System.Security.Cryptography;
using Drivio.Core.Storage;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// Paths on the server and the item handles built from them. A handle is the item's path relative to the
/// drive's root in <see cref="StoragePath"/> spelling ("/" for the root), so that handles do not depend on
/// where the root lies on the server.
/// </summary>
internal static class RemotePath
{
    /// <summary>Prefix of the provider's own temporary names (uploads in progress, safe replace).</summary>
    public const string TemporaryPrefix = ".drivio-";

    /// <summary>Normalizes an absolute server path: '/'-separated, no empty or "." segments, ".." resolved, no trailing '/'.</summary>
    public static string Normalize(string path) => StoragePath.Parse(path).Value;

    /// <summary>The server path of a handle below the root.</summary>
    /// <exception cref="ArgumentException">The handle is empty.</exception>
    public static string ToServer(string root, ItemId id)
    {
        if (id.IsEmpty)
        {
            throw new ArgumentException("The item handle is empty.", nameof(id));
        }

        return Combine(root, id.ToPath());
    }

    /// <summary>The server path of a path relative to the root.</summary>
    public static string Combine(string root, StoragePath relative)
    {
        if (relative.IsRoot)
        {
            return root;
        }

        return root == "/" ? relative.Value : root + relative.Value;
    }

    /// <summary>Appends one name to a server folder path.</summary>
    public static string Child(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;

    /// <summary>The containing folder of a server path ("/" for top-level entries and for the root).</summary>
    public static string Parent(string path)
    {
        int index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    /// <summary>The handle of a server path, when it lies at or below the root; <c>null</c> otherwise.</summary>
    public static ItemId? ToItemId(string root, string serverPath)
    {
        string normalized = Normalize(serverPath);
        if (root == "/")
        {
            return new ItemId(normalized);
        }

        if (string.Equals(normalized, root, StringComparison.Ordinal))
        {
            return new ItemId("/");
        }

        return normalized.StartsWith(root + "/", StringComparison.Ordinal) ? new ItemId(normalized[root.Length..]) : null;
    }

    /// <summary>A fresh temporary name in the provider's own pattern.</summary>
    public static string TemporaryName(string suffix) =>
        TemporaryPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + "." + suffix;

    /// <summary>Whether a name is one of the provider's own temporary names (hidden from listings).</summary>
    public static bool IsTemporaryName(string name)
    {
        if (!name.StartsWith(TemporaryPrefix, StringComparison.Ordinal) || name.Length < TemporaryPrefix.Length + 34)
        {
            return false;
        }

        ReadOnlySpan<char> random = name.AsSpan(TemporaryPrefix.Length, 32);
        return random.IndexOfAnyExcept("0123456789abcdef") < 0 && name[TemporaryPrefix.Length + 32] == '.';
    }

    /// <summary>
    /// The candidate names for "keep both": <c>name (2).ext</c>, <c>name (3).ext</c>, ... - the number goes before
    /// the extension of files and at the end of folder names.
    /// </summary>
    public static IEnumerable<string> AlternativeNames(string name, bool isFolder)
    {
        int dot = isFolder ? -1 : name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number < 10_000; number++)
        {
            yield return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
        }
    }
}

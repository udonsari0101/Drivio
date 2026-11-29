using System.Net;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>The naming rules of buckets and projects, from the service's documentation.</summary>
internal static class GcsNames
{
    /// <summary>
    /// Whether a text is a valid bucket name: 3 to 63 characters (up to 222 when it contains dots, every
    /// dot-separated part at most 63), only lower-case letters, digits, '-', '_' and '.', starting and ending
    /// with a letter or digit, not an address in dotted-decimal notation, not starting with "goog" and not
    /// containing "google".
    /// </summary>
    public static bool IsValidBucketName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length < 3)
        {
            return false;
        }

        bool dotted = name.Contains('.', StringComparison.Ordinal);
        if (name.Length > (dotted ? 222 : 63))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not '-' and not '_' and not '.')
            {
                return false;
            }
        }

        if (!char.IsAsciiLetterOrDigit(name[0]) || !char.IsAsciiLetterOrDigit(name[^1]))
        {
            return false;
        }

        if (dotted)
        {
            foreach (string part in name.Split('.'))
            {
                if (part.Length is 0 or > 63)
                {
                    return false;
                }
            }

            if (IPAddress.TryParse(name, out IPAddress? address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && name.Split('.').Length == 4)
            {
                return false;
            }
        }

        return !name.StartsWith("goog", StringComparison.Ordinal) && !name.Contains("google", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a text can be a project id: no white space and no '/' (the service also knows legacy ids with
    /// a domain prefix such as <c>example.com:project</c>, so the check is deliberately loose).
    /// </summary>
    public static bool IsPlausibleProjectId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 100)
        {
            return false;
        }

        foreach (char c in id)
        {
            if (char.IsWhiteSpace(c) || c == '/' || char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }
}

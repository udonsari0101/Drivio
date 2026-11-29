namespace Drivio.Vfs.Common;

/// <summary>
/// The Windows file-name wildcard rules for directory queries: <c>*</c> and <c>?</c>, plus the DOS forms
/// <c>&lt;</c> (like <c>*</c> but not across the last full stop), <c>&gt;</c> (like <c>?</c>, also matching the
/// end or a full stop) and <c>"</c> (a full stop, or the end).
/// </summary>
internal static class WildcardMatcher
{
    public static bool IsMatch(string pattern, string name, bool caseSensitive)
    {
        if (pattern is "*" or "*.*")
            return true;
        return Match(pattern.AsSpan(), name.AsSpan(), caseSensitive);
    }

    private static bool Match(ReadOnlySpan<char> pattern, ReadOnlySpan<char> name, bool caseSensitive)
    {
        while (pattern.Length > 0)
        {
            char p = pattern[0];
            switch (p)
            {
                case '*':
                    for (int i = 0; i <= name.Length; i++)
                    {
                        if (Match(pattern[1..], name[i..], caseSensitive))
                            return true;
                    }

                    return false;

                case '<':
                {
                    // Any run of characters that does not consume the last full stop of the name.
                    int lastDot = name.LastIndexOf('.');
                    int limit = lastDot >= 0 ? lastDot : name.Length;
                    for (int i = 0; i <= limit; i++)
                    {
                        if (Match(pattern[1..], name[i..], caseSensitive))
                            return true;
                    }

                    return false;
                }

                case '?':
                    if (name.Length == 0)
                        return false;
                    pattern = pattern[1..];
                    name = name[1..];
                    break;

                case '>':
                    if (name.Length == 0 || name[0] == '.')
                    {
                        pattern = pattern[1..];
                        break;
                    }

                    pattern = pattern[1..];
                    name = name[1..];
                    break;

                case '"':
                    if (name.Length == 0)
                    {
                        pattern = pattern[1..];
                        break;
                    }

                    if (name[0] != '.')
                        return false;
                    pattern = pattern[1..];
                    name = name[1..];
                    break;

                default:
                    if (name.Length == 0)
                        return false;
                    bool equal = caseSensitive ? p == name[0] : char.ToUpperInvariant(p) == char.ToUpperInvariant(name[0]);
                    if (!equal)
                        return false;
                    pattern = pattern[1..];
                    name = name[1..];
                    break;
            }
        }

        return name.Length == 0;
    }
}

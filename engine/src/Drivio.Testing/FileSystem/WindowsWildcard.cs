namespace Drivio.Testing.FileSystem;

/// <summary>
/// The Windows rules for matching a name against a directory-query expression: <c>*</c> any run,
/// <c>?</c> one character, and the three legacy wildcards <c>&lt;</c> (any run up to the last full stop),
/// <c>&gt;</c> (one character, or nothing at a full stop or the end) and <c>"</c> (a full stop, or nothing at
/// the end).
/// </summary>
public static class WindowsWildcard
{
    /// <summary>Tells whether an expression contains a wildcard at all.</summary>
    /// <param name="expression">The expression.</param>
    /// <returns>True when it contains one of <c>* ? &lt; &gt; "</c>.</returns>
    public static bool HasWildcards(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.AsSpan().IndexOfAny("*?<>\"") >= 0;
    }

    /// <summary>Matches a whole name against an expression.</summary>
    /// <param name="expression">The expression; an empty one and <c>*</c> match everything.</param>
    /// <param name="name">The name.</param>
    /// <param name="ignoreCase">True to compare characters ordinally ignoring case.</param>
    /// <returns>True on a match.</returns>
    public static bool IsMatch(string expression, string name, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(name);
        if (expression.Length == 0 || expression == "*")
        {
            return true;
        }

        var memo = new Dictionary<(int, int), bool>();
        return Match(expression, 0, name, 0, ignoreCase, memo);
    }

    private static bool Match(string expression, int e, string name, int n, bool ignoreCase, Dictionary<(int, int), bool> memo)
    {
        if (memo.TryGetValue((e, n), out bool known))
        {
            return known;
        }

        bool result;
        if (e == expression.Length)
        {
            result = n == name.Length;
        }
        else
        {
            char c = expression[e];
            switch (c)
            {
                case '*':
                    result = Match(expression, e + 1, name, n, ignoreCase, memo)
                        || (n < name.Length && Match(expression, e, name, n + 1, ignoreCase, memo));
                    break;
                case '<':
                    // Any run of characters that does not pass the last full stop of the name.
                    int lastDot = name.LastIndexOf('.');
                    result = Match(expression, e + 1, name, n, ignoreCase, memo)
                        || (n < name.Length && (lastDot < 0 || n < lastDot) && Match(expression, e, name, n + 1, ignoreCase, memo));
                    break;
                case '?':
                    result = n < name.Length && Match(expression, e + 1, name, n + 1, ignoreCase, memo);
                    break;
                case '>':
                    result = (n < name.Length && name[n] != '.' && Match(expression, e + 1, name, n + 1, ignoreCase, memo))
                        || ((n == name.Length || name[n] == '.') && Match(expression, e + 1, name, n, ignoreCase, memo));
                    break;
                case '"':
                    result = (n < name.Length && name[n] == '.' && Match(expression, e + 1, name, n + 1, ignoreCase, memo))
                        || (n == name.Length && Match(expression, e + 1, name, n, ignoreCase, memo));
                    break;
                default:
                    result = n < name.Length && Same(c, name[n], ignoreCase) && Match(expression, e + 1, name, n + 1, ignoreCase, memo);
                    break;
            }
        }

        memo[(e, n)] = result;
        return result;
    }

    private static bool Same(char a, char b, bool ignoreCase) =>
        a == b || (ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));
}

using System.Text;

namespace Drivio.Core.FileSystem;

/// <summary>Why a text cannot be used as one path component on a Windows volume.</summary>
[Flags]
public enum WindowsNameProblems
{
    /// <summary>The name is usable as it is.</summary>
    None = 0,

    /// <summary>The name is empty.</summary>
    Empty = 1 << 0,

    /// <summary>The name is longer than <see cref="EngineLimits.MaxComponentLength"/> UTF-16 units.</summary>
    TooLong = 1 << 1,

    /// <summary>
    /// The name contains one of <c>" * / : &lt; &gt; ? \ |</c> or a control character (U+0000 to U+001F).
    /// </summary>
    IllegalCharacter = 1 << 2,

    /// <summary>The name ends with a space or a full stop, which Windows silently strips.</summary>
    TrailingSpaceOrDot = 1 << 3,

    /// <summary>
    /// The name, or its part before the first full stop, is a legacy device name (<c>CON</c>, <c>PRN</c>,
    /// <c>AUX</c>, <c>NUL</c>, <c>COM0</c>-<c>COM9</c>, <c>LPT0</c>-<c>LPT9</c>, <c>CONIN$</c>,
    /// <c>CONOUT$</c>; any letter case).
    /// </summary>
    ReservedDeviceName = 1 << 4,

    /// <summary>The name is <c>"."</c> or <c>".."</c>.</summary>
    DotEntry = 1 << 5,
}

/// <summary>
/// The rule by which names that a storage allows but Windows forbids are presented on a mounted volume, and
/// the related name tests. Pure and thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// A storage item has two names: the original remote name, used in every call to the storage, and the
/// Windows name shown on the volume. They are equal unless the original has a problem listed in
/// <see cref="WindowsNameProblems"/>; then the Windows name is <see cref="Encode"/> of the original
/// (when <see cref="NameOptions.IllegalNames"/> is <see cref="IllegalNameHandling.PercentEncode"/>).
/// </para>
/// <para>
/// The mapping back is done by lookup, never by decoding: the virtual file system keeps both names per
/// item and resolves a Windows name against the folder's listing. Consequently a name typed by a Windows
/// program is always stored remotely exactly as typed, even when it happens to contain <c>%41</c>, and the
/// encoding does not need to be reversible. Two originals can map to one Windows name (for example
/// <c>a:b</c> and <c>a%3Ab</c>); that is a name collision like any other and is resolved by
/// <see cref="NameOptions.Collisions"/> with the names built by <see cref="GetDuplicateName"/> and
/// <see cref="GetCaseCollisionName"/>.
/// </para>
/// <para>
/// Encoding can lengthen a name beyond <see cref="EngineLimits.MaxComponentLength"/>; <see cref="Encode"/>
/// does not shorten it. Such an item cannot be presented and is left out of listings.
/// </para>
/// </remarks>
public static class WindowsNames
{
    /// <summary>Examines one path component.</summary>
    /// <param name="name">The text; must not be <see langword="null"/>.</param>
    /// <returns>Every problem found; <see cref="WindowsNameProblems.None"/> when the name is usable.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static WindowsNameProblems Check(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.Length == 0)
            return WindowsNameProblems.Empty;
        if (name is "." or "..")
            return WindowsNameProblems.DotEntry;

        WindowsNameProblems problems = WindowsNameProblems.None;
        if (name.Length > EngineLimits.MaxComponentLength)
            problems |= WindowsNameProblems.TooLong;

        foreach (char c in name)
        {
            if (IsIllegalCharacter(c))
            {
                problems |= WindowsNameProblems.IllegalCharacter;
                break;
            }
        }

        if (name[^1] is ' ' or '.')
            problems |= WindowsNameProblems.TrailingSpaceOrDot;
        if (IsReservedDeviceName(name))
            problems |= WindowsNameProblems.ReservedDeviceName;

        return problems;
    }

    /// <summary>Tells whether a text can be used unchanged as one path component.</summary>
    /// <param name="name">The text; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when <see cref="Check"/> finds no problem.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static bool IsValid(string name) => Check(name) == WindowsNameProblems.None;

    /// <summary>Tells whether a character may not appear in a Windows path component.</summary>
    /// <param name="c">The UTF-16 code unit.</param>
    /// <returns>
    /// <see langword="true"/> for <c>" * / : &lt; &gt; ? \ |</c> and for control characters below U+0020.
    /// </returns>
    public static bool IsIllegalCharacter(char c) =>
        c < ' ' || c is '"' or '*' or '/' or ':' or '<' or '>' or '?' or '\\' or '|';

    /// <summary>
    /// Tells whether a name collides with a legacy Windows device name. The test looks at the part before
    /// the first full stop, ignores letter case and ignores trailing spaces of that part.
    /// </summary>
    /// <param name="name">The component to test; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for <c>NUL</c>, <c>con.txt</c>, <c>Com1</c>, <c>LPT9.log</c> and the like.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static bool IsReservedDeviceName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return IsReservedStem(GetStem(name));
    }

    /// <summary>
    /// Tells whether a name starts with a full stop, which is what <see cref="NameOptions.HideDotFiles"/>
    /// keys on. <c>"."</c> and <c>".."</c> are not dot-files.
    /// </summary>
    /// <param name="name">The component to test; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for names such as <c>.git</c> or <c>.profile</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static bool IsDotFile(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length > 1 && name[0] == '.' && name != "..";
    }

    /// <summary>
    /// Produces the Windows name for an original remote name.
    /// </summary>
    /// <remarks>
    /// Rules, applied in this order; a name without problems is returned unchanged (same instance):
    /// <list type="number">
    /// <item><description>Every illegal character (<see cref="IsIllegalCharacter"/>) becomes <c>%XX</c>, where XX is the
    /// character's code as two upper-case hexadecimal digits (for example <c>:</c> becomes <c>%3A</c>).</description></item>
    /// <item><description>If the name is <c>"."</c> or <c>".."</c>, or ends with a space or a full stop, that last character
    /// becomes <c>%20</c> or <c>%2E</c>.</description></item>
    /// <item><description>If the name is a reserved device name (<see cref="IsReservedDeviceName"/>), the last character of
    /// the part before the first full stop becomes <c>%XX</c> (for example <c>NUL.txt</c> becomes
    /// <c>NU%4C.txt</c>).</description></item>
    /// </list>
    /// A percent sign in the original is kept as it is. An empty original has no Windows name.
    /// </remarks>
    /// <param name="remoteName">The original name of one item; must not be <see langword="null"/> or empty.</param>
    /// <returns>A name for which <see cref="Check"/> reports at most <see cref="WindowsNameProblems.TooLong"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="remoteName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="remoteName"/> is empty.</exception>
    public static string Encode(string remoteName)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteName);

        WindowsNameProblems problems = Check(remoteName) & ~WindowsNameProblems.TooLong;
        if (problems == WindowsNameProblems.None)
            return remoteName;

        int stemLength = GetStem(remoteName).Length;
        bool reserved = (problems & WindowsNameProblems.ReservedDeviceName) != 0;
        bool escapeLast = (problems & (WindowsNameProblems.TrailingSpaceOrDot | WindowsNameProblems.DotEntry)) != 0;

        var builder = new StringBuilder(remoteName.Length + 8);
        for (int i = 0; i < remoteName.Length; i++)
        {
            char c = remoteName[i];
            bool escape = IsIllegalCharacter(c)
                || (escapeLast && i == remoteName.Length - 1)
                || (reserved && i == stemLength - 1);

            if (escape)
                builder.Append('%').Append(((int)c).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            else
                builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Builds the Windows name of the second, third ... item among items whose remote names are
    /// <b>identical</b> (possible on storages that address items by id): a space and the ordinal in
    /// parentheses are inserted before the extension, for example <c>Report (2).docx</c>.
    /// </summary>
    /// <param name="windowsName">The Windows name the first item of the group keeps; must not be <see langword="null"/> or empty.</param>
    /// <param name="ordinal">The position of the item within its group, starting at 2.</param>
    /// <returns>The name with the counter inserted; see <see cref="InsertBeforeExtension"/> for where.</returns>
    /// <exception cref="ArgumentException"><paramref name="windowsName"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ordinal"/> is below 2.</exception>
    public static string GetDuplicateName(string windowsName, int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 2);
        return InsertBeforeExtension(windowsName, string.Create(System.Globalization.CultureInfo.InvariantCulture, $" ({ordinal})"));
    }

    /// <summary>
    /// Builds the Windows name of the second, third ... item among items whose names differ only in letter
    /// case (on a volume that ignores case) or became equal only through <see cref="Encode"/>: a tilde and
    /// the ordinal are inserted before the extension, for example <c>readme~2.txt</c> for <c>README.txt</c>
    /// next to <c>readme.txt</c>. The item's own spelling is kept.
    /// </summary>
    /// <param name="windowsName">The item's own Windows name before disambiguation; must not be <see langword="null"/> or empty.</param>
    /// <param name="ordinal">The position of the item within its group, starting at 2.</param>
    /// <returns>The name with the counter inserted; see <see cref="InsertBeforeExtension"/> for where.</returns>
    /// <exception cref="ArgumentException"><paramref name="windowsName"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ordinal"/> is below 2.</exception>
    public static string GetCaseCollisionName(string windowsName, int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 2);
        return InsertBeforeExtension(windowsName, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"~{ordinal}"));
    }

    /// <summary>
    /// Inserts a text before the extension of a name. The extension is the part from the last full stop
    /// on, provided that full stop is neither the first nor the last character; a name without such a full
    /// stop (including dot-files such as <c>.profile</c>) gets the text appended.
    /// </summary>
    /// <param name="name">A single path component; must not be <see langword="null"/> or empty.</param>
    /// <param name="insertion">The text to insert; must not be <see langword="null"/>.</param>
    /// <returns>The combined name. Its length is not checked against <see cref="EngineLimits.MaxComponentLength"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="insertion"/> is <see langword="null"/>.</exception>
    public static string InsertBeforeExtension(string name, string insertion)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(insertion);

        int dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1
            ? name + insertion
            : string.Concat(name.AsSpan(0, dot), insertion, name.AsSpan(dot));
    }

    private static ReadOnlySpan<char> GetStem(string name)
    {
        int dot = name.IndexOf('.');
        ReadOnlySpan<char> stem = dot < 0 ? name.AsSpan() : name.AsSpan(0, dot);
        return stem.TrimEnd(' ');
    }

    private static bool IsReservedStem(ReadOnlySpan<char> stem)
    {
        const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

        switch (stem.Length)
        {
            case 3:
                return stem.Equals("CON", IgnoreCase) || stem.Equals("PRN", IgnoreCase)
                    || stem.Equals("AUX", IgnoreCase) || stem.Equals("NUL", IgnoreCase);
            case 4:
                return char.IsAsciiDigit(stem[3])
                    && (stem[..3].Equals("COM", IgnoreCase) || stem[..3].Equals("LPT", IgnoreCase));
            case 6:
                return stem.Equals("CONIN$", IgnoreCase);
            case 7:
                return stem.Equals("CONOUT$", IgnoreCase);
            default:
                return false;
        }
    }
}

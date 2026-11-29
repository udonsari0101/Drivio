using System.Globalization;
using System.Text;
using FluentFTP;

namespace Drivio.Providers.Ftp;

/// <summary>How folder listings are fetched from the server.</summary>
internal enum FtpListingMode
{
    /// <summary>Machine listings (<c>MLSD</c>, RFC 3659): exact names, UTC times to the second, real types.</summary>
    Machine = 0,

    /// <summary>
    /// Classic listings (<c>LIST</c>) after changing into the folder, so that names with spaces or wildcard
    /// characters are never parsed as options: server-local times, minute resolution, parsed by the client.
    /// </summary>
    Classic = 1,
}

/// <summary>
/// What the server of a drive can do, detected once at connect from its <c>FEAT</c> and <c>SYST</c> answers
/// and a few harmless probes, and cached for every pooled connection of that drive. Immutable except for
/// the two facts learned during the first listings (<see cref="ListTimeOffset"/>, <see cref="ListAllFiles"/>),
/// which are written once, thread-safely.
/// </summary>
internal sealed class FtpServerFeatures
{
    private long _listTimeOffsetTicks = long.MinValue;
    private int _listAllFiles = -1;

    /// <summary>The <c>FEAT</c> lines as the server sent them, upper-cased and trimmed.</summary>
    public required IReadOnlyList<string> FeatureLines { get; init; }

    /// <summary>The answer to <c>SYST</c>; <c>null</c> when the server did not answer.</summary>
    public string? SystemType { get; init; }

    /// <summary>The server product as the client library recognised it.</summary>
    public FtpServer ServerType { get; init; }

    /// <summary>The server's operating system as the client library recognised it.</summary>
    public FtpOperatingSystem ServerOs { get; init; }

    /// <summary>How folders are listed.</summary>
    public required FtpListingMode ListingMode { get; init; }

    /// <summary>The facts the machine listing offers (lower-case, without '*'); empty without <c>MLST</c>.</summary>
    public IReadOnlySet<string> MachineFacts { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary><c>MLST</c> for single items.</summary>
    public bool Mlst { get; init; }

    /// <summary><c>SIZE</c>.</summary>
    public bool Size { get; init; }

    /// <summary><c>MDTM</c> (read).</summary>
    public bool Mdtm { get; init; }

    /// <summary><c>REST STREAM</c> or an accepted <c>REST 0</c>: transfers can start at an offset.</summary>
    public bool Restart { get; init; }

    /// <summary><c>MFMT</c>: set the modification time.</summary>
    public bool Mfmt { get; init; }

    /// <summary><c>MFCT</c>: set the creation time.</summary>
    public bool Mfct { get; init; }

    /// <summary><c>SITE UTIME</c> with access, modification and creation time.</summary>
    public bool SiteUtime { get; init; }

    /// <summary>The server sets the modification time with the two-argument form of <c>MDTM</c>.</summary>
    public bool MdtmWrite { get; init; }

    /// <summary><c>AVBL</c>: free space.</summary>
    public bool Available { get; init; }

    /// <summary><c>MODE Z</c>: compressed transfers.</summary>
    public bool ModeZ { get; init; }

    /// <summary><c>UTF8</c> is announced.</summary>
    public bool Utf8 { get; init; }

    /// <summary>Names that differ only by letter case are different items.</summary>
    public bool CaseSensitive { get; init; }

    /// <summary>The account's start folder as reported by <c>PWD</c>; <c>null</c> when unknown.</summary>
    public string? HomePath { get; init; }

    /// <summary>Whether the server runs on Windows (and so applies Windows naming rules).</summary>
    public bool IsWindows => ServerOs == FtpOperatingSystem.Windows;

    /// <summary>Whether a modification time can be set at all.</summary>
    public bool CanSetModifiedTime => Mfmt || SiteUtime || MdtmWrite;

    /// <summary>Whether a creation time can be set.</summary>
    public bool CanSetCreatedTime => Mfct;

    /// <summary>
    /// The difference between the times of classic listings and UTC (listing time minus UTC), learned from
    /// the first file whose exact time was asked with <c>MDTM</c>; <c>null</c> while unknown.
    /// </summary>
    public TimeSpan? ListTimeOffset
    {
        get
        {
            long ticks = Interlocked.Read(ref _listTimeOffsetTicks);
            return ticks == long.MinValue ? null : TimeSpan.FromTicks(ticks);
        }
    }

    /// <summary>
    /// Whether <c>LIST -a</c> (hidden files included) works: <c>null</c> while untested, then the answer
    /// learned from the first listings.
    /// </summary>
    public bool? ListAllFiles
    {
        get
        {
            int value = Volatile.Read(ref _listAllFiles);
            return value < 0 ? null : value == 1;
        }
    }

    /// <summary>Records the listing time offset once; later calls keep the first value.</summary>
    public void LearnListTimeOffset(TimeSpan offset) =>
        Interlocked.CompareExchange(ref _listTimeOffsetTicks, offset.Ticks, long.MinValue);

    /// <summary>Records whether <c>LIST -a</c> works; a "no" overrides an earlier "yes".</summary>
    public void LearnListAllFiles(bool works)
    {
        if (works)
        {
            Interlocked.CompareExchange(ref _listAllFiles, 1, -1);
        }
        else
        {
            Volatile.Write(ref _listAllFiles, 0);
        }
    }

    /// <summary>Whether <c>FEAT</c> announced a line that starts with <paramref name="feature"/> (upper-case).</summary>
    public bool Announces(string feature)
    {
        foreach (string line in FeatureLines)
        {
            if (line.Equals(feature, StringComparison.Ordinal)
                || (line.StartsWith(feature, StringComparison.Ordinal) && line.Length > feature.Length && line[feature.Length] == ' '))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A one-line description for diagnostics: product, system and the features in use.</summary>
    public string Describe()
    {
        var builder = new StringBuilder();
        builder.Append(ServerType == FtpServer.Unknown ? "FTP server" : ServerType.ToString());
        if (!string.IsNullOrWhiteSpace(SystemType))
        {
            builder.Append(" (").Append(SystemType.Trim()).Append(')');
        }

        builder.Append("; listing ").Append(ListingMode == FtpListingMode.Machine ? "MLSD" : "LIST");
        AppendIf(builder, Restart, "REST");
        AppendIf(builder, Mfmt, "MFMT");
        AppendIf(builder, Mfct, "MFCT");
        AppendIf(builder, SiteUtime, "SITE UTIME");
        AppendIf(builder, Available, "AVBL");
        AppendIf(builder, ModeZ, "MODE Z");
        AppendIf(builder, Utf8, "UTF8");
        return builder.ToString();
    }

    /// <summary>
    /// Parses the lines of a <c>FEAT</c> answer (without the first and last line) into upper-case features
    /// and the lower-case fact names of the <c>MLST</c> line.
    /// </summary>
    public static (List<string> Lines, HashSet<string> Facts) ParseFeatures(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var features = new List<string>();
        var facts = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("211", StringComparison.Ordinal))
            {
                continue;
            }

            string upper = line.ToUpperInvariant();
            features.Add(upper);
            if (upper.StartsWith("MLST ", StringComparison.Ordinal) || upper.StartsWith("MLSD ", StringComparison.Ordinal))
            {
                foreach (string fact in line[5..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    facts.Add(fact.TrimEnd('*').ToLowerInvariant());
                }
            }
        }

        return (features, facts);
    }

    /// <summary>Rounds a measured clock difference to the nearest quarter hour, the granularity of time zones.</summary>
    public static TimeSpan RoundToQuarterHour(TimeSpan difference)
    {
        double quarters = Math.Round(difference.TotalMinutes / 15.0, MidpointRounding.AwayFromZero);
        return TimeSpan.FromMinutes(quarters * 15.0);
    }

    /// <summary>
    /// Parses an RFC 3659 time value (<c>YYYYMMDDHHMMSS[.sss]</c>, UTC) as sent by <c>MDTM</c> and <c>MLST</c>.
    /// </summary>
    public static bool TryParseTimeValue(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        int dot = trimmed.IndexOf('.', StringComparison.Ordinal);
        string whole = dot < 0 ? trimmed : trimmed[..dot];
        if (whole.Length != 14 || !DateTime.TryParseExact(whole, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime parsed))
        {
            return false;
        }

        if (dot >= 0 && dot + 1 < trimmed.Length)
        {
            string fraction = trimmed[(dot + 1)..];
            if (fraction.Length > 7 || !fraction.All(char.IsAsciiDigit))
            {
                return false;
            }

            parsed = parsed.AddTicks(long.Parse(fraction.PadRight(7, '0'), NumberStyles.None, CultureInfo.InvariantCulture));
        }

        value = new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Utc));
        return true;
    }

    /// <summary>Formats a time as an RFC 3659 time value in UTC, to the second.</summary>
    public static string FormatTimeValue(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    private static void AppendIf(StringBuilder builder, bool condition, string text)
    {
        if (condition)
        {
            builder.Append(", ").Append(text);
        }
    }
}

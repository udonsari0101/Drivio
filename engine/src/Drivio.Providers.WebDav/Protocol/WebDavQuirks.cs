using Drivio.Core.Providers;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>
/// Deviations from the protocol a WebDAV server showed, learned while a connection runs and kept with the
/// drive under <see cref="FieldKeys.ServerQuirks"/>, so that the next connection reports its capabilities
/// truthfully from the start instead of learning them again.
/// </summary>
[Flags]
internal enum WebDavQuirks
{
    /// <summary>No deviation known.</summary>
    None = 0,

    /// <summary>The server ignores <c>Range</c> and always sends the whole file (token <c>no-range</c>).</summary>
    NoRange = 1 << 0,

    /// <summary>The server refuses chunked request bodies and wants a length (token <c>needs-content-length</c>).</summary>
    NeedsContentLength = 1 << 1,

    /// <summary>The server refuses <c>Expect: 100-continue</c> (token <c>no-expect-continue</c>).</summary>
    NoExpectContinue = 1 << 2,

    /// <summary>The server stores the time properties but never applies them (token <c>times-ignored</c>).</summary>
    TimesIgnored = 1 << 3,
}

/// <summary>The stored spelling of <see cref="WebDavQuirks"/>: comma-separated tokens in a fixed order.</summary>
internal static class WebDavQuirkTokens
{
    /// <summary>Token of <see cref="WebDavQuirks.NoRange"/>.</summary>
    public const string NoRange = "no-range";

    /// <summary>Token of <see cref="WebDavQuirks.NeedsContentLength"/>.</summary>
    public const string NeedsContentLength = "needs-content-length";

    /// <summary>Token of <see cref="WebDavQuirks.NoExpectContinue"/>.</summary>
    public const string NoExpectContinue = "no-expect-continue";

    /// <summary>Token of <see cref="WebDavQuirks.TimesIgnored"/>.</summary>
    public const string TimesIgnored = "times-ignored";

    private static readonly (WebDavQuirks Flag, string Token)[] Table =
    [
        (WebDavQuirks.NoRange, NoRange),
        (WebDavQuirks.NeedsContentLength, NeedsContentLength),
        (WebDavQuirks.NoExpectContinue, NoExpectContinue),
        (WebDavQuirks.TimesIgnored, TimesIgnored),
    ];

    /// <summary>
    /// Reads a stored value. Tokens are compared without regard to case and surrounding spaces; unknown tokens
    /// (written by a later version) are ignored. <c>null</c> or empty gives <see cref="WebDavQuirks.None"/>.
    /// </summary>
    public static WebDavQuirks Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return WebDavQuirks.None;
        }

        WebDavQuirks quirks = WebDavQuirks.None;
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach ((WebDavQuirks flag, string token) in Table)
            {
                if (string.Equals(part, token, StringComparison.OrdinalIgnoreCase))
                {
                    quirks |= flag;
                }
            }
        }

        return quirks;
    }

    /// <summary>The value to store; <c>null</c> for <see cref="WebDavQuirks.None"/> (the setting is removed).</summary>
    public static string? Format(WebDavQuirks quirks)
    {
        if (quirks == WebDavQuirks.None)
        {
            return null;
        }

        var tokens = new List<string>(Table.Length);
        foreach ((WebDavQuirks flag, string token) in Table)
        {
            if ((quirks & flag) != 0)
            {
                tokens.Add(token);
            }
        }

        return string.Join(',', tokens);
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Drivio.Core.Settings;

namespace Drivio.Engine.Settings;

internal static partial class GitHubReleaseFeed
{
    private const string RepositoryReleases = "https://github.com/udonsari0101/Drivio/releases";
    private const string DigestPrefix = "sha256:";
    private const long MaxInstallerBytes = 512 * 1024 * 1024;
    private const int MaxVersionLength = 128;

    internal static UpdateCheckResult Evaluate(byte[] body, string current, bool includePrereleases, Architecture? windowsArchitecture)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return FeedFailure(current);
            }

            ReleaseVersion? newestVersion = null;
            JsonElement newest = default;
            foreach (JsonElement release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object || HasFlag(release, "draft")
                    || !TryReadVersion(ReadText(release, "tag_name"), out ReleaseVersion? version)
                    || (!includePrereleases && (HasFlag(release, "prerelease") || version.PreRelease.Length != 0)))
                {
                    continue;
                }

                if (newestVersion is null || CompareVersions(version, newestVersion) > 0)
                {
                    newest = release;
                    newestVersion = version;
                }
            }

            if (newestVersion is null)
            {
                return new UpdateCheckResult { CurrentVersion = current, IsUpToDate = true, LatestVersion = current };
            }

            int comparison = TryReadVersion(current, out ReleaseVersion? running)
                ? CompareVersions(newestVersion, running)
                : ReleaseFeedUpdateChecker.CompareVersions(newestVersion.Text, current);
            bool isNewer = comparison > 0;
            DateTimeOffset? published = DateTimeOffset.TryParse(ReadText(newest, "published_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp) ? timestamp : null;
            return new UpdateCheckResult
            {
                CurrentVersion = current,
                IsUpToDate = !isNewer,
                LatestVersion = newestVersion.Text,
                ReleaseDate = published,
                DownloadPage = isNewer ? new Uri($"{RepositoryReleases}/tag/{Uri.EscapeDataString(newestVersion.Tag)}") : null,
                InstallerAsset = isNewer ? ReadInstallerAsset(newest, newestVersion, windowsArchitecture) : null,
            };
        }
        catch (JsonException)
        {
            return FeedFailure(current);
        }
    }

    private static UpdateInstallerAsset? ReadInstallerAsset(JsonElement release, ReleaseVersion version, Architecture? windowsArchitecture)
    {
        string? architecture = windowsArchitecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };

        if (architecture is null || !release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string fileName = $"Drivio-Setup-{version.Text}-{architecture}.exe";
        string expectedUrl = $"{RepositoryReleases}/download/{Uri.EscapeDataString(version.Tag)}/{Uri.EscapeDataString(fileName)}";
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind == JsonValueKind.Object
                && string.Equals(ReadText(asset, "name"), fileName, StringComparison.Ordinal)
                && string.Equals(ReadText(asset, "state"), "uploaded", StringComparison.Ordinal)
                && string.Equals(ReadText(asset, "browser_download_url"), expectedUrl, StringComparison.Ordinal)
                && asset.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.ValueKind == JsonValueKind.Number
                && sizeElement.TryGetInt64(out long size) && size is > 0 and <= MaxInstallerBytes
                && ReadText(asset, "digest") is { } digest && digest.Length == DigestPrefix.Length + 64
                && digest.StartsWith(DigestPrefix, StringComparison.Ordinal) && digest[DigestPrefix.Length..].All(char.IsAsciiHexDigit))
            {
                return new UpdateInstallerAsset(fileName, new Uri(expectedUrl), digest[DigestPrefix.Length..].ToLowerInvariant(), size);
            }
        }

        return null;
    }

    private static bool TryReadVersion(string? tag, [NotNullWhen(true)] out ReleaseVersion? version)
    {
        version = null;
        if (tag is not { Length: > 0 and <= MaxVersionLength })
        {
            return false;
        }

        Match match = VersionPattern().Match(tag);
        if (!match.Success || !Version.TryParse(match.Groups["core"].Value, out Version? core))
        {
            return false;
        }

        Group preRelease = match.Groups["prerelease"];
        string[] identifiers = preRelease.Success ? preRelease.Value.Split('.') : [];
        if (identifiers.Any(identifier => identifier.Length > 1 && identifier[0] == '0' && identifier.All(char.IsAsciiDigit)))
        {
            return false;
        }

        version = new ReleaseVersion(tag, match.Groups["version"].Value, core, identifiers);
        return true;
    }

    private static int CompareVersions(ReleaseVersion left, ReleaseVersion right)
    {
        int core = left.Core.CompareTo(right.Core);
        if (core != 0)
        {
            return core;
        }

        string[] leftIds = left.PreRelease;
        string[] rightIds = right.PreRelease;
        if (leftIds.Length == 0 || rightIds.Length == 0)
        {
            return rightIds.Length.CompareTo(leftIds.Length);
        }

        for (int i = 0; i < Math.Min(leftIds.Length, rightIds.Length); i++)
        {
            string leftId = leftIds[i];
            string rightId = rightIds[i];
            bool leftNumeric = leftId.All(char.IsAsciiDigit);
            bool rightNumeric = rightId.All(char.IsAsciiDigit);
            if (leftNumeric != rightNumeric)
            {
                return leftNumeric ? -1 : 1;
            }

            // Valid numeric identifiers have no leading zero. Digit count represents their magnitude.
            int compare = leftNumeric ? leftId.Length.CompareTo(rightId.Length) : 0;
            if (compare == 0)
            {
                compare = string.CompareOrdinal(leftId, rightId);
            }

            if (compare != 0)
            {
                return compare;
            }
        }

        return leftIds.Length.CompareTo(rightIds.Length);
    }

    private static string? ReadText(JsonElement value, string name) =>
        value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool HasFlag(JsonElement value, string name) =>
        value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.True;

    private static UpdateCheckResult FeedFailure(string current) =>
        new() { CurrentVersion = current, IsUpToDate = false, FailureKey = SettingsStringKeys.Update.FailedFeed };

    [GeneratedRegex(@"\A[vV]?(?<version>(?<core>(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2})(?:-(?<prerelease>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    private sealed record ReleaseVersion(string Tag, string Text, Version Core, string[] PreRelease);
}

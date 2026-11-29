using System.Globalization;
using System.Text.Json.Serialization;

namespace Drivio.Providers.BackblazeB2;

internal sealed record B2Bucket(string Id, string? Name);

internal sealed record B2BucketList
{
    public List<B2Bucket> Buckets { get; init; } = [];
}

internal sealed record B2Session(
    string AccountId,
    string AuthorizationToken,
    Uri ApiUrl,
    Uri DownloadUrl,
    Uri? S3ApiUrl,
    IReadOnlyList<B2Bucket>? AllowedBuckets,
    IReadOnlySet<string> AllowedCapabilities,
    string? NamePrefix,
    long MinimumPartSize,
    long RecommendedPartSize);

internal sealed record B2File
{
    public string? FileId { get; init; }
    public string? FileName { get; init; }
    public string? Action { get; init; }
    public long ContentLength { get; init; }
    public string? ContentSha1 { get; init; }
    public string? ContentType { get; init; }
    public long UploadTimestamp { get; init; }
    public Dictionary<string, string>? FileInfo { get; init; }
    public B2RetentionEntry? FileRetention { get; init; }
    public B2LegalHoldEntry? LegalHold { get; init; }

    public DateTimeOffset ModifiedUtc
    {
        get
        {
            if (FileInfo is not null
                && FileInfo.TryGetValue("src_last_modified_millis", out string? value)
                && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long milliseconds)
                && milliseconds >= -62_135_596_800_000L && milliseconds <= 253_402_300_799_999L)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            }

            return DateTimeOffset.FromUnixTimeMilliseconds(UploadTimestamp);
        }
    }
}

internal sealed record B2RetentionEntry
{
    public bool IsClientAuthorizedToRead { get; init; }
    public B2RetentionValue? Value { get; init; }
}

internal sealed record B2RetentionValue
{
    public string? Mode { get; init; }
    public long? RetainUntilTimestamp { get; init; }
}

internal sealed record B2LegalHoldEntry
{
    public bool IsClientAuthorizedToRead { get; init; }
    public string? Value { get; init; }
}

internal sealed record B2FilePage
{
    public List<B2File> Files { get; init; } = [];
    public string? NextFileName { get; init; }
    public string? NextFileId { get; init; }
}

internal sealed record B2UploadAddress(string UploadUrl, string AuthorizationToken);

internal sealed record B2Part
{
    public int PartNumber { get; init; }
    public long ContentLength { get; init; }
    public string ContentSha1 { get; init; } = string.Empty;
}

internal sealed record B2PartPage
{
    public List<B2Part> Parts { get; init; } = [];
    public int? NextPartNumber { get; init; }
}

using System.Security.Cryptography;
using System.Text.Json;
using Drivio.Core.Drives;

namespace Drivio.Engine.Runtime;

/// <summary>Builds the definition identity used to invalidate a drive's persisted metadata.</summary>
internal static class DriveMetadataIdentity
{
    private static ReadOnlySpan<byte> FormatTag => "drivio-metadata-definition-v1:"u8;

    /// <summary>Returns a stable fingerprint without writing a definition or its provider settings to disk.</summary>
    public static string Fingerprint(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        // A provider can learn non-secret settings while connecting, without changing ModifiedUtc.
        // Sort them so dictionary insertion order does not invalidate an otherwise identical drive.
        // AccountDisplay is an automatically refreshed row caption, not a change of the drive definition.
        var settings = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in definition.Settings)
        {
            settings.Add(key, value);
        }

        DriveDefinition canonical = definition with
        {
            AccountDisplay = null,
            Settings = settings,
        };
        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(canonical);
        byte[] tagged = new byte[FormatTag.Length + serialized.Length];
        FormatTag.CopyTo(tagged);
        serialized.CopyTo(tagged.AsSpan(FormatTag.Length));
        return Convert.ToHexString(SHA256.HashData(tagged));
    }
}

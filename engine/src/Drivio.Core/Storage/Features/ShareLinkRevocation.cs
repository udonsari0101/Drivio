using System.Security.Cryptography;
using System.Text;

namespace Drivio.Core.Storage;

/// <summary>Restricts a selected-link revocation to one freshly listed link of the same canonical item.</summary>
public static class ShareLinkRevocation
{
    /// <summary>Marks only links for which the provider can address a single unambiguous revocation target.</summary>
    public static ItemLinks MarkListedLinks(ItemLinks links, ShareLinkSupport support, Guid scope, ItemId item)
    {
        if (!support.ReadLinks || !support.RevokeLinks || links.ShareLinks.Count == 0)
            return links;

        Dictionary<string, int> identifierCounts = links.ShareLinks.Where(link => !string.IsNullOrWhiteSpace(link.Id))
            .GroupBy(link => link.Id!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return links with
        {
            ShareLinks = [.. links.ShareLinks.Select(link => link with
            {
                RevocationMarker = link.IsRevocable && link.Url.IsAbsoluteUri && link.Url.Scheme is "http" or "https"
                    && (link.Id is null ? support.RevokeSingleLinkWithoutId && links.ShareLinks.Count == 1
                        : identifierCounts.GetValueOrDefault(link.Id) == 1)
                    ? Marker(scope, item, link)
                    : null,
            })],
        };
    }

    /// <summary>Reads the current links of the same resolved item and requires the same revocable link to still be listed.</summary>
    public static async Task VerifyAsync(
        IShareLinkOperations operations, Guid scope, ItemId item, string? id, string marker, CancellationToken cancellationToken)
    {
        ShareLinkSupport support = operations.Support;
        if (!support.ReadLinks || !support.RevokeLinks)
            throw StorageException.NotSupported("revoking an existing share link");

        ItemLinks current = MarkListedLinks(await operations.GetLinksAsync(item, cancellationToken).ConfigureAwait(false), support, scope, item);
        if (!current.ShareLinks.Any(link => marker.Length > 0
            && string.Equals(link.Id, id, StringComparison.Ordinal)
            && string.Equals(link.RevocationMarker, marker, StringComparison.Ordinal)))
        {
            throw StorageException.Conflict(item, "the selected share link has changed or is no longer listed");
        }
    }

    private static string Marker(Guid scope, ItemId item, ShareLink link)
    {
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(scope.ToByteArray());
            writer.Write(item.Value);
            writer.Write(link.Id ?? string.Empty);
            writer.Write(link.Url.OriginalString);
            writer.Write((int)link.Audience);
            writer.Write((int)link.Role);
            writer.Write(link.ExpiresUtc?.UtcTicks ?? 0L);
            writer.Write(link.HasPassword);
        }

        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }
}

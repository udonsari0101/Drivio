using System.Diagnostics.CodeAnalysis;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>A drive item addressed the way Graph needs it: the drive it lives in and its id in that drive.</summary>
/// <param name="DriveId">The drive id, normalised by <see cref="GraphIds.NormalizeDriveId"/>.</param>
/// <param name="ItemId">The item id inside the drive.</param>
internal readonly record struct GraphRef(string DriveId, string ItemId)
{
    /// <summary>The handle the provider hands out for this item: <c>driveId/itemId</c>.</summary>
    public ItemId ToItemId() => new(DriveId + "/" + ItemId);

    /// <summary>The API path of the item, relative to the API base: <c>drives/{drive}/items/{item}</c>.</summary>
    public string Path => "drives/" + GraphPaths.Segment(DriveId) + "/items/" + GraphPaths.Segment(ItemId);

    /// <summary>Names the item for logs at Debug level; ids are not personal data but not shown at Information level either.</summary>
    public override string ToString() => DriveId + "/" + ItemId;
}

/// <summary>
/// The handles of the provider. A real item is <c>driveId/itemId</c> (Graph ids never contain '/', so the
/// first '/' separates them); the drive is part of the handle because one mount can span several drives - the
/// libraries of a site, the items others shared from their drives. Two virtual folders exist: the root that
/// lists the items shared with the account, and the root that lists the document libraries of a site.
/// </summary>
internal static class GraphIds
{
    /// <summary>The virtual root of a drive that mounts the items shared with the account.</summary>
    public static readonly ItemId SharedRoot = new("@shared");

    /// <summary>The virtual root of a drive that mounts the document libraries of a SharePoint site.</summary>
    public static readonly ItemId SiteRoot = new("@site");

    /// <summary>Whether the handle is one of the virtual folders.</summary>
    public static bool IsVirtual(ItemId id) => id == SharedRoot || id == SiteRoot;

    /// <summary>Splits a handle of a real item; <c>false</c> for virtual or malformed handles.</summary>
    public static bool TryParse(ItemId id, out GraphRef reference)
    {
        string value = id.Value;
        int slash = value.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == value.Length - 1)
        {
            reference = default;
            return false;
        }

        reference = new GraphRef(value[..slash], value[(slash + 1)..]);
        return true;
    }

    /// <summary>Splits a handle that must name a real item.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the handle names no item of this provider.</exception>
    public static GraphRef Parse(ItemId id) =>
        TryParse(id, out GraphRef reference) ? reference : throw StorageException.NotFound(id);

    /// <summary>Builds the handle of an item in a drive.</summary>
    public static ItemId Of(string driveId, string itemId) => new GraphRef(NormalizeDriveId(driveId), itemId).ToItemId();

    /// <summary>
    /// The drive id in one spelling. Personal drives have hexadecimal ids that the service reports in upper or
    /// lower case depending on the request; they are lowered. Other ids (business drives start with "b!") are
    /// case-sensitive and kept as they are.
    /// </summary>
    [return: NotNullIfNotNull(nameof(driveId))]
    public static string? NormalizeDriveId(string? driveId)
    {
        if (string.IsNullOrEmpty(driveId))
        {
            return driveId;
        }

        foreach (char c in driveId)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return driveId;
            }
        }

        return driveId.ToLowerInvariant();
    }
}

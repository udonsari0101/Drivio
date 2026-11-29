using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// Thumbnails from the short-lived <c>thumbnailLink</c> of a file. The link ends with a size suffix
/// (<c>=s220</c>) that is replaced by the wanted size; the access token goes along only to Google's own hosts.
/// </summary>
internal sealed partial class GoogleDriveThumbnails : IThumbnailSource
{
    private readonly GoogleDriveStorageProvider _owner;

    public GoogleDriveThumbnails(GoogleDriveStorageProvider owner) => _owner = owner;

    /// <inheritdoc />
    public int? MaxPixelSize => 1600;

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        DriveHandle handle = DriveHandle.Parse(item);
        if (handle.IsVirtual)
        {
            return null;
        }

        DriveFile? file = await _owner.Api.TryGetFileAsync(handle.ContentId, "id,mimeType,trashed,hasThumbnail,thumbnailLink", cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed || _owner.IsDeleted(handle.FileId))
        {
            throw StorageException.NotFound(item);
        }

        if (file.HasThumbnail == false || !Uri.TryCreate(file.ThumbnailLink, UriKind.Absolute, out Uri? link))
        {
            return null;
        }

        int size = Math.Clamp(Math.Max(request.MaxWidth, request.MaxHeight), 16, MaxPixelSize ?? 1600);
        Uri sized = WithSize(link, size);
        HttpResponseMessage response;
        try
        {
            response = await _owner.Api.OpenMediaAsync(sized, 0, null, "Reading a thumbnail", null, anonymous: !_owner.Endpoints.IsTrustedHost(sized), cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.AccessDenied or StorageErrorKind.Unknown)
        {
            // The rendition expired or was never made: no thumbnail, which is not a failure of the item.
            return null;
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return null;
        }

        string mime = response.Content.Headers.ContentType?.MediaType is { } type && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? type : "image/jpeg";
        long? length = response.Content.Headers.ContentLength;
        Stream content = await DriveDownloadStream.CreateAsync(response, 0, null, cancellationToken).ConfigureAwait(false);
        return new ThumbnailContent(content, mime, length);
    }

    /// <summary>Replaces the size suffix of a thumbnail address, or appends one.</summary>
    internal static Uri WithSize(Uri link, int size)
    {
        string text = link.AbsoluteUri;
        string suffix = "=s" + size.ToString(CultureInfo.InvariantCulture);
        Match match = SizeSuffix().Match(text);
        string result = match.Success ? text[..match.Index] + suffix + text[(match.Index + match.Length)..] : text + suffix;
        return new Uri(result);
    }

    [GeneratedRegex(@"=s\d+(?=$|[?&#])", RegexOptions.CultureInvariant)]
    private static partial Regex SizeSuffix();
}

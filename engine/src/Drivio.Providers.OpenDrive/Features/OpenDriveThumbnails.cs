using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive.Features;

/// <summary>
/// Thumbnails rendered by the service: <c>file/thumb.json</c>, an image of at most 256 x 256 pixels in WebP
/// (API guide 4.6). For a file without a thumbnail the service answers with a PNG icon of the file type; that
/// is not a rendition of the file and is reported as "none".
/// </summary>
internal sealed class OpenDriveThumbnails : IThumbnailSource
{
    private readonly OpenDriveStorageProvider _provider;

    public OpenDriveThumbnails(OpenDriveStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public int? MaxPixelSize => OpenDriveConstants.ThumbnailMaxPixels;

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (OpenDriveIds.FileId(item) is not { } fileId)
        {
            return OpenDriveIds.FolderId(item) is not null ? null : throw StorageException.NotFound(item);
        }

        // The thumbnail call answers for deleted files too; the file is checked first.
        if (await api.FileInfoAsync(fileId, item, cancellationToken).ConfigureAwait(false) is not { Trashed: not > 0 })
        {
            throw StorageException.NotFound(item);
        }

        HttpResponseMessage response = await api.ThumbnailAsync(fileId, item, cancellationToken).ConfigureAwait(false);
        try
        {
            string? type = response.Content.Headers.ContentType?.MediaType;
            if (type is null || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "image/png", StringComparison.OrdinalIgnoreCase))
            {
                // A file-type icon (or no image at all): the service has no rendition of this file.
                response.Dispose();
                return null;
            }

            long? length = response.Content.Headers.ContentLength;
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new ThumbnailContent(new TimedReadStream(response, body, api.Client.RequestTimeout, 0, null), type, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

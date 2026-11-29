using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox.Features;

/// <summary>
/// Thumbnails rendered by the service (<c>files/get_thumbnail_v2</c>) in its fixed sizes, from 32 x 32 to
/// 2048 x 1536 pixels. Files the service cannot render (by extension, by content, or because they are
/// encrypted) have no thumbnail.
/// </summary>
internal sealed class DropboxThumbnails : IThumbnailSource
{
    /// <summary>The sizes of the service, smallest first.</summary>
    private static readonly (string Tag, int Width, int Height)[] Sizes =
    [
        ("w32h32", 32, 32),
        ("w64h64", 64, 64),
        ("w128h128", 128, 128),
        ("w256h256", 256, 256),
        ("w480h320", 480, 320),
        ("w640h480", 640, 480),
        ("w960h640", 960, 640),
        ("w1024h768", 1024, 768),
        ("w2048h1536", 2048, 1536),
    ];

    private readonly DropboxStorageProvider _provider;

    public DropboxThumbnails(DropboxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public int? MaxPixelSize => DropboxConstants.MaxThumbnailEdge;

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxHeight);
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        string path = DropboxPaths.ToApi(item);
        if (path.Length == 0)
        {
            return null;
        }

        string size = PickSize(request);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("resource");
            writer.WriteString(".tag", "path");
            writer.WriteString("path", path);
            writer.WriteEndObject();
            DropboxJson.WriteTag(writer, "format", "jpeg");
            DropboxJson.WriteTag(writer, "size", size);
            DropboxJson.WriteTag(writer, "mode", "bestfit");
            writer.WriteEndObject();
        });

        DropboxDownload download;
        try
        {
            download = await _provider.Api.DownloadAsync("files/get_thumbnail_v2", args, 0, null, "Reading a thumbnail", item, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("unsupported_extension") || exception.Error.Has("unsupported_image")
            || exception.Error.Has("conversion_error") || exception.Error.Has("encryption_not_supported") || exception.Error.Has("not_file"))
        {
            // No rendition for this item.
            return null;
        }

        if (download.Response is null)
        {
            return null;
        }

        try
        {
            Stream body = await download.Response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            string mime = download.ContentType is { Length: > 0 } type && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? type : "image/jpeg";
            return new ThumbnailContent(new DownloadStream(download, body, 0, null), mime, download.ContentLength);
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    /// <summary>The smallest size that covers the wanted box, else the largest.</summary>
    private static string PickSize(ThumbnailRequest request)
    {
        foreach ((string tag, int width, int height) in Sizes)
        {
            if (width >= request.MaxWidth && height >= request.MaxHeight)
            {
                return tag;
            }
        }

        return Sizes[^1].Tag;
    }
}

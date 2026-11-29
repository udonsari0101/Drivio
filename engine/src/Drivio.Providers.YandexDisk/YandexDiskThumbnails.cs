using System.Globalization;
using System.Net;
using Drivio.Core.Storage;
using Drivio.Providers.YandexDisk.Api;
using Drivio.Providers.YandexDisk.Http;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// Previews the service renders for the image formats it supports: the metadata of a file names a preview
/// address for the asked size (<c>preview_size</c>, "<c>W</c>x<c>H</c>" fits the box keeping the aspect ratio),
/// and that address answers with the image when asked with the account's token. Files without a preview are
/// answered with "none".
/// </summary>
internal sealed class YandexDiskThumbnails : IThumbnailSource
{
    /// <summary>The largest documented preview size (the "XXXL" preset, longest edge).</summary>
    public const int LargestEdge = 1280;

    private readonly YandexDiskStorageProvider _provider;

    public YandexDiskThumbnails(YandexDiskStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public int? MaxPixelSize => LargestEdge;

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxHeight);
        string path = YandexPath.FromId(item, nameof(item));
        YandexDiskApi api = _provider.Api;

        string size = string.Create(
            CultureInfo.InvariantCulture,
            $"{Math.Min(request.MaxWidth, LargestEdge)}x{Math.Min(request.MaxHeight, LargestEdge)}");
        YandexResource resource;
        using (HttpRequestMessage metadata = YandexDiskApi.NewRequest(
            HttpMethod.Get,
            api.Endpoint("resources", ("path", path), ("fields", "type,preview"), ("preview_size", size), ("preview_crop", "false"))))
        using (HttpResponseMessage response = await api.SendAsync(metadata, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                StorageException failure = await api.FailureAsync(response, YandexOperationKind.Stat, item, cancellationToken).ConfigureAwait(false);
                throw failure.Kind == StorageErrorKind.NotFound ? StorageException.NotFound(item, failure) : failure;
            }

            resource = await YandexDiskApi.ReadJsonAsync(response, YandexJsonContext.Default.YandexResource, YandexOperationKind.Stat, cancellationToken).ConfigureAwait(false);
        }

        if (resource.IsFolder || resource.Preview is not { Length: > 0 } preview
            || !Uri.TryCreate(preview, UriKind.Absolute, out Uri? address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        var image = new HttpRequestMessage(HttpMethod.Get, address);
        HttpResponseMessage answer;
        try
        {
            answer = await api.SendDownloadAsync(image, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            image.Dispose();
        }

        try
        {
            if (answer.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.NoContent)
            {
                // The service has no rendition after all.
                answer.Dispose();
                return null;
            }

            if (!answer.IsSuccessStatusCode)
            {
                throw await api.FailureAsync(answer, YandexOperationKind.Download, item, cancellationToken).ConfigureAwait(false);
            }

            string mime = answer.Content.Headers.ContentType?.MediaType is { } type && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? type
                : "image/jpeg";
            long? length = answer.Content.Headers.ContentLength;
            Stream body = await answer.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new ThumbnailContent(new RangeReadStream(answer, body, 0, null), mime, length);
        }
        catch
        {
            answer.Dispose();
            throw;
        }
    }
}

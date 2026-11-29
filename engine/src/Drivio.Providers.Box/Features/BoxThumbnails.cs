using System.Globalization;
using System.Net;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box.Features;

/// <summary>
/// Thumbnails rendered by the service (<c>GET /files/{id}/thumbnail.{png|jpg}</c>). The service renders a fixed
/// set of square sizes per format; the smallest that covers the requested box is asked for, the largest when
/// none does. A file the service cannot render (a placeholder redirect), a thumbnail that is still being made,
/// and a type without thumbnails all answer "no rendition".
/// </summary>
internal sealed class BoxThumbnails : IThumbnailSource
{
    /// <summary>The sizes the service renders, with the format that has them, ascending.</summary>
    private static readonly (int Size, string Format)[] Renditions =
    [
        (32, "png"), (64, "png"), (128, "png"), (160, "jpg"), (256, "png"), (320, "jpg"),
    ];

    private readonly BoxStorageProvider _provider;

    public BoxThumbnails(BoxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public int? MaxPixelSize => BoxConstants.MaxThumbnailSize;

    /// <summary>The size and format asked for a requested box.</summary>
    internal static (int Size, string Format) Choose(ThumbnailRequest request)
    {
        int wanted = Math.Max(request.MaxWidth, request.MaxHeight);
        foreach ((int size, string format) in Renditions)
        {
            if (size >= wanted)
            {
                return (size, format);
            }
        }

        return Renditions[^1];
    }

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxWidth, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxHeight, nameof(request));
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Type != BoxItemType.File)
        {
            return null;
        }

        (int size, string format) = Choose(request);
        string query = string.Create(
            CultureInfo.InvariantCulture,
            $"{reference.Path}/thumbnail.{format}?min_width={size}&min_height={size}");
        using var message = new HttpRequestMessage(HttpMethod.Get, _provider.Endpoints.ApiUri(query));
        HttpResponseMessage response = await connection.Http.SendAsync(message, BoxChannel.Api, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        bool handedOver = false;
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                {
                    string mime = response.Content.Headers.ContentType?.MediaType switch
                    {
                        "image/png" => "image/png",
                        "image/jpg" or "image/jpeg" => "image/jpeg",
                        { } other when other.StartsWith("image/", StringComparison.Ordinal) => other,
                        _ => format == "png" ? "image/png" : "image/jpeg",
                    };
                    Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    var content = new ThumbnailContent(new DownloadStream(response, body, 0, null), mime, response.Content.Headers.ContentLength);
                    handedOver = true;
                    return content;
                }

                case HttpStatusCode.Accepted:
                case HttpStatusCode.Found:
                case HttpStatusCode.SeeOther:
                case HttpStatusCode.TemporaryRedirect:
                    // Still being rendered, or a placeholder for a type without thumbnails.
                    return null;
            }

            BoxError error = await BoxErrors.ReadAsync(response, _provider.Clock, cancellationToken).ConfigureAwait(false);
            if (error.Is(BoxErrorCodes.PreviewCannotBeGenerated, BoxErrorCodes.RequestedPreviewUnavailable)
                || (error.Status == 415))
            {
                return null;
            }

            throw BoxErrors.ToException(error, "Reading a thumbnail", item);
        }
        finally
        {
            if (!handedOver)
            {
                response.Dispose();
            }
        }
    }
}

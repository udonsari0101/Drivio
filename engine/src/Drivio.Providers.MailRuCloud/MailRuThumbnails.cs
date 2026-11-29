using System.Net;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// Thumbnails rendered by Mail.ru Cloud's thumbnail servers.
/// </summary>
/// <remarks>
/// The dispatcher names the thumbnail servers under the role <c>thumbnails</c> (report 11 §4.8). The address
/// form <c>{server}{preset}/{path}</c> and the presets - <c>xw14</c> for a small rendition (about 200 pixels) and
/// <c>xw1</c> for a large one - are <i>inferred</i> from the service's web client; the service states no sizes,
/// so <see cref="MaxPixelSize"/> is unknown. A server answer that is not an image means "no rendition"; an item
/// that does not exist is reported as not found.
/// </remarks>
internal sealed class MailRuThumbnails : IThumbnailSource
{
    /// <summary>The preset of small renditions.</summary>
    internal const string SmallPreset = "xw14";

    /// <summary>The preset of large renditions.</summary>
    internal const string LargePreset = "xw1";

    /// <summary>The largest box the small preset is used for.</summary>
    internal const int SmallLimit = 206;

    private readonly MailRuStorageProvider _provider;

    public MailRuThumbnails(MailRuStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public int? MaxPixelSize => null;

    /// <inheritdoc />
    public async Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        string path = MailRuPath.FromId(item, nameof(item));
        if (path == MailRuPath.Root)
        {
            return null;
        }

        string preset = Math.Max(request.MaxWidth, request.MaxHeight) <= SmallLimit ? SmallPreset : LargePreset;
        HttpResponseMessage response = await api.ThumbnailAsync(path, preset, cancellationToken).ConfigureAwait(false);
        try
        {
            string? type = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode == HttpStatusCode.OK && type is not null && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new ThumbnailContent(new MailRuReadStream(response, body, null), type, response.Content.Headers.ContentLength);
            }

            int status = (int)response.StatusCode;
            TimeSpan? retryAfter = MailRuErrors.RetryAfter(response, _provider.Clock);
            response.Dispose();
            if (status is 429 or >= 500)
            {
                throw StorageException.FromHttpStatus(status, "Mail.ru Cloud thumbnail", retryAfter);
            }

            // No rendition - or no item: tell the two apart.
            StorageItem? existing = await _provider.StatAsync(api, path, cancellationToken).ConfigureAwait(false);
            return existing is null ? throw StorageException.NotFound(item) : null;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

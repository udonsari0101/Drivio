using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.UlozTo;

internal sealed partial class UlozToStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// Reads go to the address of a download link (<c>POST /v5/file/download-link/vipdata</c>, the owner's own
    /// download), which is shared by every read of the file while it is valid; a link the content server no
    /// longer accepts is replaced once. The content of a slug never changes, so <see cref="ReadOptions.IfVersion"/>
    /// needs no server-side check.
    /// </remarks>
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        string slug = FileSlug(file);
        if (length == 0)
        {
            // Nothing to transfer; the file must still exist.
            if (await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is not { IsLive: true })
            {
                throw StorageException.NotFound(file);
            }

            return new MemoryStream([], writable: false);
        }

        bool reused = _links.TryGet(slug) is not null;
        UlozToLink link = await GetLinkAsync(connection, slug, fresh: false, cancellationToken).ConfigureAwait(false);
        try
        {
            return await DownloadAsync(connection, link, file, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale) when (reused)
        {
            UlozToLog.StaleLink(_logger, file.Value, (int)stale.Status);
            _links.RemoveLink(slug);
        }

        link = await GetLinkAsync(connection, slug, fresh: true, cancellationToken).ConfigureAwait(false);
        try
        {
            return await DownloadAsync(connection, link, file, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale)
        {
            _links.RemoveLink(slug);
            throw stale.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone
                ? StorageException.NotFound(file, stale)
                : StorageException.FromHttpStatus((int)stale.Status, "Uloz.to download", null, file);
        }
    }

    /// <summary>
    /// A download link of the file: a cached one that is still good for a while, or a new one from
    /// <c>POST /v5/file/download-link/vipdata</c>. The link's MD5 digest is remembered for the file.
    /// </summary>
    internal async Task<UlozToLink> GetLinkAsync(UlozToConnection connection, string slug, bool fresh, CancellationToken cancellationToken)
    {
        if (!fresh && _links.TryGet(slug) is { } cached)
        {
            return cached;
        }

        ItemId item = UlozToIds.File(slug);
        byte[] body = UlozToJson.Write(writer =>
        {
            writer.WriteString("file_slug", slug);
            writer.WriteString("device_id", connection.Api.DeviceId);
            writer.WriteString("user_login", connection.Login);
        });
        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Post, "v5/file/download-link/vipdata", "POST download link") { Json = body, Item = item, Call = UlozToCall.Download },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("POST download link", "is empty");

        if (!Uri.TryCreate(UlozToJson.GetString(answer, "link"), UriKind.Absolute, out Uri? address) || !connection.Api.Endpoints.Accepts(address))
        {
            throw UlozToErrors.InvalidResponse("POST download link", "names no usable download address");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset expires = UlozToJson.GetInt64(answer, "download_url_validity_interval") is { } seconds and > 0
            ? now + TimeSpan.FromSeconds(seconds)
            : UlozToJson.GetTime(answer, "download_url_valid_until") ?? now + UlozToConstants.LinkExpiryMargin + TimeSpan.FromMinutes(1);
        string? md5 = UlozToJson.GetString(answer, "hash") is { Length: 32 } hash && hash.All(char.IsAsciiHexDigit) ? hash.ToLowerInvariant() : null;
        return _links.Set(slug, new UlozToLink(address, expires, md5));
    }

    private async Task<Stream> DownloadAsync(UlozToConnection connection, UlozToLink link, ItemId item, long offset, long? length, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, link.Address);
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        if (offset > 0 || length is not null)
        {
            request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
        }

        HttpResponseMessage response = await connection.Api.SendExternalAsync(connection.Api.Http, request, "download", null, null, cancellationToken).ConfigureAwait(false);
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                    if (response.Content.Headers.ContentRange is { From: { } from } && from != offset)
                    {
                        throw new StorageException(StorageErrorKind.Transient, "The content server answered another range than the one requested.")
                        {
                            ItemId = item,
                            ProviderCode = "206",
                        };
                    }

                    return new DownloadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), 0, length);

                case HttpStatusCode.OK:
                    if (offset > 0)
                    {
                        UlozToLog.RangeIgnored(_logger, item.Value);
                    }

                    return new DownloadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), offset, length);

                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    // The range starts at or after the end of the file.
                    response.Dispose();
                    return new MemoryStream([], writable: false);

                case HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized:
                    throw new StaleLinkException(response.StatusCode);

                default:
                    throw StorageException.FromHttpStatus(
                        (int)response.StatusCode,
                        "Uloz.to download",
                        UlozToApi.GetRetryAfter(response, _clock),
                        item);
            }
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>The content server no longer accepts the link (expired, revoked, or the file went away).</summary>
    private sealed class StaleLinkException(HttpStatusCode status)
        : Exception(string.Create(CultureInfo.InvariantCulture, $"The download link was refused with HTTP {(int)status}."))
    {
        public HttpStatusCode Status { get; } = status;
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

internal sealed partial class DirectCloudStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// Asks the service for a download address (<c>POST files/download/{node}</c> with <c>flag_direct=N</c>),
    /// then reads the range from that address with an HTTP <c>Range</c> header and without the token. The
    /// address is reused for further reads of the file for a short time; a reused address that no longer
    /// works is replaced once. A content server that ignores the range is read from the start and the bytes
    /// before the offset are skipped. The service has no version precondition: <see cref="ReadOptions.IfVersion"/>
    /// is ignored.
    /// </remarks>
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        DirectCloudConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        DirectCloudRef parsed = DirectCloudIds.Parse(file);
        if (parsed.Type != DirectCloudItemType.File)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        Uri? address = _links.TryGet(parsed.Seq, parsed.Node);
        bool reused = address is not null;
        address ??= await CreateDownloadAddressAsync(connection.Api, parsed, file, cancellationToken).ConfigureAwait(false);
        if (length == 0)
        {
            // Nothing to transfer; asking for the address proved that the file exists.
            return new MemoryStream([], writable: false);
        }

        try
        {
            return await DownloadAsync(connection.Transport, address, file, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale) when (reused)
        {
            DirectCloudLog.StaleLink(_logger, file.Value, (int)stale.Status);
            _links.Remove(parsed.Seq, parsed.Node);
        }
        catch (StaleLinkException stale)
        {
            _links.Remove(parsed.Seq, parsed.Node);
            throw StaleLinkFailure(stale, file);
        }

        address = await CreateDownloadAddressAsync(connection.Api, parsed, file, cancellationToken).ConfigureAwait(false);
        try
        {
            return await DownloadAsync(connection.Transport, address, file, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale)
        {
            _links.Remove(parsed.Seq, parsed.Node);
            throw StaleLinkFailure(stale, file);
        }
    }

    private async Task<Uri> CreateDownloadAddressAsync(DirectCloudApi api, DirectCloudRef file, ItemId id, CancellationToken cancellationToken)
    {
        JsonElement answer = await api.PostAsync(
            DirectCloudConstants.FilesDownloadPath + DirectCloudTransport.Segment(file.Node),
            [new("file_seq", file.Seq.ToString(CultureInfo.InvariantCulture)), new("flag_direct", "N")],
            "download address",
            DirectCloudCallKind.Change,
            id,
            cancellationToken).ConfigureAwait(false);
        string? text = DirectCloudJson.Find(answer, "download_url") is { } value ? DirectCloudJson.AsString(value) : null;
        if (string.IsNullOrEmpty(text)
            || !Uri.TryCreate(text, UriKind.Absolute, out Uri? address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            throw new StorageException(StorageErrorKind.Transient, "DirectCloud download address: the answer names no usable address.")
            {
                ProviderCode = "invalid.response",
                ItemId = id,
            };
        }

        _links.Set(file.Seq, file.Node, address);
        return address;
    }

    private async Task<Stream> DownloadAsync(DirectCloudTransport transport, Uri address, ItemId item, long offset, long? length, CancellationToken cancellationToken)
    {
        // The address is signed for the content server: it gets neither the token nor the device headers.
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (offset > 0 || length is not null)
        {
            request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
        }

        HttpResponseMessage response;
        try
        {
            response = await transport.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (DirectCloudTransport.Translate(exception, "download", null, null, cancellationToken) is { } failure)
        {
            throw failure;
        }
        finally
        {
            request.Dispose();
        }

        try
        {
            return await OpenBodyAsync(response, item, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<Stream> OpenBodyAsync(HttpResponseMessage response, ItemId item, long offset, long? length, CancellationToken cancellationToken)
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
                    DirectCloudLog.RangeIgnored(_logger, item.Value);
                }

                return new DownloadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), offset, length);

            case HttpStatusCode.RequestedRangeNotSatisfiable:
                // The range starts at or after the end of the file.
                response.Dispose();
                return new MemoryStream([], writable: false);

            default:
                if (DownloadStatus.IsStaleLink(response.StatusCode))
                {
                    throw new StaleLinkException(response.StatusCode);
                }

                throw StorageException.FromHttpStatus(
                    (int)response.StatusCode,
                    "DirectCloud download",
                    DirectCloudTransport.GetRetryAfter(response, _clock),
                    item);
        }
    }

    private static StorageException StaleLinkFailure(StaleLinkException stale, ItemId item) =>
        stale.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone
            ? StorageException.NotFound(item, stale)
            : StorageException.FromHttpStatus((int)stale.Status, "DirectCloud download", null, item);

    /// <summary>The content server no longer accepts the address (expired or revoked signature, or the content went away).</summary>
    private sealed class StaleLinkException(HttpStatusCode status)
        : Exception(string.Create(CultureInfo.InvariantCulture, $"The download address was refused with HTTP {(int)status}."))
    {
        public HttpStatusCode Status { get; } = status;
    }
}

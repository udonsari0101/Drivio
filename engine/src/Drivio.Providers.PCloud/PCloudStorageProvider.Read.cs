using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.PCloud;

internal sealed partial class PCloudStorageProvider
{
    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        long fileId = FileId(file);
        return OpenContentAsync(api, fileId, null, offset, length, options?.IfVersion, cancellationToken);
    }

    /// <summary>
    /// Opens a range of the current content of a file or of one of its earlier versions: asks for a download
    /// link (or reuses one of the same version), then reads the range from the content servers the link
    /// names, without the token. A link that stopped working is replaced once.
    /// </summary>
    internal async Task<Stream> OpenContentAsync(PCloudApi api, long fileId, string? revisionId, long offset, long? length, string? ifVersion, CancellationToken cancellationToken)
    {
        ItemId item = PCloudIds.File(fileId);
        if (length == 0)
        {
            // Nothing to transfer; the file must still exist (and still be the pinned version).
            PCloudEntry current = await StatAsync(api, fileId, cancellationToken).ConfigureAwait(false);
            CheckVersion(item, current, revisionId is null ? ifVersion : null);
            return new MemoryStream([], writable: false);
        }

        // Earlier versions never change: their links are reused by version id. The current content is reused
        // only for the version the caller pinned, and that version is verified when the link is made.
        string? cacheKey = revisionId is not null ? "revision:" + revisionId : ifVersion;
        PCloudLink? link = cacheKey is null ? null : _links.TryGet(fileId, cacheKey);
        bool reused = link is not null;
        link ??= await CreateLinkAsync(api, fileId, revisionId, ifVersion, cacheKey, cancellationToken).ConfigureAwait(false);

        try
        {
            return await DownloadAsync(api, link, item, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale) when (reused)
        {
            PCloudLog.StaleLink(_logger, item.Value, (int)stale.Status);
            _links.Remove(fileId, cacheKey!);
            link = await CreateLinkAsync(api, fileId, revisionId, ifVersion, cacheKey, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale)
        {
            throw StaleLinkFailure(stale, item);
        }

        try
        {
            return await DownloadAsync(api, link, item, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale)
        {
            if (cacheKey is not null)
            {
                _links.Remove(fileId, cacheKey);
            }

            throw StaleLinkFailure(stale, item);
        }
    }

    private async Task<PCloudLink> CreateLinkAsync(PCloudApi api, long fileId, string? revisionId, string? ifVersion, string? cacheKey, CancellationToken cancellationToken)
    {
        ItemId item = PCloudIds.File(fileId);
        if (revisionId is null && ifVersion is not null)
        {
            PCloudEntry current = await StatAsync(api, fileId, cancellationToken).ConfigureAwait(false);
            CheckVersion(item, current, ifVersion);
        }

        var query = new PCloudQuery().Add("fileid", fileId);
        if (revisionId is not null)
        {
            query.Add("revisionid", revisionId);
        }

        JsonElement answer = await api.CallAsync("getfilelink", query, cancellationToken, item).ConfigureAwait(false);
        PCloudLink link = ReadLink(answer);
        if (cacheKey is not null)
        {
            _links.Set(fileId, cacheKey, link);
        }

        return link;
    }

    private static void CheckVersion(ItemId item, PCloudEntry current, string? ifVersion)
    {
        if (ifVersion is not null
            && !string.Equals(ifVersion, current.Version, StringComparison.Ordinal)
            && !string.Equals(ifVersion, current.ContentVersion, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(item, "the file changed since the version the read was pinned to");
        }
    }

    /// <summary>Reads the documented members of a <c>getfilelink</c> answer.</summary>
    internal static PCloudLink ReadLink(JsonElement answer)
    {
        var hosts = new List<string>();
        if (PCloudJson.Get(answer, "hosts") is { ValueKind: JsonValueKind.Array } array)
        {
            foreach (JsonElement host in array.EnumerateArray())
            {
                if (host.ValueKind == JsonValueKind.String && host.GetString() is { Length: > 0 } name && IsHostName(name))
                {
                    hosts.Add(name);
                }
            }
        }

        string? path = PCloudJson.GetString(answer, "path");
        if (hosts.Count == 0 || string.IsNullOrEmpty(path) || path[0] != '/')
        {
            throw new StorageException(StorageErrorKind.Transient, "pCloud getfilelink: the answer names no content server.")
            {
                ProviderCode = "invalid.response",
            };
        }

        return new PCloudLink(hosts, path, PCloudJson.GetTime(answer, "expires"));
    }

    /// <summary>A host name, optionally with a port: nothing that could change the address beyond its authority.</summary>
    private static bool IsHostName(string host)
    {
        foreach (char c in host)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not ':' and not '[' and not ']')
            {
                return false;
            }
        }

        return true;
    }

    private async Task<Stream> DownloadAsync(PCloudApi api, PCloudLink link, ItemId item, long offset, long? length, CancellationToken cancellationToken)
    {
        StorageException? unreachable = null;
        foreach (string host in link.Hosts)
        {
            var uri = new Uri(api.Region.BaseUri.Scheme + "://" + host + link.Path);
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
            if (offset > 0 || length is not null)
            {
                request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
            }

            HttpResponseMessage response;
            try
            {
                response = await api.Anonymous.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                request.Dispose();
                throw;
            }
            catch (Exception exception) when (exception is StorageException or HttpRequestException or IOException or OperationCanceledException)
            {
                request.Dispose();
                StorageException mapped = exception as StorageException ?? StorageException.From(exception, "pCloud download");
                if (mapped.Kind is StorageErrorKind.Offline)
                {
                    PCloudLog.ContentHostFailed(_logger, host, exception);
                    unreachable = mapped;
                    continue;
                }

                throw mapped;
            }

            request.Dispose();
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

        throw unreachable ?? StorageException.Offline("no content server of the download link answered");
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
                    PCloudLog.RangeIgnored(_logger, item.Value);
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
                    "pCloud download",
                    PCloudApi.GetRetryAfter(response, _clock),
                    item);
        }
    }

    private static StorageException StaleLinkFailure(StaleLinkException stale, ItemId item) =>
        stale.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone
            ? StorageException.NotFound(item, stale)
            : StorageException.FromHttpStatus((int)stale.Status, "pCloud download", null, item);

    /// <summary>The content server no longer accepts the link (expired, revoked, or the file went away).</summary>
    private sealed class StaleLinkException(HttpStatusCode status)
        : Exception(string.Create(CultureInfo.InvariantCulture, $"The download link was refused with HTTP {(int)status}."))
    {
        public HttpStatusCode Status { get; } = status;
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

internal sealed partial class GcsStorageProvider
{
    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        GcsSession session = RequireSession();
        if (GcsKeys.IsFolder(file))
        {
            return Task.FromException<Stream>(StorageException.WrongItemType(file, ItemKind.File));
        }

        GcsVersion? version = null;
        if (options?.IfVersion is { } expected)
        {
            version = GcsVersion.Parse(expected);
            if (version is null)
            {
                return Task.FromException<Stream>(StorageException.Conflict(file, "the version no longer matches"));
            }
        }

        return OpenObjectAsync(session, file, generation: null, offset, length, version, cancellationToken);
    }

    /// <summary>Opens a byte range of an object (or of one of its generations) as a stream.</summary>
    internal async Task<Stream> OpenObjectAsync(
        GcsSession session,
        ItemId file,
        long? generation,
        long offset,
        long? length,
        GcsVersion? ifVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (length == 0)
        {
            // Nothing to transfer, but the item must still exist (and match the version).
            GcsObject entry = await GetObjectAsync(session, file, cancellationToken, generation).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            if (ifVersion is { } wanted && !wanted.Matches(entry))
            {
                throw StorageException.Conflict(file, "the version no longer matches");
            }

            return Stream.Null;
        }

        string name = GcsKeys.ToName(file);
        bool ranged = offset > 0 || length is not null;
        var query = new GcsQuery().Add("alt", "media").Add("generation", generation);
        ifVersion?.AddPreconditions(query);
        Uri address = session.Client.Api(session.ObjectPath(name), query);
        GcsLog.Request(_logger, "Get", name);

        HttpResponseMessage response;
        try
        {
            response = await session.Client.SendAsync(
                () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, address);
                    if (ranged)
                    {
                        request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
                    }

                    return request;
                },
                new GcsRequest { Operation = "Reading an object", Item = file, Idempotent = true, Streaming = true, Accept = [416] },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw StorageException.Conflict(file, "the version no longer matches", exception);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw StorageException.NotFound(file, exception);
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The range starts at or after the end of the object: an empty stream, as the contract asks.
            response.Dispose();
            if (ifVersion is { } wanted)
            {
                GcsObject? entry = await GetObjectAsync(session, file, cancellationToken, generation).ConfigureAwait(false);
                if (entry is null)
                {
                    throw StorageException.NotFound(file);
                }

                if (!wanted.Matches(entry))
                {
                    throw StorageException.Conflict(file, "the version no longer matches");
                }
            }

            return Stream.Null;
        }

        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            // A server that ignored the range sends the whole object: skip to the offset and stop at the length.
            long skip = ranged && response.StatusCode == HttpStatusCode.OK ? offset : 0;
            return new GcsDownloadStream(response, body, skip, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>The <c>Content-Range</c> text of a part of a resumable upload.</summary>
    internal static string ContentRange(long first, long count, long? total) =>
        count == 0
            ? "bytes */" + (total is { } all ? all.ToString(CultureInfo.InvariantCulture) : "*")
            : string.Create(CultureInfo.InvariantCulture, $"bytes {first}-{first + count - 1}/{(total is { } size ? size.ToString(CultureInfo.InvariantCulture) : "*")}");
}

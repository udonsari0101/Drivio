using System.Globalization;
using System.Net;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

internal sealed partial class SwiftStorageProvider
{
    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ReadOptions.Default;
        if (SwiftPaths.IsFolder(file))
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        string name = SwiftPaths.ToName(file);
        if (length == 0)
        {
            ObjectHead head = await HeadAsync(session, name, file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            CheckVersion(file, head, options.IfVersion);
            return new MemoryStream([], writable: false);
        }

        bool ranged = offset > 0 || length is not null;
        SwiftLog.Request(_logger, "Read", name);
        HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Get,
                Path = session.ObjectPath(name),
                Operation = "Reading an object",
                Item = file,
                Accept = [416, 412],
                Configure = message =>
                {
                    if (ranged)
                    {
                        message.Headers.TryAddWithoutValidation(
                            "Range",
                            length is { } count
                                ? string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-{offset + count - 1}")
                                : string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-"));
                    }

                    if (options.IfVersion is { } version)
                    {
                        message.Headers.TryAddWithoutValidation("If-Match", SwiftPaths.QuoteETag(version));
                    }
                },
            },
            cancellationToken).ConfigureAwait(false);

        switch (response.StatusCode)
        {
            case HttpStatusCode.RequestedRangeNotSatisfiable:
                // The range starts at or after the end of the object.
                response.Dispose();
                return new MemoryStream([], writable: false);

            case HttpStatusCode.PreconditionFailed:
                response.Dispose();
                throw StorageException.Conflict(file, "the version no longer matches");
        }

        try
        {
            ObjectHead headers = ObjectHead.From(response, name);
            if (headers.IsDirectoryMarker)
            {
                throw StorageException.NotFound(file);
            }

            long skip = 0;
            if (ranged && response.StatusCode == HttpStatusCode.OK)
            {
                // The server ignored the range: skip to the offset in the whole body.
                skip = offset;
            }
            else if (response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange is { From: { } from } && from != offset)
            {
                throw new StorageException(StorageErrorKind.Unknown, "The store answered another range than the one requested.") { ItemId = file };
            }

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new TimedReadStream(response, body, session.RequestTimeout, skip, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when the object no longer has the expected version.</summary>
    internal static void CheckVersion(ItemId id, ObjectHead head, string? expected)
    {
        if (expected is not null && !string.Equals(head.ETag, SwiftPaths.NormalizeETag(expected), StringComparison.Ordinal))
        {
            throw StorageException.Conflict(id, "the version no longer matches");
        }
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>An object to delete: its container and name.</summary>
internal readonly record struct ObjectRef(string Container, string Name);

internal sealed partial class SwiftStorageProvider
{
    // ------------------------------------------------------------------------------------------------------
    // Segment container and names

    /// <summary>Creates the segment container unless it is known to exist (a PUT of an existing container changes nothing).</summary>
    internal static async Task EnsureSegmentContainerAsync(SwiftSession session, CancellationToken cancellationToken)
    {
        if (session.SegmentContainerReady)
        {
            return;
        }

        await session.SendAndCloseAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Put,
                Path = SwiftPaths.ContainerPath(session.SegmentContainer),
                Operation = "Creating the segment container",
                ErrorContext = SwiftErrorContext.Account,
                Content = () => new ByteArrayContent([]),
            },
            cancellationToken).ConfigureAwait(false);
        session.SegmentContainerReady = true;
    }

    /// <summary>A name part that no other upload uses: the time and a random part.</summary>
    internal string NewSessionId() =>
        string.Create(CultureInfo.InvariantCulture, $"{_clock.GetUtcNow():yyyyMMddHHmmss}-{Guid.NewGuid():N}");

    /// <summary>
    /// The prefix of the segments of one upload: <c>{object name}/slo/{session}/</c> in the segment container
    /// (the layout of the Swift tools), or a digest of the name instead of the name when the result would
    /// exceed the name limit.
    /// </summary>
    internal static string SegmentPrefix(SwiftSession session, string objectName, string sessionId)
    {
        string prefix = objectName + "/slo/" + sessionId + "/";
        int longest = Math.Max(SwiftConstants.SessionMarkerName.Length, 8);
        if (Encoding.UTF8.GetByteCount(prefix) + longest <= session.Info.MaxObjectNameBytes)
        {
            return prefix;
        }

        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(objectName)))[..32];
        return "slo/" + digest + "/" + sessionId + "/";
    }

    // ------------------------------------------------------------------------------------------------------
    // Manifests

    /// <summary>The segments of a static large object, from its stored manifest.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the object is gone, or a connection-level kind.</exception>
    internal static async Task<List<SloStoredSegment>> ReadManifestAsync(SwiftSession session, string name, ItemId? item, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Get,
                Path = session.ObjectPath(name),
                Query = "multipart-manifest=get",
                Operation = "Reading the manifest of a large object",
                Item = item,
                Configure = message => message.Headers.Accept.ParseAdd("application/json"),
            },
            cancellationToken).ConfigureAwait(false);
        return await session.ReadJsonAsync(response, SwiftJsonContext.Default.ListSloStoredSegment, "Reading the manifest of a large object", cancellationToken)
            .ConfigureAwait(false) ?? [];
    }

    /// <summary>Splits a manifest path (<c>/container/name</c>) into container and name.</summary>
    internal static ObjectRef? ParseSegmentPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string trimmed = path.StartsWith('/') ? path[1..] : path;
        int slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        return slash <= 0 || slash == trimmed.Length - 1 ? null : new ObjectRef(trimmed[..slash], trimmed[(slash + 1)..]);
    }

    /// <summary>
    /// The segments that belong to an object about to be replaced or removed: those of its manifest for a
    /// static large object; for a dynamic large object those below its segment prefix, when the prefix is a
    /// folder of its own (ends with '/') so that nothing unrelated can match. <c>null</c> for plain objects
    /// and when the segments cannot be read (logged; the object is still replaced or removed).
    /// </summary>
    internal async Task<IReadOnlyList<ObjectRef>?> CaptureSegmentsAsync(SwiftSession session, ObjectHead? head, CancellationToken cancellationToken)
    {
        if (head is null || !head.IsLargeObject)
        {
            return null;
        }

        try
        {
            if (head.StaticLargeObject)
            {
                List<SloStoredSegment> stored = await ReadManifestAsync(session, head.Name, null, cancellationToken).ConfigureAwait(false);
                return [.. stored.Where(segment => segment.SubSlo != true).Select(segment => ParseSegmentPath(segment.Name)).OfType<ObjectRef>()];
            }

            ObjectRef? location = ParseSegmentPath("/" + Uri.UnescapeDataString(head.DynamicManifest!));
            if (location is not { } prefix || !prefix.Name.EndsWith('/'))
            {
                return null;
            }

            var segments = new List<ObjectRef>();
            await foreach (SwiftObjectEntry entry in EnumerateObjectsAsync(session, prefix.Container, prefix.Name, null, cancellationToken).ConfigureAwait(false))
            {
                segments.Add(new ObjectRef(prefix.Container, entry.Name!));
            }

            return segments;
        }
        catch (StorageException exception) when (!exception.Kind.AffectsConnection())
        {
            SwiftLog.SegmentCleanupFailed(_logger, exception);
            return null;
        }
    }

    /// <summary>Deletes segments that no object refers to any more, best effort (a failure is logged).</summary>
    internal async Task ReleaseSegmentsAsync(SwiftSession session, IReadOnlyList<ObjectRef>? segments, IReadOnlySet<ObjectRef>? keep)
    {
        if (segments is not { Count: > 0 })
        {
            return;
        }

        IReadOnlyList<ObjectRef> doomed = keep is null ? segments : [.. segments.Where(segment => !keep.Contains(segment))];
        using var limit = new CancellationTokenSource(CleanupTimeout(session));
        try
        {
            await DeleteObjectsAsync(session, doomed, null, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            SwiftLog.SegmentCleanupFailed(_logger, exception);
        }
    }

    /// <summary>Removes every segment below a prefix of the segment container (an abandoned upload), best effort.</summary>
    internal async Task DiscardSegmentsAsync(SwiftSession session, string prefix)
    {
        using var limit = new CancellationTokenSource(CleanupTimeout(session));
        try
        {
            var doomed = new List<ObjectRef>();
            await foreach (SwiftObjectEntry entry in EnumerateObjectsAsync(session, session.SegmentContainer, prefix, null, limit.Token).ConfigureAwait(false))
            {
                doomed.Add(new ObjectRef(session.SegmentContainer, entry.Name!));
            }

            await DeleteObjectsAsync(session, doomed, null, limit.Token).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // No segment container: nothing was stored.
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            SwiftLog.AbortFailed(_logger, exception);
        }
    }

    private static TimeSpan CleanupTimeout(SwiftSession session) =>
        session.RequestTimeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMinutes(5) : session.RequestTimeout * 3;

    /// <summary>
    /// Which of the listed objects are large objects (whose segments must go with them): the listing says so
    /// for static large objects on releases that list their entity tag; without such hints, and only when the
    /// segment container holds anything, each object is asked.
    /// </summary>
    internal async Task<IReadOnlyList<ObjectHead>> FindLargeObjectsAsync(SwiftSession session, IReadOnlyList<SwiftObjectEntry> entries, CancellationToken cancellationToken)
    {
        var found = new ConcurrentBag<ObjectHead>();
        var unknown = new List<SwiftObjectEntry>();
        bool hints = false;
        foreach (SwiftObjectEntry entry in entries)
        {
            hints |= entry.SloEtag is not null;
            if (entry.SloEtag is not null || SwiftMetadata.SplitContentType(entry.ContentType).SwiftBytes is not null)
            {
                found.Add(new ObjectHead { Name = entry.Name!, StaticLargeObject = true });
            }
            else
            {
                unknown.Add(entry);
            }
        }

        if (hints || unknown.Count == 0 || !await SegmentContainerHasObjectsAsync(session, cancellationToken).ConfigureAwait(false))
        {
            return [.. found];
        }

        await Parallel.ForEachAsync(
            unknown,
            new ParallelOptions { MaxDegreeOfParallelism = SwiftConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                ObjectHead? head = await HeadAsync(session, entry.Name!, null, token).ConfigureAwait(false);
                if (head is { IsLargeObject: true })
                {
                    found.Add(head);
                }
            }).ConfigureAwait(false);
        return [.. found];
    }

    private static async Task<bool> SegmentContainerHasObjectsAsync(SwiftSession session, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Head,
                Path = SwiftPaths.ContainerPath(session.SegmentContainer),
                Operation = "Reading the segment container",
                ErrorContext = SwiftErrorContext.Account,
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        string? count = ObjectHead.Get(response, "X-Container-Object-Count");
        return !long.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out long objects) || objects > 0;
    }

    // ------------------------------------------------------------------------------------------------------
    // Deletes

    /// <summary>Deletes one object; an object that does not exist counts as deleted.</summary>
    internal static async Task DeleteObjectAsync(SwiftSession session, ObjectRef target, ItemId? item, CancellationToken cancellationToken)
    {
        await session.SendAndCloseAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Delete,
                Path = SwiftPaths.ObjectPath(target.Container, target.Name),
                Operation = "Deleting an object",
                Item = item,
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a large object: the manifest first (so nobody reads a broken object), then its segments.
    /// </summary>
    internal async Task DeleteLargeObjectAsync(SwiftSession session, ObjectHead head, ItemId? item, CancellationToken cancellationToken)
    {
        IReadOnlyList<ObjectRef>? segments = await CaptureSegmentsAsync(session, head, cancellationToken).ConfigureAwait(false);
        await DeleteObjectAsync(session, new ObjectRef(session.Container, head.Name), item, cancellationToken).ConfigureAwait(false);
        await ReleaseSegmentsAsync(session, segments, keep: null).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes many objects: with the bulk delete of the cluster in batches, or one by one (several at a time)
    /// on clusters that turned out not to offer it. Objects that do not exist count as deleted. Reports the
    /// number of deleted objects.
    /// </summary>
    internal async Task DeleteObjectsAsync(SwiftSession session, IReadOnlyList<ObjectRef> objects, Action<int>? deleted, CancellationToken cancellationToken)
    {
        int batchSize = Math.Max(1, Math.Min(SwiftConstants.BulkDeleteBatchSize, session.Info.MaxDeletesPerRequest));
        for (int start = 0; start < objects.Count; start += batchSize)
        {
            List<ObjectRef> batch = [.. objects.Skip(start).Take(batchSize)];
            if (session.BulkDelete != false && batch.Count > 1)
            {
                if (await TryBulkDeleteAsync(session, batch, cancellationToken).ConfigureAwait(false))
                {
                    deleted?.Invoke(batch.Count);
                    continue;
                }
            }

            await Parallel.ForEachAsync(
                batch,
                new ParallelOptions { MaxDegreeOfParallelism = SwiftConstants.TreeParallelism, CancellationToken = cancellationToken },
                async (target, token) =>
                {
                    await DeleteObjectAsync(session, target, null, token).ConfigureAwait(false);
                    deleted?.Invoke(1);
                }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One bulk delete (<c>POST ?bulk-delete</c> with URL-encoded paths, one per line). <c>false</c> when the
    /// cluster does not offer it; then it is not asked again during this connection.
    /// </summary>
    private async Task<bool> TryBulkDeleteAsync(SwiftSession session, List<ObjectRef> batch, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        foreach (ObjectRef target in batch)
        {
            text.Append('/').Append(SwiftPaths.Escape(target.Container)).Append('/').Append(SwiftPaths.EscapeName(target.Name)).Append('\n');
        }

        byte[] body = Encoding.UTF8.GetBytes(text.ToString());
        HttpResponseMessage response;
        try
        {
            response = await session.SendAsync(
                new SwiftRequest
                {
                    Method = HttpMethod.Post,
                    Path = string.Empty,
                    Query = "bulk-delete",
                    Operation = "Deleting objects",
                    ErrorContext = SwiftErrorContext.Account,
                    Content = () =>
                    {
                        var content = new ByteArrayContent(body);
                        content.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
                        return content;
                    },
                    Configure = message => message.Headers.Accept.ParseAdd("application/json"),
                    Accept = [400, 404, 405, 411, 412, 501],
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotSupported && session.BulkDelete is null)
        {
            Unsupported(exception.ProviderCode ?? exception.Kind.ToString());
            return false;
        }

        int status = (int)response.StatusCode;
        if (status != 200)
        {
            response.Dispose();
            if (session.BulkDelete == true && status is not (204 or 404 or 405 or 501))
            {
                throw SwiftErrors.Map(status, "Deleting objects", null, null, null, SwiftErrorContext.Account);
            }

            Unsupported(status.ToString(CultureInfo.InvariantCulture));
            return false;
        }

        string json = (await session.ReadTextAsync(response, "Deleting objects", cancellationToken).ConfigureAwait(false)).Trim();
        SwiftBulkDeleteResponse? summary = null;
        if (json.StartsWith('{'))
        {
            try
            {
                summary = System.Text.Json.JsonSerializer.Deserialize(json, SwiftJsonContext.Default.SwiftBulkDeleteResponse);
            }
            catch (System.Text.Json.JsonException)
            {
                summary = null;
            }
        }

        if (summary?.ResponseStatus is null)
        {
            if (session.BulkDelete == true)
            {
                throw new StorageException(StorageErrorKind.Unknown, "Deleting objects: the store answered without a summary.");
            }

            Unsupported("no summary");
            return false;
        }

        session.BulkDelete = true;
        int overall = SwiftErrors.ParseStatusLine(summary.ResponseStatus);
        List<List<string>> errors = summary.Errors ?? [];
        foreach (List<string> error in errors)
        {
            int itemStatus = error.Count > 1 ? SwiftErrors.ParseStatusLine(error[1]) : 0;
            if (itemStatus is 404)
            {
                continue;
            }

            ObjectRef? failedObject = ParseSegmentPath(error.Count > 0 ? Uri.UnescapeDataString(error[0]) : null);
            ItemId? item = failedObject is { } failure && string.Equals(failure.Container, session.Container, StringComparison.Ordinal)
                ? SwiftPaths.FromName(failure.Name, failure.Name.EndsWith('/'))
                : null;
            StorageException mapped = SwiftErrors.Map(itemStatus == 0 ? 500 : itemStatus, "Deleting objects", null, item, error.Count > 1 ? error[1] : null, SwiftErrorContext.Item);
            throw new StorageException(mapped.Kind, string.Create(CultureInfo.InvariantCulture, $"Deleting objects failed for {errors.Count} of {batch.Count} objects."))
            {
                ItemId = item,
                ProviderCode = mapped.ProviderCode,
                ProviderMessage = mapped.ProviderMessage,
            };
        }

        if (overall is not (0 or >= 200 and < 300 or 404))
        {
            throw SwiftErrors.Map(overall, "Deleting objects", null, null, SwiftErrors.Clean(summary.ResponseBody), SwiftErrorContext.Account);
        }

        return true;

        void Unsupported(string reason)
        {
            if (session.BulkDelete != false)
            {
                session.BulkDelete = false;
                SwiftLog.BulkDeleteUnsupported(_logger, reason);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Copies

    /// <summary>
    /// Copies an object on the server (<c>COPY</c> with a destination). With <paramref name="manifestOnly"/> a
    /// large object's manifest is copied instead of its content, so that the copy shares the segments (used by
    /// moves, which then delete only the source manifest). Returns the copy's entity tag.
    /// </summary>
    internal static async Task<string?> CopyObjectAsync(
        SwiftSession session,
        ObjectRef source,
        ObjectRef destination,
        bool manifestOnly,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = new HttpMethod("COPY"),
                Path = SwiftPaths.ObjectPath(source.Container, source.Name),
                Query = manifestOnly ? "multipart-manifest=get" : null,
                Operation = "Copying an object",
                Item = item,
                ErrorContext = SwiftErrorContext.NewName,
                Configure = message => message.Headers.TryAddWithoutValidation(
                    "Destination",
                    "/" + SwiftPaths.Escape(destination.Container) + "/" + SwiftPaths.EscapeName(destination.Name)),
            },
            cancellationToken).ConfigureAwait(false);
        return SwiftPaths.NormalizeETag(ObjectHead.Get(response, "ETag"));
    }

    /// <summary>
    /// Copies a static large object that is too large for one copy request: every segment is copied on the
    /// server into new segments of the copy, then the copy's manifest is written with the source's content
    /// type and metadata. Returns the copy's entity tag.
    /// </summary>
    internal async Task<string?> CopyLargeObjectAsync(SwiftSession session, ObjectHead source, ItemId destination, CancellationToken cancellationToken)
    {
        List<SloStoredSegment> stored = await ReadManifestAsync(session, source.Name, null, cancellationToken).ConfigureAwait(false);
        if (stored.Exists(segment => segment.SubSlo == true || segment.Range is not null))
        {
            throw StorageException.NotSupported("copying a large object made of nested manifests or segment ranges");
        }

        await EnsureSegmentContainerAsync(session, cancellationToken).ConfigureAwait(false);
        string prefix = SegmentPrefix(session, SwiftPaths.ToName(destination), NewSessionId());
        var copies = new SegmentRef[stored.Count];
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, stored.Count),
                new ParallelOptions { MaxDegreeOfParallelism = SwiftConstants.TreeParallelism, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    SloStoredSegment segment = stored[index];
                    ObjectRef from = ParseSegmentPath(segment.Name)
                        ?? throw new StorageException(StorageErrorKind.Unknown, "The manifest names a segment without a container.");
                    var to = new ObjectRef(session.SegmentContainer, prefix + SegmentNumber(index));
                    string? etag = await CopyObjectAsync(session, from, to, manifestOnly: false, destination, token).ConfigureAwait(false);
                    copies[index] = new SegmentRef(to.Container, to.Name, etag ?? segment.Hash ?? string.Empty, segment.Bytes ?? 0);
                }).ConfigureAwait(false);

            var write = new SwiftWrite(source.ContentType, null);
            return await PutManifestAsync(session, destination, copies, write, failIfExists: false, cancellationToken, source.UserMetadata).ConfigureAwait(false);
        }
        catch
        {
            await DiscardSegmentsAsync(session, prefix).ConfigureAwait(false);
            throw;
        }
    }
}

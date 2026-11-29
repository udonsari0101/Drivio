using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.MicrosoftGraph;

internal sealed partial class GraphStorageProvider
{
    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(file))
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        GraphRef reference = GraphIds.Parse(file);
        options ??= ReadOptions.Default;
        for (int attempt = 0; ; attempt++)
        {
            DownloadAddress address = await GetDownloadAddressAsync(reference, options.IfVersion, fresh: attempt > 0, cancellationToken).ConfigureAwait(false);
            if (offset >= address.Size || length == 0)
            {
                return new MemoryStream([], writable: false);
            }

            long? wanted = length is { } count ? Math.Min(count, address.Size - offset) : null;
            using var request = new HttpRequestMessage(HttpMethod.Get, address.Address);
            if (offset > 0 || wanted is not null)
            {
                request.Headers.Range = new RangeHeaderValue(offset, wanted is { } w ? offset + w - 1 : null);
            }

            HttpResponseMessage response = await Client.SendRawAsync(request, anonymous: true, HttpCompletionOption.ResponseHeadersRead, cancellationToken, acceptJson: false).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                    return await DownloadStream.CreateAsync(response, 0, wanted, cancellationToken).ConfigureAwait(false);

                case HttpStatusCode.OK:
                    if (offset > 0)
                    {
                        GraphLog.RangeIgnored(_logger, offset);
                    }

                    return await DownloadStream.CreateAsync(response, offset, wanted, cancellationToken).ConfigureAwait(false);

                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    response.Dispose();
                    return new MemoryStream([], writable: false);

                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone when attempt == 0:
                    // The pre-authenticated address expired (or the content changed under it): ask for a new one once.
                    response.Dispose();
                    _downloadAddresses.TryRemove(file, out _);
                    GraphLog.DownloadAddressExpired(_logger, reference.ToString());
                    continue;

                default:
                    using (response)
                    {
                        await Client.EnsureSuccessAsync(response, "GET content", file, GraphErrorContext.Download, cancellationToken).ConfigureAwait(false);
                        throw new StorageException(StorageErrorKind.Transient, $"The download answered with HTTP {(int)response.StatusCode}.") { ItemId = file };
                    }
            }
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length is not { } total)
        {
            throw StorageException.NotSupported("upload without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(length));
        if (total > GraphConstants.MaxFileSize)
        {
            throw StorageException.TooLarge(total, GraphConstants.MaxFileSize);
        }

        UploadDestination destination = ResolveDestination(connection, target);
        if (total > GraphConstants.MaxSimpleUploadSize)
        {
            return await UploadThroughSessionAsync(target, content, total, options, progress, cancellationToken).ConfigureAwait(false);
        }

        byte[] buffer = await ReadExactlyAsync(content, (int)total, cancellationToken).ConfigureAwait(false);
        StorageItem item = await PutContentAsync(connection, destination, buffer, options, progress, cancellationToken).ConfigureAwait(false);
        item = await ApplyUploadTimesAsync(connection, item, options, cancellationToken).ConfigureAwait(false);
        VerifyExpectedHash(item, options.ExpectedHash);
        _downloadAddresses.TryRemove(item.Id, out _);
        return item;
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (totalLength is not { } total)
        {
            throw StorageException.NotSupported("upload session without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(totalLength));
        if (total > GraphConstants.MaxFileSize)
        {
            throw StorageException.TooLarge(total, GraphConstants.MaxFileSize);
        }

        UploadDestination destination = ResolveDestination(connection, target);
        if (total == 0)
        {
            // The service's sessions carry at least one byte; an empty file is created by a simple upload at completion.
            return new GraphUploadSession(this, connection, destination, options, total);
        }

        var item = new JsonObject
        {
            ["@microsoft.graph.conflictBehavior"] = destination.Existing is null ? GraphPaths.ConflictBehavior(options.Conflict) : "replace",
        };
        if (destination.Name is not null)
        {
            item["name"] = destination.Name;
        }

        if (FileSystemInfo(options.ModifiedUtc, options.CreatedUtc) is { } times)
        {
            item["fileSystemInfo"] = times;
        }

        Uri address = destination.Existing is { } existing
            ? Client.Resolve(existing.Path + "/createUploadSession")
            : Client.Resolve(GraphPaths.ChildPath(destination.Parent!.Value, destination.Name!) + "/createUploadSession");
        JsonElement answer;
        try
        {
            answer = await Client.SendJsonAsync(
                HttpMethod.Post,
                address,
                new JsonObject { ["item"] = item },
                "POST createUploadSession",
                destination.Existing?.ToItemId() ?? destination.Parent!.Value.ToItemId(),
                cancellationToken,
                ifMatch: destination.Existing is not null ? options.IfVersion : null).ConfigureAwait(false)
                ?? throw GraphJson.Malformed("upload session");
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && destination.Existing is null)
        {
            throw await RefineNameConflictAsync(destination, options.Conflict, exception, cancellationToken).ConfigureAwait(false);
        }

        Uri uploadUrl = GraphJson.TryUri(answer.GetString("uploadUrl")) ?? throw GraphJson.Malformed("upload session");
        GraphLog.SessionStarted(_logger, (destination.Existing ?? destination.Parent!.Value).ToString(), total);
        var session = new GraphUploadSession(this, connection, destination, options, total, uploadUrl, answer.GetTime("expirationDateTime"));
        session.ApplyRanges(answer);
        return session;
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphUploadSession.TryReadToken(resumeToken) is not { } state)
        {
            return null;
        }

        var session = new GraphUploadSession(this, connection, state.Destination, state.Options, state.Total, state.UploadUrl, null);
        try
        {
            await session.QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        return session;
    }

    // ------------------------------------------------------------------------------------------------------
    // Upload helpers

    /// <summary>Where an upload goes, checked against the mount.</summary>
    internal sealed record UploadDestination(GraphRef? Parent, string? Name, GraphRef? Existing, ItemId? ParentHandle);

    /// <summary>Checks an upload target and splits it into the references the API needs.</summary>
    internal UploadDestination ResolveDestination(GraphConnection connection, UploadTarget target)
    {
        if (target.Existing is { } existing)
        {
            if (GraphIds.IsVirtual(existing))
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            return new UploadDestination(null, null, GraphIds.Parse(existing), null);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        if (GraphIds.IsVirtual(parent))
        {
            throw StorageException.AccessDenied("store a file in the virtual root of the drive", parent);
        }

        CheckName(name);
        return new UploadDestination(GraphIds.Parse(parent), name, null, parent);
    }

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the service would refuse the name.</summary>
    internal static void CheckName(string name)
    {
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    /// <summary>The <c>fileSystemInfo</c> object for the given times, or <c>null</c> when none is given.</summary>
    internal static JsonObject? FileSystemInfo(DateTimeOffset? modified, DateTimeOffset? created)
    {
        if (modified is null && created is null)
        {
            return null;
        }

        var times = new JsonObject();
        if (modified is { } m)
        {
            times["lastModifiedDateTime"] = GraphPaths.Time(m);
        }

        if (created is { } c)
        {
            times["createdDateTime"] = GraphPaths.Time(c);
        }

        return times;
    }

    /// <summary>One simple upload (<c>PUT .../content</c>) of a buffered body.</summary>
    internal async Task<StorageItem> PutContentAsync(
        GraphConnection connection,
        UploadDestination destination,
        byte[] buffer,
        UploadOptions options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        Uri address = destination.Existing is { } existing
            ? Client.Resolve(existing.Path + "/content")
            : Client.Resolve(GraphPaths.ChildPath(destination.Parent!.Value, destination.Name!) + "/content?@microsoft.graph.conflictBehavior=" + GraphPaths.ConflictBehavior(options.Conflict));
        using var request = new HttpRequestMessage(HttpMethod.Put, address)
        {
            Content = UploadBodyContent.FromBuffer(buffer, buffer.Length, new ProgressThrottle(progress, _clock), cancellationToken),
        };
        request.Options.Set(ProviderHttpRequestOptions.Resendable, true);
        if (destination.Existing is not null && options.IfVersion is { } version)
        {
            request.Headers.TryAddWithoutValidation("If-Match", version);
        }

        ItemId subject = destination.Existing?.ToItemId() ?? destination.Parent!.Value.ToItemId();
        try
        {
            JsonElement answer = await Client.SendForJsonAsync(request, "PUT content", subject, GraphErrorContext.Item, anonymous: false, cancellationToken).ConfigureAwait(false)
                ?? throw GraphJson.Malformed("uploaded item");
            string driveId = (destination.Existing ?? destination.Parent!.Value).DriveId;
            return ReadAnswer(connection, answer, driveId, destination.ParentHandle);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && destination.Existing is null)
        {
            throw await RefineNameConflictAsync(destination, options.Conflict, exception, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Stores the requested times after an upload that could not carry them.</summary>
    internal async Task<StorageItem> ApplyUploadTimesAsync(GraphConnection connection, StorageItem item, UploadOptions options, CancellationToken cancellationToken)
    {
        if (FileSystemInfo(options.ModifiedUtc, options.CreatedUtc) is not { } times)
        {
            return item;
        }

        GraphRef reference = GraphIds.Parse(item.Id);
        JsonElement answer = await Client.SendJsonAsync(
            HttpMethod.Patch,
            ItemAddress(reference),
            new JsonObject { ["fileSystemInfo"] = times },
            "PATCH fileSystemInfo",
            item.Id,
            cancellationToken).ConfigureAwait(false) ?? throw GraphJson.Malformed("updated item");
        return ReadAnswer(connection, answer, reference.DriveId, item.ParentId);
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Integrity"/> when the stored digest contradicts the caller's.</summary>
    internal static void VerifyExpectedHash(StorageItem item, ContentHash? expected)
    {
        if (expected is not null && item.GetHash(expected.Algorithm) is { } stored && !stored.Matches(expected))
        {
            throw StorageException.Integrity($"the stored {expected.Algorithm} digest differs from the uploaded content", item.Id);
        }
    }

    /// <summary>
    /// A name conflict of a new child: with "replace" the name is held by something that cannot be replaced
    /// (a folder), otherwise the name is taken.
    /// </summary>
    private async Task<StorageException> RefineNameConflictAsync(
        UploadDestination destination,
        ConflictPolicy policy,
        StorageException conflict,
        CancellationToken cancellationToken)
    {
        if (policy == ConflictPolicy.Replace
            && await TryGetChildAsync(destination.ParentHandle!.Value, destination.Name!, cancellationToken).ConfigureAwait(false) is { IsFolder: true } holder)
        {
            return StorageException.WrongItemType(holder.Id, ItemKind.File);
        }

        return new StorageException(StorageErrorKind.AlreadyExists, $"'{destination.Name}' already exists in the folder.", conflict)
        {
            ItemId = destination.ParentHandle,
            ProviderCode = conflict.ProviderCode,
            ProviderMessage = conflict.ProviderMessage,
        };
    }

    private async Task<StorageItem> UploadThroughSessionAsync(
        UploadTarget target,
        Stream content,
        long total,
        UploadOptions options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        IUploadSession session = await BeginUploadAsync(target, total, options, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            bool completed = false;
            try
            {
                foreach (UploadPart part in UploadPlan.Create(total, GraphConstants.PreferredFragmentSize, Info.Limits, session.PartSize))
                {
                    var partProgress = progress is null ? null : new OffsetProgress(progress, part.Offset);
                    await session.WritePartAsync(part.Offset, content, part.Length, part.IsLast, partProgress, cancellationToken).ConfigureAwait(false);
                }

                StorageItem item = await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
                completed = true;
                VerifyExpectedHash(item, options.ExpectedHash);
                _downloadAddresses.TryRemove(item.Id, out _);
                return item;
            }
            finally
            {
                if (!completed)
                {
                    // All-or-nothing: an interrupted one-call upload leaves no session behind.
                    await AbortQuietlyAsync(session).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task AbortQuietlyAsync(IUploadSession session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await session.AbortAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            GraphLog.SessionAbortFailed(_logger, (exception as StorageException)?.Kind ?? StorageErrorKind.Timeout);
        }
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream content, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[length];
        int done = 0;
        while (done < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await content.ReadAsync(buffer.AsMemory(done, Math.Min(81920, length - done)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw StorageException.Integrity($"the content ended after {done} of {length} bytes");
            }

            done += read;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return buffer;
    }

    private async Task<DownloadAddress> GetDownloadAddressAsync(GraphRef reference, string? ifVersion, bool fresh, CancellationToken cancellationToken)
    {
        ItemId id = reference.ToItemId();
        TimeSpan lifetime = _hooks?.DownloadUrlLifetime ?? GraphConstants.DownloadUrlLifetime;
        if (!fresh
            && _downloadAddresses.TryGetValue(id, out DownloadAddress? cached)
            && _clock.GetElapsedTime(cached.IssuedAt) < lifetime
            && (ifVersion is null || string.Equals(ifVersion, cached.Version, StringComparison.Ordinal)))
        {
            return cached;
        }

        JsonElement? answer = await Client.TryGetJsonAsync(ItemAddress(reference, GraphConstants.DownloadSelect), "GET download address", id, cancellationToken).ConfigureAwait(false);
        if (answer is not { } item || GraphJson.IsDeleted(item))
        {
            _downloadAddresses.TryRemove(id, out _);
            throw StorageException.NotFound(id);
        }

        if (item.Has("folder") || item.Has("package"))
        {
            throw StorageException.WrongItemType(id, ItemKind.File);
        }

        string? version = item.GetString("eTag");
        if (ifVersion is not null && !string.Equals(ifVersion, version, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(id, "the file changed since it was last read");
        }

        Uri address = GraphJson.TryUri(item.GetString("@microsoft.graph.downloadUrl"))
            ?? throw StorageException.ContentUnavailable(id, "the service offers no download of this file to the account");
        var result = new DownloadAddress(address, version, item.GetInt64("size") ?? 0, _clock.GetTimestamp());
        _downloadAddresses[id] = result;
        return result;
    }

    /// <summary>Adds a fixed number to every report: the bytes of the parts before this one.</summary>
    private sealed class OffsetProgress(IProgress<long> inner, long offset) : IProgress<long>
    {
        public void Report(long value) => inner.Report(offset + value);
    }
}

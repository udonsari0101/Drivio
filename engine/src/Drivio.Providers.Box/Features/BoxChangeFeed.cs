using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box.Features;

/// <summary>
/// The account's event stream as a change feed: stream positions are the cursors, the events that change the
/// tree (<c>stream_type=changes</c>) become changes, and the long-poll server of <c>OPTIONS /events</c> holds a
/// request open until something happens.
/// </summary>
/// <remarks>
/// The drive shows the whole account, so every item event counts. Trash events and items that are no longer
/// active are deletions; reads (download, preview, open) are not changes. The service may deliver an event
/// twice; duplicates within a batch are dropped by event id. A batch is followed by another request while
/// the service still returns events (<see cref="ChangeBatch.HasMore"/>), because the service may return fewer
/// events than asked for although more are waiting.
/// </remarks>
internal sealed class BoxChangeFeed : IChangeFeed
{
    private static readonly HashSet<string> ReadOnlyEvents = new(StringComparer.Ordinal)
    {
        "ITEM_DOWNLOAD", "ITEM_PREVIEW", "ITEM_OPEN",
    };

    private static readonly HashSet<string> DeleteEvents = new(StringComparer.Ordinal)
    {
        "ITEM_TRASH",
    };

    private readonly BoxStorageProvider _provider;
    private readonly Lock _gate = new();
    private RealtimeServer? _server;

    public BoxChangeFeed(BoxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
    {
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        BoxEventPage page = await connection.Http.SendAsync(
            HttpMethod.Get,
            _provider.Endpoints.ApiUri("events?stream_position=now&stream_type=changes"),
            null,
            BoxJsonContext.Default.BoxEventPage,
            "Reading the current stream position",
            null,
            cancellationToken).ConfigureAwait(false);
        return Position(page.NextStreamPosition) ?? throw new StorageException(StorageErrorKind.Unknown, "The service answered without a stream position.");
    }

    /// <inheritdoc />
    public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        string query = string.Create(
            CultureInfo.InvariantCulture,
            $"events?stream_position={Uri.EscapeDataString(cursor)}&stream_type=changes&limit={BoxConstants.MaxEventPage}");
        BoxResult<BoxEventPage> result = await connection.Http.TrySendAsync(
            HttpMethod.Get,
            _provider.Endpoints.ApiUri(query),
            null,
            BoxJsonContext.Default.BoxEventPage,
            cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            StorageErrorKind kind = BoxErrors.KindOf(error);
            if (error.Status is 400 or 404 or 410 && kind is StorageErrorKind.Unknown or StorageErrorKind.NotFound)
            {
                // The position is no longer known to the service: everything cached is suspect.
                BoxLog.CursorReset(_provider.Logger, kind);
                string now = await GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false);
                return new ChangeBatch([], now, HasMore: false, ResetRequired: true);
            }

            throw BoxErrors.ToException(error, "Reading the event stream");
        }

        BoxEventPage page = result.Value!;
        var changes = new List<Change>(page.Entries?.Count ?? 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BoxEvent entry in page.Entries ?? [])
        {
            if (entry.EventId is { Length: > 0 } eventId && !seen.Add(eventId))
            {
                continue;
            }

            if (ToChange(connection, entry) is { } change)
            {
                changes.Add(change);
            }
        }

        string next = Position(page.NextStreamPosition) ?? cursor;
        return new ChangeBatch(changes, next, HasMore: page.ChunkSize > 0 && next != cursor);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero)
        {
            return false;
        }

        RealtimeServer server = await GetServerAsync(connection, cancellationToken).ConfigureAwait(false);
        TimeSpan wait = timeout < server.RetryTimeout ? timeout : server.RetryTimeout;
        Uri address = new(server.Url + (server.Url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "stream_position=" + Uri.EscapeDataString(cursor));
        BoxChannel channel = _provider.Endpoints.MayCarryToken(address) ? BoxChannel.Transfer : BoxChannel.Anonymous;

        using var limit = new CancellationTokenSource(wait, _provider.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            response = await connection.Http.SendAsync(request, channel, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Timeout && !cancellationToken.IsCancellationRequested)
        {
            Forget(server);
            return false;
        }

        using (response)
        {
            server.Use();
            if (!response.IsSuccessStatusCode)
            {
                Forget(server);
                BoxError error = await BoxErrors.ReadAsync(response, _provider.Clock, cancellationToken).ConfigureAwait(false);
                throw BoxErrors.ToException(error, "Waiting for changes");
            }

            BoxRealtimeMessage message;
            try
            {
                message = await BoxHttp.ReadAsync(response, BoxJsonContext.Default.BoxRealtimeMessage, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            string text = message.Message ?? string.Empty;
            BoxLog.RealtimeMessage(_provider.Logger, text);
            if (string.Equals(text, "new_change", StringComparison.Ordinal))
            {
                if (server.Exhausted)
                {
                    Forget(server);
                }

                return true;
            }

            // "reconnect" (nothing happened for a while), "max_retries" or anything unknown: a new server next time.
            Forget(server);
            return false;
        }
    }

    private Change? ToChange(BoxStorageProvider.Connection connection, BoxEvent entry)
    {
        if (entry.EventType is not { Length: > 0 } eventType || ReadOnlyEvents.Contains(eventType) || entry.Source.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        BoxItem? source;
        try
        {
            source = entry.Source.Deserialize(BoxJsonContext.Default.BoxItem);
        }
        catch (JsonException)
        {
            return null;
        }

        if (source is null || BoxMapper.TypeOf(source) is not { } type || string.IsNullOrEmpty(source.Id))
        {
            return null;
        }

        ItemId id = BoxIds.ToItemId(type, source.Id);
        if (DeleteEvents.Contains(eventType) || !BoxMapper.IsActive(source))
        {
            return new Change(ChangeKind.Deleted, id, null);
        }

        StorageItem? item = string.IsNullOrEmpty(source.Name) && type != BoxItemType.Folder ? null : connection.Mapper.Map(source);
        return new Change(ChangeKind.Upserted, id, item);
    }

    private async Task<RealtimeServer> GetServerAsync(BoxStorageProvider.Connection connection, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_server is { Exhausted: false } cached)
            {
                return cached;
            }
        }

        BoxRealtimeServers servers = await connection.Http.SendAsync(
            HttpMethod.Options,
            _provider.Endpoints.ApiUri("events"),
            null,
            BoxJsonContext.Default.BoxRealtimeServers,
            "Asking for the long-poll server",
            null,
            cancellationToken).ConfigureAwait(false);
        BoxRealtimeServer entry = servers.Entries?.FirstOrDefault(server => string.Equals(server.Type, "realtime_server", StringComparison.Ordinal) && !string.IsNullOrEmpty(server.Url))
            ?? throw new StorageException(StorageErrorKind.NotSupported, "The service offers no long-poll server.");
        if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out Uri? url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            throw new StorageException(StorageErrorKind.Unknown, "The service named a long-poll server without a usable address.");
        }

        var server = new RealtimeServer(
            entry.Url!,
            TimeSpan.FromSeconds(Math.Clamp(Number(entry.RetryTimeout) ?? 610, 5, 3600)),
            (int)Math.Clamp(Number(entry.MaxRetries) ?? 10, 1, 1000));
        lock (_gate)
        {
            _server = server;
        }

        return server;
    }

    private void Forget(RealtimeServer server)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_server, server))
            {
                _server = null;
            }
        }
    }

    private static string? Position(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String when !string.IsNullOrEmpty(value.GetString()) => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    private static double? Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
        _ => null,
    };

    /// <summary>One long-poll server: its address, how long it holds a request, and how often it may be used.</summary>
    private sealed class RealtimeServer(string url, TimeSpan retryTimeout, int maxUses)
    {
        private int _uses;

        public string Url { get; } = url;

        public TimeSpan RetryTimeout { get; } = retryTimeout;

        public bool Exhausted => Volatile.Read(ref _uses) >= maxUses;

        public void Use() => Interlocked.Increment(ref _uses);
    }
}

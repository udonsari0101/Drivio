using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The change feed of a mount, built on the delta query of every drive it spans (<c>root/delta</c>): the
/// cursor holds one delta link per drive. The service has no long poll (it notifies through web hooks,
/// which a desktop client cannot receive), so waiting merely delays.
/// </summary>
/// <remarks>
/// The delta query reports every change of a drive. A mount rooted at a folder of a work or school drive
/// therefore also hears about items outside its root; such changes name items the caller does not know and
/// are ignored by it. A cursor the service no longer accepts (410 with a resync code) or one of another set
/// of drives resets the caller's cache.
/// </remarks>
internal sealed class GraphChangeFeed : IChangeFeed
{
    private const string CursorPrefix = "g1.";

    private readonly GraphStorageProvider _provider;
    private readonly IReadOnlyList<string> _drives;

    public GraphChangeFeed(GraphStorageProvider provider, IReadOnlyList<string> drives)
    {
        _provider = provider;
        _drives = drives;
    }

    /// <inheritdoc />
    public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GraphClient client = _provider.Client;
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string drive in _drives)
        {
            JsonElement answer = await client.GetJsonAsync(
                client.Resolve("drives/" + GraphPaths.Segment(drive) + "/root/delta?token=latest"),
                "GET delta (latest)",
                null,
                GraphErrorContext.Item,
                cancellationToken).ConfigureAwait(false);
            links[drive] = ReadLink(client, answer, "@odata.deltaLink") ?? throw GraphJson.Malformed("delta link");
        }

        return Pack(links);
    }

    /// <inheritdoc />
    public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        cancellationToken.ThrowIfCancellationRequested();
        GraphConnection connection = _provider.RequireConnection();
        GraphClient client = _provider.Client;
        Dictionary<string, string>? links = Unpack(cursor);
        if (links is null || links.Count != _drives.Count || !_drives.All(links.ContainsKey)
            || links.Values.Any(link => GraphJson.TryUri(link) is not { } address || !client.IsApiAddress(address)))
        {
            GraphLog.ChangeFeedReset(_provider.Logger, "cursor.foreign");
            return new ChangeBatch([], await GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false), HasMore: false, ResetRequired: true);
        }

        var changes = new List<Change>();
        var next = new Dictionary<string, string>(links, StringComparer.Ordinal);
        bool hasMore = false;
        foreach (string drive in _drives)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(links[drive]));
            using HttpResponseMessage response = await client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Gone)
            {
                GraphError error = await GraphErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
                GraphLog.ChangeFeedReset(_provider.Logger, error.DiagnosticCode);
                return new ChangeBatch([], await GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false), HasMore: false, ResetRequired: true);
            }

            JsonElement page = await ReadPageAsync(client, response, cancellationToken).ConfigureAwait(false);
            foreach (JsonElement value in page.GetArray("value"))
            {
                if (value.GetString("id") is not { } id)
                {
                    continue;
                }

                if (GraphJson.IsDeleted(value))
                {
                    changes.Add(new Change(ChangeKind.Deleted, GraphIds.Of(drive, id), null));
                    continue;
                }

                StorageItem item = _provider.ReadAnswer(connection, value, drive);
                changes.Add(new Change(ChangeKind.Upserted, item.Id, item));
            }

            if (ReadLink(client, page, "@odata.nextLink") is { } nextLink)
            {
                next[drive] = nextLink;
                hasMore = true;
            }
            else
            {
                next[drive] = ReadLink(client, page, "@odata.deltaLink") ?? throw GraphJson.Malformed("delta link");
            }
        }

        string nextCursor = changes.Count == 0 && !hasMore ? cursor : Pack(next);
        return new ChangeBatch(changes, nextCursor, hasMore);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout > TimeSpan.Zero)
        {
            await Task.Delay(timeout, _provider.Clock, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static string? ReadLink(GraphClient client, JsonElement page, string name)
    {
        if (page.GetString(name) is not { Length: > 0 } text)
        {
            return null;
        }

        Uri link = GraphJson.TryUri(text) ?? throw GraphJson.Malformed("delta link");
        if (!client.IsApiAddress(link))
        {
            throw new StorageException(StorageErrorKind.Transient, "The service named a delta link outside its API.") { ProviderCode = "foreign.link" };
        }

        return link.AbsoluteUri;
    }

    private static async Task<JsonElement> ReadPageAsync(GraphClient client, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await client.EnsureSuccessAsync(response, "GET delta", null, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                return document.RootElement.Clone();
            }
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, "The delta page could not be read.", exception) { ProviderCode = "malformed.response" };
        }
    }

    private static string Pack(Dictionary<string, string> links)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach ((string drive, string link) in links.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteString(drive, link);
            }

            writer.WriteEndObject();
        }

        return CursorPrefix + Base64Url.EncodeToString(buffer.ToArray());
    }

    private static Dictionary<string, string>? Unpack(string cursor)
    {
        if (!cursor.StartsWith(CursorPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(Base64Url.DecodeFromChars(cursor.AsSpan(CursorPrefix.Length)));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var links = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                links[property.Name] = property.Value.GetString()!;
            }

            return links;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }
}

using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// A resumable upload session of Microsoft Graph (<c>createUploadSession</c>): fragments are sent in order to
/// the session's pre-authenticated address, every fragment except the last a multiple of 320 KiB and below
/// 60 MiB; the service completes the file with the last byte. The session survives a process restart
/// through <see cref="ResumeToken"/> until the service's expiry, which every fragment extends.
/// </summary>
/// <remarks>
/// The upload address is sent without the access token, as the service asks. Not thread-safe beyond the
/// contract of <see cref="IUploadSession"/>: parts are sent one at a time in ascending order.
/// </remarks>
internal sealed class GraphUploadSession : IUploadSession
{
    private const int TokenVersion = 1;

    private readonly GraphStorageProvider _provider;
    private readonly GraphConnection _connection;
    private readonly GraphStorageProvider.UploadDestination _destination;
    private readonly UploadOptions _options;
    private readonly long _total;
    private readonly Uri? _uploadUrl;
    private long _committed;
    private DateTimeOffset? _expires;
    private StorageItem? _completed;
    private bool _finished;
    private int _disposed;

    /// <summary>Creates the local side of a session.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="connection">The connection it belongs to.</param>
    /// <param name="destination">Where the file goes.</param>
    /// <param name="options">The upload options (conflict rule, times, expected digest).</param>
    /// <param name="total">The length of the file.</param>
    /// <param name="uploadUrl">The session's address; <c>null</c> for an empty file, which is stored by a simple upload.</param>
    /// <param name="expires">When the service drops the session, when known.</param>
    public GraphUploadSession(
        GraphStorageProvider provider,
        GraphConnection connection,
        GraphStorageProvider.UploadDestination destination,
        UploadOptions options,
        long total,
        Uri? uploadUrl = null,
        DateTimeOffset? expires = null)
    {
        _provider = provider;
        _connection = connection;
        _destination = destination;
        _options = options;
        _total = total;
        _uploadUrl = uploadUrl;
        _expires = expires;
    }

    /// <inheritdoc />
    public string? ResumeToken => _uploadUrl is null ? null : WriteToken();

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Volatile.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => _expires;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset != CommittedBytes)
        {
            throw new StorageException(StorageErrorKind.Conflict, $"The session expects the part at byte {CommittedBytes}, not at {offset}.")
            {
                ProviderCode = "offset.rejected",
            };
        }

        if (offset + length > _total || (isLast && offset + length != _total) || (!isLast && offset + length == _total && length > 0))
        {
            throw new ArgumentException("The part does not fit the file's length and its position.", nameof(length));
        }

        if (!isLast && length % GraphConstants.FragmentAlignment != 0)
        {
            throw new ArgumentException("Every part except the last must be a multiple of 320 KiB.", nameof(length));
        }

        if (_uploadUrl is null)
        {
            // The empty file: nothing to send before completion.
            return;
        }

        long sent = 0;
        while (sent < length)
        {
            long fragment = Math.Min(length - sent, GraphConstants.MaxFragmentSize);
            await SendFragmentAsync(offset + sent, content, fragment, progress, sent, cancellationToken).ConfigureAwait(false);
            sent += fragment;
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (_uploadUrl is null || _completed is not null)
        {
            return CommittedBytes;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _uploadUrl);
        JsonElement answer = await _provider.Client.SendForJsonAsync(request, "GET upload session", null, GraphErrorContext.UploadSession, anonymous: true, cancellationToken).ConfigureAwait(false)
            ?? throw GraphJson.Malformed("upload session status");
        ApplyRanges(answer);
        return CommittedBytes;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (_completed is { } done)
        {
            _finished = true;
            return done;
        }

        if (_finished)
        {
            throw new InvalidOperationException("The upload session is already finished.");
        }

        if (_uploadUrl is null)
        {
            StorageItem empty = await _provider.PutContentAsync(_connection, _destination, [], _options, null, cancellationToken).ConfigureAwait(false);
            empty = await _provider.ApplyUploadTimesAsync(_connection, empty, _options, cancellationToken).ConfigureAwait(false);
            _completed = empty;
            _finished = true;
            return empty;
        }

        if (CommittedBytes < _total)
        {
            throw new InvalidOperationException("The upload session cannot be completed before every part was sent.");
        }

        // Every byte was sent but the answer to the last part was lost: the service finished the file with it.
        StorageItem? stored = _destination.Existing is { } existing
            ? await _provider.GetItemAsync(_connection, existing, cancellationToken).ConfigureAwait(false)
            : await _provider.TryGetChildAsync(_destination.ParentHandle!.Value, _destination.Name!, cancellationToken).ConfigureAwait(false);
        if (stored is { IsFile: true } file && file.Size == _total)
        {
            _completed = file;
            _finished = true;
            return file;
        }

        throw StorageException.SessionExpired();
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (_finished)
        {
            return;
        }

        _finished = true;
        if (_uploadUrl is null || _completed is not null)
        {
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Delete, _uploadUrl);
        using HttpResponseMessage response = await _provider.Client.SendRawAsync(request, anonymous: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        await _provider.Client.EnsureSuccessAsync(response, "DELETE upload session", null, GraphErrorContext.UploadSession, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // The service keeps the session until it expires, so that it can be resumed through the token.
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    /// <summary>Takes the committed prefix from <c>nextExpectedRanges</c> of a status answer.</summary>
    internal void ApplyRanges(JsonElement answer)
    {
        if (answer.GetTime("expirationDateTime") is { } expires)
        {
            _expires = expires;
        }

        long? start = null;
        foreach (JsonElement range in answer.GetArray("nextExpectedRanges"))
        {
            if (range.ValueKind == JsonValueKind.String && ParseRangeStart(range.GetString()) is { } value)
            {
                start = start is null ? value : Math.Min(start.Value, value);
            }
        }

        if (start is { } committed)
        {
            Volatile.Write(ref _committed, Math.Clamp(committed, 0, _total));
        }
    }

    /// <summary>The state written into a resume token.</summary>
    internal sealed record TokenState(Uri UploadUrl, long Total, GraphStorageProvider.UploadDestination Destination, UploadOptions Options);

    /// <summary>Reads a resume token of this provider; <c>null</c> when it is not one.</summary>
    internal static TokenState? TryReadToken(string token)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(Base64Url.DecodeFromChars(token));
            JsonElement root = document.RootElement;
            if (root.GetInt64("v") != TokenVersion
                || GraphJson.TryUri(root.GetString("u")) is not { } url
                || url.Scheme is not ("https" or "http")
                || root.GetInt64("t") is not { } total
                || total <= 0
                || root.GetString("d") is not { Length: > 0 } drive)
            {
                return null;
            }

            GraphRef? parent = root.GetString("p") is { Length: > 0 } p ? new GraphRef(drive, p) : null;
            GraphRef? existing = root.GetString("e") is { Length: > 0 } e ? new GraphRef(drive, e) : null;
            string? name = root.GetString("n");
            if ((parent is null || name is null) && existing is null)
            {
                return null;
            }

            var destination = new GraphStorageProvider.UploadDestination(parent, name, existing, parent?.ToItemId());
            var options = new UploadOptions
            {
                Conflict = Enum.TryParse(root.GetString("c"), out ConflictPolicy conflict) ? conflict : ConflictPolicy.Replace,
            };
            return new TokenState(url, total, destination, options);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private static long? ParseRangeStart(string? range)
    {
        if (string.IsNullOrEmpty(range))
        {
            return null;
        }

        int dash = range.IndexOf('-', StringComparison.Ordinal);
        string first = dash < 0 ? range : range[..dash];
        return long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out long start) ? start : null;
    }

    private async Task SendFragmentAsync(long start, Stream content, long length, IProgress<long>? progress, long progressBase, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, _uploadUrl)
        {
            Content = UploadBodyContent.FromStream(content, length, new ProgressThrottle(progress, _provider.Clock, progressBase), cancellationToken),
        };
        request.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + length - 1, _total);

        using HttpResponseMessage response = await _provider.Client.SendRawAsync(request, anonymous: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            JsonElement status = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _committed, start + length);
            ApplyRanges(status);
            GraphLog.SessionCommitted(_provider.Logger, CommittedBytes, _total);
            return;
        }

        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            JsonElement item = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            GraphRef target = _destination.Existing ?? _destination.Parent!.Value;
            StorageItem stored = _provider.ReadAnswer(_connection, item, target.DriveId, _destination.ParentHandle);
            Volatile.Write(ref _committed, _total);
            _completed = stored;
            return;
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The service already has (part of) this range: learn what it holds and accept the fragment when covered.
            await QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
            if (CommittedBytes >= start + length)
            {
                return;
            }

            throw new StorageException(StorageErrorKind.Conflict, "The service did not accept the range of the part.") { ProviderCode = "416" };
        }

        (StorageException exception, GraphError error) = await _provider.Client.ReadFailureAsync(response, "PUT upload fragment", null, GraphErrorContext.UploadSession, cancellationToken).ConfigureAwait(false);
        if (error.Is("nameAlreadyExists"))
        {
            throw new StorageException(StorageErrorKind.AlreadyExists, "Another item took the name while the file was being uploaded.", exception)
            {
                ItemId = _destination.ParentHandle,
                ProviderCode = exception.ProviderCode,
            };
        }

        throw exception;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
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
            throw new StorageException(StorageErrorKind.Transient, "The answer of the upload session could not be read.", exception) { ProviderCode = "malformed.response" };
        }
    }

    private string WriteToken()
    {
        GraphRef target = _destination.Existing ?? _destination.Parent!.Value;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", TokenVersion);
            writer.WriteString("u", _uploadUrl!.AbsoluteUri);
            writer.WriteNumber("t", _total);
            writer.WriteString("d", target.DriveId);
            if (_destination.Existing is { } existing)
            {
                writer.WriteString("e", existing.ItemId);
            }
            else
            {
                writer.WriteString("p", _destination.Parent!.Value.ItemId);
                writer.WriteString("n", _destination.Name);
            }

            writer.WriteString("c", _options.Conflict.ToString());
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.ToArray());
    }

    private void ThrowIfUnusable()
    {
        ThrowIfDisposed();
        if (_finished || _completed is not null)
        {
            throw new InvalidOperationException("The upload session is finished.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}

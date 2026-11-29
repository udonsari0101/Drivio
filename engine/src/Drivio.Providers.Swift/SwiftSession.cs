using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Keystone;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>
/// The state of one successful connect: the region and storage URL the container lives at, what the cluster
/// supports, and the request pipeline that attaches the token, applies the time limit, renews a rejected
/// token once and maps failures.
/// </summary>
internal sealed class SwiftSession
{
    private static readonly UriCreationOptions RawPath = new() { DangerousDisablePathAndQueryCanonicalization = true };

    private readonly SwiftTransport _transport;
    private readonly SwiftAuthenticator _authenticator;
    private readonly string _storageBase;
    private int _bulkDelete;
    private int _segmentContainerReady;

    public SwiftSession(SwiftTransport transport, SwiftAuthenticator authenticator, SwiftSettings settings, SwiftEndpoint endpoint, SwiftServerInfo info, ILogger logger)
    {
        _transport = transport;
        _authenticator = authenticator;
        Settings = settings;
        Endpoint = endpoint;
        Info = info;
        Logger = logger;
        Container = settings.Container ?? throw new ArgumentException("The settings name no container.", nameof(settings));
        SegmentContainer = settings.SegmentContainer!;
        _storageBase = endpoint.StorageUrl.AbsoluteUri.TrimEnd('/');
        _bulkDelete = info.BulkDelete switch { true => 1, false => 0, null => -1 };
        Names = new NameRules
        {
            MaxLength = info.MaxObjectNameBytes,
            MaxUtf8Bytes = info.MaxObjectNameBytes,
            MaxPathLength = info.MaxObjectNameBytes,
            ForbidsControlChars = true,
            AllowsLeadingOrTrailingSpaceOrDot = true,
        };
    }

    public SwiftSettings Settings { get; }

    public SwiftEndpoint Endpoint { get; }

    public SwiftServerInfo Info { get; }

    public ILogger Logger { get; }

    /// <summary>The drive's container.</summary>
    public string Container { get; }

    /// <summary>The container of the segments of large objects.</summary>
    public string SegmentContainer { get; }

    /// <summary>The naming rules of the store.</summary>
    public NameRules Names { get; }

    /// <summary>The time limit of one request without progress.</summary>
    public TimeSpan RequestTimeout => _transport.RequestTimeout;

    /// <summary>Whether bulk deletes are known to work (<c>true</c>), known not to (<c>false</c>), or untried (<c>null</c>).</summary>
    public bool? BulkDelete
    {
        get => Volatile.Read(ref _bulkDelete) switch { 1 => true, 0 => false, _ => null };
        set => Volatile.Write(ref _bulkDelete, value switch { true => 1, false => 0, null => -1 });
    }

    /// <summary>Whether the segment container was created (or found) during this connection.</summary>
    public bool SegmentContainerReady
    {
        get => Volatile.Read(ref _segmentContainerReady) == 1;
        set => Volatile.Write(ref _segmentContainerReady, value ? 1 : 0);
    }

    /// <summary>The path of an object of the drive's container.</summary>
    public string ObjectPath(string name) => SwiftPaths.ObjectPath(Container, name);

    /// <summary>The path of a segment object.</summary>
    public string SegmentPath(string name) => SwiftPaths.ObjectPath(SegmentContainer, name);

    /// <summary>The absolute address of a path below the storage URL, sent exactly as escaped.</summary>
    public Uri BuildUri(string path, string? query) =>
        new(_storageBase + path + (string.IsNullOrEmpty(query) ? string.Empty : "?" + query), RawPath);

    /// <summary>
    /// Checks a new name against the rules of the store: one segment, not "." or "..", no control characters,
    /// and a resulting object name within the name length limit.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    public void CheckNewName(ItemId parent, string name, bool isFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        string full = SwiftPaths.ToName(SwiftPaths.Child(parent, name, isFolder));
        if (Encoding.UTF8.GetByteCount(full) > Info.MaxObjectNameBytes)
        {
            throw StorageException.InvalidName(name, string.Create(CultureInfo.InvariantCulture, $"the object name would exceed {Info.MaxObjectNameBytes} bytes"));
        }
    }

    /// <summary>
    /// Sends a request: attaches the token (renewing it when it is about to expire), applies the inactivity
    /// limit, renews a token the store rejected and repeats the request once, and turns failures into
    /// <see cref="StorageException"/>s. Returns the response of a success status or of a status in
    /// <see cref="SwiftRequest.Accept"/>, with its body not read yet; the caller disposes it.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(SwiftRequest request, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            KeystoneToken token = await _authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            using var message = new HttpRequestMessage(request.Method, BuildUri(request.Path, request.Query));
            message.Headers.TryAddWithoutValidation(SwiftConstants.AuthTokenHeader, token.Id);
            HttpContent? content = request.Body?.CreateContent() ?? request.Content?.Invoke();
            if (content is not null)
            {
                message.Content = content;
                if (request.Body is { PreferContinue: true })
                {
                    // A rejected token or a refused upload is answered before the body is sent, so the body
                    // can still go with the repeat.
                    message.Headers.ExpectContinue = true;
                }
            }

            request.Configure?.Invoke(message);

            using var watchdog = new InactivityWatchdog(_transport.RequestTimeout, cancellationToken);
            (content as SwiftUploadContent)?.Attach(watchdog);
            HttpResponseMessage response;
            try
            {
                response = await _transport.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException exception) when (watchdog.Expired)
            {
                throw new StorageException(StorageErrorKind.Timeout, $"'{request.Operation}' timed out.", exception) { ItemId = request.Item };
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException or AuthenticationException
                or StorageException or InvalidOperationException)
            {
                throw SwiftErrors.FromTransport(exception, request.Operation, request.Item);
            }
            finally
            {
                (content as SwiftUploadContent)?.Attach(null);
            }

            int status = (int)response.StatusCode;
            if (status == 401 && attempt == 0 && request.Repeatable && (request.Body is null || request.Body.CanReplay))
            {
                response.Dispose();
                await _authenticator.RenewAfterRejectionAsync(token, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if ((status >= 200 && status < 300) || request.Accept.Contains(status))
            {
                return response;
            }

            using (response)
            {
                throw await SwiftErrors.FromResponseAsync(response, request.Operation, request.Item, request.ErrorContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sends a request and discards the body of the answer.</summary>
    public async Task<int> SendAndCloseAsync(SwiftRequest request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    /// <summary>Reads a JSON body under the inactivity limit; an empty body gives <c>null</c>. Disposes the response.</summary>
    public async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, string operation, CancellationToken cancellationToken)
    {
        using (response)
        {
            if (response.Content.Headers.ContentLength == 0 || (int)response.StatusCode == 204)
            {
                return default;
            }

            try
            {
                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var stream = new TimedReadStream(response, body, _transport.RequestTimeout, 0, null);
                return await JsonSerializer.DeserializeAsync(stream, type, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException exception)
            {
                throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the store answered with unreadable JSON.", exception);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
            {
                throw SwiftErrors.FromTransport(exception, operation, null);
            }
        }
    }

    /// <summary>Reads a text body under the inactivity limit. Disposes the response.</summary>
    public async Task<string> ReadTextAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        using (response)
        {
            try
            {
                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var stream = new TimedReadStream(response, body, _transport.RequestTimeout, 0, null);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
            {
                throw SwiftErrors.FromTransport(exception, operation, null);
            }
        }
    }
}

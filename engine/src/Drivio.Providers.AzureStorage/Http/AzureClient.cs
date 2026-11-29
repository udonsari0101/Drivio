using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>
/// The HTTP side of one provider instance: a pooled connection handler with the drive's proxy and time
/// limits, Shared Key signing of every request, the request time limit, and the mapping of failures.
/// </summary>
/// <remarks>
/// <para>
/// Pooling: one handler serves every request; up to <see cref="AzureConstants.MaxConnectionsPerServer"/>
/// sockets are opened per host, enough for the file system's parallel range reads and part uploads while open
/// read streams pin a socket each. Redirects are never followed and nothing is decompressed.
/// </para>
/// <para>
/// No request is repeated, except once when the service refused the request time because this computer's
/// clock is off: the request is then signed again with the service's time (requests whose body was read from
/// a stream are not repeated; the next request uses the corrected time).
/// </para>
/// </remarks>
internal sealed class AzureClient : IDisposable
{
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly Func<X509Certificate2, bool>? _testTrust;
    private long _clockOffsetTicks;
    private long _requests;
    private string? _server;

    public AzureClient(AzureSettings settings, AzureTestHooks? hooks, ILogger logger, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
        _logger = logger;
        _clock = clock;
        _testTrust = hooks?.TrustCertificate;
        _handler = new SocketsHttpHandler
        {
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = AzureConstants.MaxConnectionsPerServer,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = settings.Proxy is not null,
            Proxy = settings.Proxy,
            Expect100ContinueTimeout = TimeSpan.FromSeconds(1),
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = ValidateCertificate },
        };

        if (hooks?.ConnectRedirect is { } redirect)
        {
            _handler.ConnectCallback = async (context, cancellationToken) =>
            {
                EndPoint target = redirect(context.DnsEndPoint.Host, context.DnsEndPoint.Port) ?? context.DnsEndPoint;
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(target, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        _http = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (!_http.DefaultRequestHeaders.UserAgent.TryParseAdd(settings.UserAgent))
        {
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Drivio", null));
        }
    }

    /// <summary>The settings the client was made for.</summary>
    public AzureSettings Settings { get; }

    /// <summary>The first <c>Server</c> header an answer carried, for the server description.</summary>
    public string? ServerHeader => Volatile.Read(ref _server);

    /// <summary>Number of requests sent, for diagnostics and tests.</summary>
    public long RequestCount => Interlocked.Read(ref _requests);

    /// <summary>The correction applied to this computer's clock when signing.</summary>
    public TimeSpan ClockOffset => TimeSpan.FromTicks(Interlocked.Read(ref _clockOffsetTicks));

    /// <summary>The address of a container, share, blob, file or directory (and of the account itself).</summary>
    /// <param name="container">The container or share; <c>null</c> for the account.</param>
    /// <param name="path">The path inside it, not encoded; may end with '/'.</param>
    /// <param name="query">Query parameters (decoded); <c>null</c> for none.</param>
    public Uri BuildUri(string? container, string path, IReadOnlyList<KeyValuePair<string, string>>? query = null)
    {
        var text = new StringBuilder(Settings.ServiceUri.AbsoluteUri.Length + path.Length + 64);
        text.Append(Settings.ServiceUri.AbsoluteUri.TrimEnd('/')).Append('/');
        if (container is not null)
        {
            text.Append(Uri.EscapeDataString(container));
            if (path.Length > 0)
            {
                text.Append('/').Append(EscapePath(path));
            }
        }

        if (query is { Count: > 0 })
        {
            char separator = '?';
            foreach ((string name, string value) in query)
            {
                text.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }
        }

        return new Uri(text.ToString(), UriKind.Absolute);
    }

    /// <summary>A path with every segment percent-encoded (RFC 3986 unreserved characters kept), separators kept.</summary>
    public static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>
    /// Sends a request and returns the successful answer with its body still unread; the caller disposes it.
    /// An unsuccessful answer becomes an <see cref="AzureRequestException"/>; a failure of the transport a
    /// <see cref="StorageException"/> of the matching connection-level kind; cancellation by the caller an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(AzureRequest request, AzureOperation operation, ItemId? item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        string description = request.Describe();
        for (int attempt = 0; ; attempt++)
        {
            DateTimeOffset signedAt = Now();
            HttpResponseMessage response;
            long started = Stopwatch.GetTimestamp();
            using (var watchdog = new InactivityWatchdog(Settings.RequestTimeout, cancellationToken))
            {
                using HttpRequestMessage message = BuildMessage(request, signedAt, watchdog);
                Interlocked.Increment(ref _requests);
                try
                {
                    response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (FindSourceFailure(exception) is { } source)
                {
                    ExceptionDispatchInfo.Throw(source);
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException or OperationCanceledException
                    or System.Security.Authentication.AuthenticationException)
                {
                    throw AzureErrors.FromTransport(exception, description, watchdog.Expired);
                }
            }

            int status = (int)response.StatusCode;
            AzureLog.Exchange(_logger, description, status, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (_server is null && response.Headers.Server.Count > 0)
            {
                Interlocked.CompareExchange(ref _server, response.Headers.Server.ToString(), null);
            }

            if (status is >= 200 and < 300)
            {
                return response;
            }

            using (response)
            {
                AzureErrorBody body;
                using (var watchdog = new InactivityWatchdog(Settings.RequestTimeout, cancellationToken))
                {
                    try
                    {
                        body = await AzureErrors.ReadBodyAsync(response, watchdog.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        body = AzureErrorBody.None;
                    }
                }

                if (status == 403 && body.Code is "AuthenticationFailed" && response.Headers.Date is { } serverTime)
                {
                    TimeSpan skew = serverTime - signedAt;
                    if (skew.Duration() > AzureConstants.ClockSkewTolerance)
                    {
                        Interlocked.Exchange(ref _clockOffsetTicks, (serverTime - _clock.GetUtcNow()).Ticks);
                        AzureLog.ClockSkew(_logger, skew);
                        if (attempt == 0 && request.IsRepeatable)
                        {
                            continue;
                        }
                    }
                }

                throw AzureErrors.Create(status, operation, description, body, AzureErrors.GetRetryAfter(response, _clock.GetUtcNow()), item);
            }
        }
    }

    /// <summary>Sends a request whose answer carries nothing but headers; returns the headers of a successful answer.</summary>
    public async Task<AzureHeaders> SendForHeadersAsync(AzureRequest request, AzureOperation operation, ItemId? item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, operation, item, cancellationToken).ConfigureAwait(false);
        return new AzureHeaders(response);
    }

    /// <summary>Sends a request and reads the XML document of the successful answer.</summary>
    public async Task<(XDocument Document, AzureHeaders Headers)> SendForXmlAsync(AzureRequest request, AzureOperation operation, ItemId? item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, operation, item, cancellationToken).ConfigureAwait(false);
        using var watchdog = new InactivityWatchdog(Settings.RequestTimeout, cancellationToken);
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var kicking = new KickingStream(stream, watchdog);
                using XmlReader reader = XmlReader.Create(kicking, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                XDocument document = await XDocument.LoadAsync(reader, LoadOptions.None, watchdog.Token).ConfigureAwait(false);
                return (document, new AzureHeaders(response));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (watchdog.Expired)
        {
            throw StorageException.Timeout(request.Describe(), exception);
        }
        catch (XmlException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, $"{request.Describe()} got an answer that is not valid XML.", exception);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or SocketException)
        {
            throw StorageException.Offline($"{request.Describe()} broke off", exception);
        }
    }

    /// <summary>Opens the body of a successful answer as a download stream with the request time limit per read.</summary>
    public async Task<Stream> OpenBodyAsync(HttpResponseMessage response, long skip, long? limit, CancellationToken cancellationToken)
    {
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new AzureReadStream(response, body, Settings.RequestTimeout, skip, limit);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    /// <summary>The current time with the correction for this computer's clock.</summary>
    private DateTimeOffset Now() => _clock.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _clockOffsetTicks));

    private HttpRequestMessage BuildMessage(AzureRequest request, DateTimeOffset now, InactivityWatchdog watchdog)
    {
        Uri uri = BuildUri(request.Container, request.Path, request.Query);
        var message = new HttpRequestMessage(request.Method, uri);
        var headers = new List<KeyValuePair<string, string>>(request.Headers.Count + 2)
        {
            new("x-ms-date", now.UtcDateTime.ToString("R", CultureInfo.InvariantCulture)),
            new("x-ms-version", AzureConstants.ApiVersion),
        };
        headers.AddRange(request.Headers);
        foreach ((string name, string value) in headers)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }

        if (request.IfMatch is not null)
        {
            message.Headers.TryAddWithoutValidation("If-Match", request.IfMatch);
        }

        if (request.IfNoneMatch is not null)
        {
            message.Headers.TryAddWithoutValidation("If-None-Match", request.IfNoneMatch);
        }

        HttpContent? content = null;
        if (request.Stream is { } stream)
        {
            content = stream.CreateContent(watchdog);
        }
        else if (request.Body is { } body)
        {
            content = new ByteArrayContent(body);
            content.Headers.ContentLength = body.LongLength;
        }
        else if (request.Method == HttpMethod.Put || request.Method == HttpMethod.Post)
        {
            content = new ByteArrayContent([]);
            content.Headers.ContentLength = 0;
        }

        if (content is not null)
        {
            if (request.ContentType is not null)
            {
                content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
            }

            if (request.ContentMd5 is not null)
            {
                content.Headers.TryAddWithoutValidation("Content-MD5", request.ContentMd5);
            }

            message.Content = content;
        }

        var standard = new SignedStandardHeaders
        {
            ContentLength = content is null ? null : request.ContentLength,
            ContentMd5 = content is null ? null : request.ContentMd5,
            ContentType = content is null ? null : request.ContentType,
            IfMatch = request.IfMatch,
            IfNoneMatch = request.IfNoneMatch,
        };

        string stringToSign = SharedKeySigner.BuildStringToSign(request.Method.Method, standard, headers, Settings.Account, uri.AbsolutePath, request.Query);
        message.Headers.TryAddWithoutValidation("Authorization", SharedKeySigner.AuthorizationValue(Settings.Account, Settings.Key, stringToSign));
        return message;
    }

    private bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (_testTrust is null || certificate is null)
        {
            return false;
        }

        X509Certificate2? created = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        try
        {
            return _testTrust(created ?? (X509Certificate2)certificate);
        }
        finally
        {
            created?.Dispose();
        }
    }

    private static Exception? FindSourceFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SourceStreamException source)
            {
                return source.InnerException is EndOfStreamException end
                    ? StorageException.Integrity(end.Message)
                    : source.InnerException;
            }
        }

        return null;
    }

    /// <summary>Restarts the inactivity limit whenever a chunk of the body arrives.</summary>
    private sealed class KickingStream(Stream inner, InactivityWatchdog watchdog) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken.CanBeCanceled ? cancellationToken : watchdog.Token).ConfigureAwait(false);
            watchdog.Kick();
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            watchdog.Kick();
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The headers of a successful answer, read once.</summary>
internal sealed class AzureHeaders
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public AzureHeaders(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        Status = (int)response.StatusCode;
        foreach ((string name, IEnumerable<string> values) in response.Headers)
        {
            _values[name] = string.Join(",", values);
        }

        foreach ((string name, IEnumerable<string> values) in response.Content.Headers)
        {
            _values[name] = string.Join(",", values);
        }
    }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>A header's value, or <c>null</c>.</summary>
    public string? this[string name] => _values.TryGetValue(name, out string? value) ? value : null;

    /// <summary>The entity tag without quotes.</summary>
    public string? ETag => AzureValues.NormalizeETag(this["ETag"]);

    /// <summary>The <c>Last-Modified</c> time.</summary>
    public DateTimeOffset? LastModified => AzureValues.ParseHttpDate(this["Last-Modified"]);

    /// <summary>The <c>Content-Length</c>.</summary>
    public long? ContentLength =>
        long.TryParse(this["Content-Length"], NumberStyles.None, CultureInfo.InvariantCulture, out long length) ? length : null;

    /// <summary>Every <c>x-ms-meta-</c> entry, names without the prefix.</summary>
    public IReadOnlyDictionary<string, string> Metadata
    {
        get
        {
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, string value) in _values)
            {
                if (name.StartsWith("x-ms-meta-", StringComparison.OrdinalIgnoreCase))
                {
                    metadata[name["x-ms-meta-".Length..]] = value;
                }
            }

            return metadata;
        }
    }
}

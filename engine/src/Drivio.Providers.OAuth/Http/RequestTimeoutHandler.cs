using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Http;

/// <summary>
/// Applies <see cref="ProviderTimeouts.Request"/> the way the contract defines it - the longest time a request
/// may stay without progress: while the request body is sent, until the response headers arrive, and between
/// two chunks of the response body - and turns transport failures into <see cref="StorageException"/>s.
/// </summary>
/// <remarks>
/// <para>The handler sits directly above the transport. The limit starts with the request; every chunk of the
/// request body that the transport accepts restarts it (large writes are passed on in pieces of at most
/// 64 KiB, so that one big buffer on a slow link counts as many steps of progress), and so does the end of the
/// body, from which the limit measures the wait for the answer. A large upload over a slow link is therefore
/// never cut off while it moves, and a body that stops moving fails within the limit.</para>
/// <para>A time-out becomes <see cref="StorageErrorKind.Timeout"/>; connection, DNS and TLS failures are
/// classified by <see cref="StorageException.From"/> (<see cref="StorageErrorKind.Offline"/>,
/// <see cref="StorageErrorKind.UntrustedServer"/>); a proxy that wants credentials is
/// <see cref="StorageErrorKind.ProxyAuthenticationRequired"/>. The caller's own cancellation stays an
/// <see cref="OperationCanceledException"/>. Messages name the method and host only, never a path or a
/// query. The request keeps its own content object: the handlers above it still see what the caller sent
/// (whether it can be sent again, for example).</para>
/// </remarks>
public sealed class RequestTimeoutHandler : DelegatingHandler
{
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    /// <summary>Creates the handler.</summary>
    /// <param name="timeout">The longest time without progress; <see cref="Timeout.InfiniteTimeSpan"/> for none.</param>
    /// <param name="clock">The clock the time limits run on.</param>
    /// <param name="logger">The logger; <c>null</c> for none.</param>
    public RequestTimeoutHandler(TimeSpan timeout, TimeProvider? clock = null, ILogger? logger = null)
    {
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The time-out must be positive or infinite.");
        }

        _timeout = timeout;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>"METHOD host" for messages: no path, no query.</summary>
    internal static string Describe(HttpRequestMessage request) =>
        request.RequestUri is { IsAbsoluteUri: true } uri
            ? string.Create(CultureInfo.InvariantCulture, $"{request.Method.Method} {uri.Host}")
            : request.Method.Method;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string operation = Describe(request);
        bool limited = _timeout != Timeout.InfiniteTimeSpan;
        using var watch = limited ? new ProgressWatch(_timeout, _clock) : null;
        using var linked = watch is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watch.Token);

        HttpContent? content = request.Content;
        ProgressContent? tracked = watch is not null && content is not null ? new ProgressContent(content, watch) : null;
        if (tracked is not null)
        {
            request.Content = tracked;
        }

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, linked?.Token ?? cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Our own limit, or the transport's connect limit (reported as a cancellation it raised itself).
            Log.RequestTimedOut(_logger, operation, limited ? _timeout.TotalSeconds : -1);
            throw StorageException.Timeout(operation, exception);
        }
        catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw MapTransportFailure(exception, operation);
        }
        finally
        {
            // A body the transport still writes after an early answer no longer moves the limit of a finished request.
            watch?.Stop();
            if (tracked is not null)
            {
                request.Content = content;
                tracked.Dispose();
            }
        }

        if (limited)
        {
            response.Content = new IdleTimeoutContent(response.Content, _timeout, _clock, operation);
        }

        return response;
    }

    /// <summary>Classifies a failure of the transport.</summary>
    internal static StorageException MapTransportFailure(HttpRequestException exception, string operation)
    {
        if (exception.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation} failed: the proxy asks for credentials.", exception)
            {
                ProviderCode = "407",
            };
        }

        return StorageException.From(exception, operation);
    }

    /// <summary>The time limit of one request that progress restarts.</summary>
    private sealed class ProgressWatch : IDisposable
    {
        private readonly CancellationTokenSource _limit;
        private readonly TimeSpan _timeout;
        private readonly Lock _gate = new();
        private bool _stopped;

        public ProgressWatch(TimeSpan timeout, TimeProvider clock)
        {
            _timeout = timeout;
            _limit = new CancellationTokenSource(timeout, clock);
        }

        /// <summary>Cancelled when the limit passes without progress.</summary>
        public CancellationToken Token => _limit.Token;

        /// <summary>Progress: the limit starts again.</summary>
        public void Touch()
        {
            lock (_gate)
            {
                if (!_stopped && !_limit.IsCancellationRequested)
                {
                    _limit.CancelAfter(_timeout);
                }
            }
        }

        /// <summary>The request is over: later progress no longer counts.</summary>
        public void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
            }
        }

        public void Dispose()
        {
            Stop();
            _limit.Dispose();
        }
    }

    /// <summary>
    /// The request content as the transport sees it: the caller's content, written through a stream that
    /// reports every chunk that leaves. Never disposes the caller's content.
    /// </summary>
    private sealed class ProgressContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly ProgressWatch _watch;

        public ProgressContent(HttpContent inner, ProgressWatch watch)
        {
            _inner = inner;
            _watch = watch;
            foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            // The connection is up and the body starts.
            _watch.Touch();
            var observed = new ProgressStream(stream, _watch);
            await _inner.CopyToAsync(observed, context, cancellationToken).ConfigureAwait(false);

            // The body is out; from here the limit measures the wait for the answer.
            _watch.Touch();
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => _inner.ReadAsStreamAsync();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            _inner.ReadAsStreamAsync(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is { } known)
            {
                length = known;
                return true;
            }

            length = 0;
            return false;
        }
    }

    /// <summary>
    /// A write-only view of the transport's request stream that restarts the limit after every chunk written.
    /// Does not own the transport's stream (disposing it leaves that stream open).
    /// </summary>
    private sealed class ProgressStream : Stream
    {
        private const int ChunkSize = 64 * 1024;

        private readonly Stream _inner;
        private readonly ProgressWatch _watch;

        public ProgressStream(Stream inner, ProgressWatch watch)
        {
            _inner = inner;
            _watch = watch;
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (!buffer.IsEmpty)
            {
                int count = Math.Min(buffer.Length, ChunkSize);
                await _inner.WriteAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
                _watch.Touch();
                buffer = buffer[count..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                int count = Math.Min(buffer.Length, ChunkSize);
                _inner.Write(buffer[..count]);
                _watch.Touch();
                buffer = buffer[count..];
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void WriteByte(byte value)
        {
            _inner.WriteByte(value);
            _watch.Touch();
        }

        public override void Flush()
        {
            _inner.Flush();
            _watch.Touch();
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            _watch.Touch();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>The response content with a time limit on every read of its body.</summary>
    private sealed class IdleTimeoutContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly TimeSpan _timeout;
        private readonly TimeProvider _clock;
        private readonly string _operation;

        public IdleTimeoutContent(HttpContent inner, TimeSpan timeout, TimeProvider clock, string operation)
        {
            _inner = inner;
            _timeout = timeout;
            _clock = clock;
            _operation = operation;
            foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Stream source = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            Stream inner = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new IdleTimeoutStream(inner, _timeout, _clock, _operation);
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is { } known)
            {
                length = known;
                return true;
            }

            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A read-only stream that fails a read that makes no progress within the time limit.</summary>
    private sealed class IdleTimeoutStream : Stream
    {
        private readonly Stream _inner;
        private readonly TimeSpan _timeout;
        private readonly TimeProvider _clock;
        private readonly string _operation;

        public IdleTimeoutStream(Stream inner, TimeSpan timeout, TimeProvider clock, string operation)
        {
            _inner = inner;
            _timeout = timeout;
            _clock = clock;
            _operation = operation;
        }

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
            using var timeout = new CancellationTokenSource(_timeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                return await _inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw StorageException.Timeout(_operation + " (response body)", exception);
            }
            catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw MapTransportFailure(exception, _operation);
            }
            catch (IOException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw StorageException.From(exception, _operation);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Parses <c>Retry-After</c>: seconds, or a date measured against the response's own <c>Date</c> so that a skewed local clock does not distort it.</summary>
    internal static TimeSpan? GetRetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header.Date is { } date)
        {
            DateTimeOffset reference = response.Headers.Date ?? clock.GetUtcNow();
            TimeSpan wait = date - reference;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }
}

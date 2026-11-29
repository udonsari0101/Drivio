using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Loopback;

/// <summary>
/// The local HTTP listener that receives the browser's redirect of a sign-in (RFC 8252 section 7.3): bound to
/// the loopback address only, on a free or a fixed port, answering exactly one redirect with the landing page.
/// </summary>
/// <remarks>
/// <para>Connections are served concurrently, so that a browser's speculative connections that never send a
/// request cannot hold up the real redirect; each connection has a time limit, the request head is limited to
/// 16 KiB and at most 16 connections are open at once. Requests for other paths (an icon) get 404, other
/// methods 405.</para>
/// <para>The listening sockets use exclusive address use, so that no other program can bind the same port while
/// the sign-in waits. After answering, the listener waits briefly for the browser to close the connection
/// first, so that the port can be bound again at once; a connection that stays open is reset.
/// <see cref="DisposeAsync"/> stops listening and closes every connection.</para>
/// </remarks>
internal sealed class LoopbackRedirectListener : IAsyncDisposable
{
    private const int MaxHeadBytes = 16 * 1024;
    private const int MaxConnections = 16;
    private const int MaxParameters = 64;
    private const int EphemeralBindAttempts = 8;
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);

    private readonly TcpListener[] _listeners;
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _connectionTimeout;
    private readonly ILogger _logger;
    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _connections = [];
    private Task[] _acceptLoops = [];
    private SignInPageOutcome? _firstOutcome;
    private int _active;
    private int _disposed;

    private LoopbackRedirectListener(TcpListener[] listeners, Uri redirectUri, string path, TimeSpan connectionTimeout, ILogger logger)
    {
        _listeners = listeners;
        RedirectUri = redirectUri;
        _path = path;
        _connectionTimeout = connectionTimeout;
        _logger = logger;
        Port = redirectUri.Port;
    }

    /// <summary>The redirect address: <c>http://</c>, the configured host, the bound port, the configured path.</summary>
    public Uri RedirectUri { get; }

    /// <summary>The bound port.</summary>
    public int Port { get; }

    /// <summary>Binds the listener.</summary>
    /// <param name="options">Host, port and path.</param>
    /// <param name="connectionTimeout">How long one connection may take to send its request.</param>
    /// <param name="logger">The logger.</param>
    /// <exception cref="ArgumentException">The host is not a loopback name or the path is malformed.</exception>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> with <see cref="OAuthErrors.PortInUseCode"/> when the
    /// fixed port is held by another program; <see cref="StorageErrorKind.Unknown"/> when no listener can be bound.
    /// </exception>
    public static LoopbackRedirectListener Start(LoopbackOptions options, TimeSpan connectionTimeout, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        (IPAddress[] addresses, string hostText) = ResolveHost(options.Host);
        string path = options.Path;
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.AsSpan().IndexOfAny("?# \t\r\n") >= 0)
        {
            throw new ArgumentException("The redirect path must start with '/' and contain no query, fragment or white space.", nameof(options));
        }

        TcpListener[] listeners = options.Port is { } port ? BindFixed(addresses, port) : BindEphemeral(addresses);
        int bound = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
        var redirect = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{hostText}:{bound}{path}"));
        Log.ListenerStarted(logger, bound);
        return new LoopbackRedirectListener(listeners, redirect, path, connectionTimeout, logger);
    }

    /// <summary>
    /// Serves connections until the first request for the redirect path arrives, answers it with the page for
    /// its outcome and returns its query parameters.
    /// </summary>
    /// <param name="classify">Decides from the parameters which landing page the browser gets.</param>
    /// <param name="render">Renders the landing page.</param>
    /// <param name="cancellationToken">Stops waiting (the listener keeps running until it is disposed).</param>
    /// <returns>The decoded query parameters of the redirect; the first value of a repeated name wins.</returns>
    public Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(
        Func<IReadOnlyDictionary<string, string>, SignInPageOutcome> classify,
        Func<SignInPageOutcome, string> render,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(classify);
        ArgumentNullException.ThrowIfNull(render);
        var result = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_acceptLoops.Length != 0)
            {
                throw new InvalidOperationException("The listener already waits for its callback.");
            }

            _acceptLoops = [.. _listeners.Select(listener => AcceptLoopAsync(listener, result, classify, render))];
        }

        return result.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Stops listening, closes every connection and waits for their handlers.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (TcpListener listener in _listeners)
        {
            listener.Stop();
        }

        Task[] pending;
        lock (_gate)
        {
            pending = [.. _acceptLoops, .. _connections];
        }

        // Every handler catches its own failures; this only waits for them to end (a closing connection ends within its grace period).
        await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private static (IPAddress[] Addresses, string HostText) ResolveHost(string host)
    {
        if (string.Equals(host, "127.0.0.1", StringComparison.Ordinal))
        {
            return ([IPAddress.Loopback], "127.0.0.1");
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            // A browser may resolve "localhost" to either loopback address; listen on both with one port.
            return (Socket.OSSupportsIPv6 ? [IPAddress.Loopback, IPAddress.IPv6Loopback] : [IPAddress.Loopback], "localhost");
        }

        if (host is "::1" or "[::1]")
        {
            return ([IPAddress.IPv6Loopback], "[::1]");
        }

        throw new ArgumentException("The redirect host must be 127.0.0.1, localhost or ::1; a sign-in never listens on a routable address.", nameof(host));
    }

    private static TcpListener[] BindFixed(IPAddress[] addresses, int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "The redirect port must be between 1 and 65535.");
        }

        var bound = new List<TcpListener>(addresses.Length);
        try
        {
            foreach (IPAddress address in addresses)
            {
                TcpListener? listener = TryBind(address, port, out SocketException? failure);
                if (listener is not null)
                {
                    bound.Add(listener);
                    continue;
                }

                if (address.AddressFamily == AddressFamily.InterNetworkV6 && bound.Count > 0 && !IsPortTaken(failure!))
                {
                    // IPv6 loopback is not usable on this machine; IPv4 alone serves the redirect.
                    continue;
                }

                throw IsPortTaken(failure!) ? PortInUse(port, failure!) : ListenerFailed(failure!);
            }

            return [.. bound];
        }
        catch
        {
            StopAll(bound);
            throw;
        }
    }

    private static TcpListener[] BindEphemeral(IPAddress[] addresses)
    {
        SocketException? last = null;
        for (int attempt = 0; attempt < EphemeralBindAttempts; attempt++)
        {
            TcpListener? first = TryBind(addresses[0], 0, out last);
            if (first is null)
            {
                throw ListenerFailed(last!);
            }

            var bound = new List<TcpListener> { first };
            int port = ((IPEndPoint)first.LocalEndpoint).Port;
            bool complete = true;
            for (int index = 1; index < addresses.Length; index++)
            {
                TcpListener? next = TryBind(addresses[index], port, out last);
                if (next is not null)
                {
                    bound.Add(next);
                }
                else if (IsPortTaken(last!))
                {
                    // The other loopback address has this port taken: try another port for both.
                    complete = false;
                    break;
                }
            }

            if (complete)
            {
                return [.. bound];
            }

            StopAll(bound);
        }

        throw ListenerFailed(last!);
    }

    private static TcpListener? TryBind(IPAddress address, int port, out SocketException? failure)
    {
        var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start(MaxConnections);
            failure = null;
            return listener;
        }
        catch (SocketException exception)
        {
            listener.Stop();
            failure = exception;
            return null;
        }
    }

    private static bool IsPortTaken(SocketException exception) =>
        exception.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied;

    private static StorageException PortInUse(int port, SocketException exception) =>
        new(StorageErrorKind.InvalidConfiguration, $"The loopback port {port} registered for the sign-in is used by another program.", exception)
        {
            SettingKey = ApplicationFieldKeys.RedirectPort,
            ProviderCode = OAuthErrors.PortInUseCode,
        };

    private static StorageException ListenerFailed(SocketException exception) =>
        new(StorageErrorKind.Unknown, "The loopback listener of the sign-in could not be started.", exception)
        {
            ProviderCode = exception.SocketErrorCode.ToString(),
        };

    private static void StopAll(List<TcpListener> listeners)
    {
        foreach (TcpListener listener in listeners)
        {
            listener.Stop();
        }
    }

    private async Task AcceptLoopAsync(
        TcpListener listener,
        TaskCompletionSource<IReadOnlyDictionary<string, string>> result,
        Func<IReadOnlyDictionary<string, string>, SignInPageOutcome> classify,
        Func<SignInPageOutcome, string> render)
    {
        CancellationToken stop = _stop.Token;
        while (!stop.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(stop).ConfigureAwait(false);
            }
            catch (Exception exception) when (stop.IsCancellationRequested
                && exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The listener is being disposed.
                return;
            }
            catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                // A client gave up before the connection was accepted; keep listening.
                Log.ListenerConnectionFailed(_logger, exception);
                continue;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                result.TrySetException(new StorageException(StorageErrorKind.Unknown, "The loopback listener of the sign-in failed.", exception));
                return;
            }

            if (Interlocked.Increment(ref _active) > MaxConnections)
            {
                Interlocked.Decrement(ref _active);
                Log.ListenerConnectionRejected(_logger);
                Close(socket, graceful: false);
                continue;
            }

            Task handler = HandleConnectionAsync(socket, result, classify, render, stop);
            lock (_gate)
            {
                _connections.Add(handler);
            }

            _ = handler.ContinueWith(
                (task, state) =>
                {
                    var self = (LoopbackRedirectListener)state!;
                    lock (self._gate)
                    {
                        self._connections.Remove(task);
                    }
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleConnectionAsync(
        Socket socket,
        TaskCompletionSource<IReadOnlyDictionary<string, string>> result,
        Func<IReadOnlyDictionary<string, string>, SignInPageOutcome> classify,
        Func<SignInPageOutcome, string> render,
        CancellationToken stop)
    {
        bool graceful = false;
        try
        {
            socket.NoDelay = true;
            using var timeout = new CancellationTokenSource(_connectionTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token);
            var stream = new NetworkStream(socket, ownsSocket: false);
            await using (stream.ConfigureAwait(false))
            {
                (string? method, string? target) = await ReadRequestLineAsync(stream, linked.Token).ConfigureAwait(false);
                if (method is null || target is null || !TrySplitTarget(target, out string path, out string query))
                {
                    Log.ListenerRequestIgnored(_logger, 400);
                    await WriteResponseAsync(stream, 400, "Bad Request", null, linked.Token).ConfigureAwait(false);
                }
                else if (!string.Equals(method, "GET", StringComparison.Ordinal))
                {
                    Log.ListenerRequestIgnored(_logger, 405);
                    await WriteResponseAsync(stream, 405, "Method Not Allowed", null, linked.Token).ConfigureAwait(false);
                }
                else if (!PathMatches(path))
                {
                    Log.ListenerRequestIgnored(_logger, 404);
                    await WriteResponseAsync(stream, 404, "Not Found", null, linked.Token).ConfigureAwait(false);
                }
                else
                {
                    IReadOnlyDictionary<string, string> parameters = ParseQuery(query);
                    SignInPageOutcome outcome;
                    bool first;
                    lock (_gate)
                    {
                        first = _firstOutcome is null;
                        _firstOutcome ??= classify(parameters);
                        outcome = _firstOutcome.Value;
                    }

                    try
                    {
                        await WriteResponseAsync(stream, 200, "OK", render(outcome), linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (first)
                        {
                            // The parameters count even when the browser went away before reading the page.
                            result.TrySetResult(parameters);
                        }
                    }
                }

                graceful = await WaitForClientCloseAsync(stream).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The listener is being disposed; the connection is reset below.
        }
        catch (OperationCanceledException exception)
        {
            // The connection sent no complete request within its time limit (a browser's speculative connection).
            Log.ListenerConnectionFailed(_logger, exception);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            Log.ListenerConnectionFailed(_logger, exception);
        }
        finally
        {
            Close(socket, graceful);
            Interlocked.Decrement(ref _active);
        }
    }

    private bool PathMatches(string path) =>
        string.Equals(path, _path, StringComparison.Ordinal)
        || string.Equals(Uri.UnescapeDataString(path), _path, StringComparison.Ordinal);

    private static async Task<(string? Method, string? Target)> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[MaxHeadBytes];
        int filled = 0;
        bool complete = false;
        while (filled < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            int searchFrom = Math.Max(0, filled - 3);
            filled += read;
            if (buffer.AsSpan(searchFrom, filled - searchFrom).IndexOf("\r\n\r\n"u8) >= 0)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            return (null, null);
        }

        int lineEnd = buffer.AsSpan(0, filled).IndexOf("\r\n"u8);
        string line = Encoding.ASCII.GetString(buffer, 0, lineEnd);
        string[] parts = line.Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return (null, null);
        }

        return (parts[0], parts[1]);
    }

    private static bool TrySplitTarget(string target, out string path, out string query)
    {
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(target, UriKind.Absolute, out Uri? absolute))
        {
            target = absolute.PathAndQuery;
        }

        if (target.Length == 0 || target[0] != '/')
        {
            path = query = string.Empty;
            return false;
        }

        int fragment = target.IndexOf('#', StringComparison.Ordinal);
        if (fragment >= 0)
        {
            target = target[..fragment];
        }

        int separator = target.IndexOf('?', StringComparison.Ordinal);
        path = separator < 0 ? target : target[..separator];
        query = separator < 0 ? string.Empty : target[(separator + 1)..];
        return true;
    }

    /// <summary>Decodes an <c>application/x-www-form-urlencoded</c> query; the first value of a repeated name wins.</summary>
    internal static IReadOnlyDictionary<string, string> ParseQuery(string query)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (parameters.Count >= MaxParameters)
            {
                break;
            }

            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            string name = Decode(equals < 0 ? pair : pair[..equals]);
            string value = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]);
            if (name.Length > 0)
            {
                parameters.TryAdd(name, value);
            }
        }

        return parameters.AsReadOnly();

        static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string reason, string? html, CancellationToken cancellationToken)
    {
        byte[] body = html is null ? [] : Encoding.UTF8.GetBytes(html);
        var head = new StringBuilder(512);
        head.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
        if (html is not null)
        {
            head.Append("Content-Type: text/html; charset=utf-8\r\n");
        }

        head.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Pragma: no-cache\r\n")
            .Append("Connection: close\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n")
            .Append("Referrer-Policy: no-referrer\r\n")
            .Append("Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'\r\n");
        if (status == 405)
        {
            head.Append("Allow: GET\r\n");
        }

        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits briefly for the browser to close the connection first, so that no closed connection holds the port.</summary>
    private static async Task<bool> WaitForClientCloseAsync(NetworkStream stream)
    {
        using var grace = new CancellationTokenSource(CloseGrace);
        byte[] discard = new byte[512];
        try
        {
            while (await stream.ReadAsync(discard, grace.Token).ConfigureAwait(false) != 0)
            {
            }

            return true;
        }
        catch (OperationCanceledException) when (grace.IsCancellationRequested)
        {
            // The browser keeps the connection open; it is reset instead.
            return false;
        }
    }

    private static void Close(Socket socket, bool graceful)
    {
        if (!graceful)
        {
            try
            {
                // An abortive close leaves no closed connection behind that would keep the port from being bound again.
                socket.LingerState = new LingerOption(true, 0);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                // The socket is already closed; nothing lingers.
            }
        }

        socket.Dispose();
    }
}

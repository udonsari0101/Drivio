using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Loopback;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The loopback listener of a browser sign-in: accepts the browser's redirect on 127.0.0.1 (or localhost),
/// answers it with the landing page in the user's language (<see cref="SignInLandingPage"/>, keys
/// <see cref="Drivio.Core.Engine.EngineStringKeys.SignInPage"/>) - "complete" for a redirect with a code and the
/// expected state, "did not complete" otherwise - and hands the query parameters back. Requests for other paths
/// are answered "not found" and ignored. Never listens on a routable address.
/// </summary>
internal sealed class LoopbackListener : IDisposable
{
    private const int MaxRequestBytes = 16 * 1024;

    private readonly TcpListener _listener;
    private readonly LoopbackOptions _options;
    private readonly ILogger _logger;
    private readonly Func<string, string?>? _text;
    private readonly string? _expectedState;
    private int _disposed;

    private LoopbackListener(TcpListener listener, LoopbackOptions options, Uri redirectUri, ILogger logger, Func<string, string?>? text, string? expectedState)
    {
        _listener = listener;
        _options = options;
        RedirectUri = redirectUri;
        _logger = logger;
        _text = text;
        _expectedState = expectedState;
    }

    /// <summary>The redirect address the listener is bound to.</summary>
    public Uri RedirectUri { get; }

    /// <summary>Starts listening.</summary>
    /// <param name="options">Host, port and path of the redirect.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="text">Looks the landing page's keys up in the user's language; <see langword="null"/> for English.</param>
    /// <param name="expectedState">The <c>state</c> the redirect must carry for the "complete" page; <see langword="null"/> when none is expected.</param>
    /// <exception cref="StorageException">The host is not a loopback name, or the fixed port is taken.</exception>
    public static LoopbackListener Start(LoopbackOptions options, ILogger logger, Func<string, string?>? text = null, string? expectedState = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        IPAddress address = options.Host switch
        {
            "localhost" => IPAddress.Loopback,
            _ when IPAddress.TryParse(options.Host, out IPAddress? parsed) && IPAddress.IsLoopback(parsed) => parsed,
            _ => throw StorageException.InvalidConfiguration(ApplicationFieldKeys.RedirectPort, "the redirect host must be a loopback address"),
        };

        var listener = new TcpListener(address, options.Port ?? 0);
        try
        {
            listener.Start(4);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                string.Create(CultureInfo.InvariantCulture, $"The sign-in port {options.Port} is already in use."),
                exception)
            {
                SettingKey = ApplicationFieldKeys.RedirectPort,
            };
        }

        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string path = string.IsNullOrEmpty(options.Path) ? "/" : options.Path.StartsWith('/') ? options.Path : "/" + options.Path;
        var redirect = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{options.Host}:{port}{path}"));
        return new LoopbackListener(listener, options with { Path = path }, redirect, logger, text, expectedState);
    }

    /// <summary>Waits for the redirect and returns its parameters.</summary>
    public async Task<AuthorizationCallback> WaitForCallbackAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            using TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                NetworkStream stream = client.GetStream();
                string? target = await ReadRequestTargetAsync(stream, requestTimeout.Token).ConfigureAwait(false);
                if (target is null)
                {
                    continue;
                }

                int queryStart = target.IndexOf('?', StringComparison.Ordinal);
                string path = queryStart < 0 ? target : target[..queryStart];
                if (!string.Equals(path, _options.Path, StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, "404 Not Found", "Not found.", requestTimeout.Token).ConfigureAwait(false);
                    continue;
                }

                Dictionary<string, string> parameters = ParseQuery(queryStart < 0 ? string.Empty : target[(queryStart + 1)..]);
                await WriteResponseAsync(stream, "200 OK", SignInLandingPage.Render(Classify(parameters), _text), requestTimeout.Token).ConfigureAwait(false);
                return new AuthorizationCallback(RedirectUri, parameters);
            }
            catch (Exception exception) when (exception is IOException or SocketException
                || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogDebug(exception, "A request on the sign-in listener failed; waiting for the next one.");
            }
        }
    }

    /// <summary>Which page the browser shows: "complete" only for a code with the expected state and no error.</summary>
    internal SignInPageOutcome Classify(IReadOnlyDictionary<string, string> parameters)
    {
        bool stateMatches = _expectedState is null
            || (parameters.TryGetValue("state", out string? state) && string.Equals(state, _expectedState, StringComparison.Ordinal));
        return stateMatches && !parameters.ContainsKey("error") && parameters.TryGetValue("code", out string? code) && code.Length > 0
            ? SignInPageOutcome.Success
            : SignInPageOutcome.Failure;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _listener.Stop();
            _listener.Dispose();
        }
    }

    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            string name = Decode(equals < 0 ? pair : pair[..equals]);
            string value = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]);
            if (name.Length > 0)
            {
                result[name] = value;
            }
        }

        return result;

        static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8) >= 0)
            {
                break;
            }
        }

        string head = Encoding.ASCII.GetString(buffer, 0, total);
        int lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
        string requestLine = lineEnd < 0 ? head : head[..lineEnd];
        string[] parts = requestLine.Split(' ');
        return parts.Length >= 2 && parts[0] is "GET" ? parts[1] : null;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string body, CancellationToken cancellationToken)
    {
        byte[] content = Encoding.UTF8.GetBytes(body);
        string header = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {content.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

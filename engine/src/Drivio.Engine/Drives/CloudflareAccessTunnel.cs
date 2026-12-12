using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>A private SOCKS5 endpoint which forwards only the selected SFTP host to cloudflared's SSH transport.</summary>
internal sealed class CloudflareAccessTunnel : IDriveTunnelLease
{
    private const string ProxyUser = "drivio";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Task, byte> _sessions = new();
    private readonly SemaphoreSlim _sessionLimit = new(32, 32);
    private readonly string _executable;
    private readonly string _host;
    private readonly int _port;
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly Task _accepting;
    private int _disposed;

    public CloudflareAccessTunnel(string executable, string host, int port)
    {
        _executable = executable;
        _host = host;
        _port = port;
        _listener.Start();
        Proxy = new ProviderProxy
        {
            Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            UserName = ProxyUser, Password = _password,
        };
        _accepting = AcceptAsync(_stopping.Token);
    }

    public ProviderProxy Proxy { get; }
    public bool IsRunning => !_accepting.IsCompleted && Volatile.Read(ref _disposed) == 0;

    /// <summary>Prepares the cached Access session using Cloudflare's interactive browser sign-in.</summary>
    public static async Task SignInAsync(string executable, string host, CancellationToken cancellationToken)
        => await RunSignInAsync(executable, "https://" + host, captureToken: false, cancellationToken).ConfigureAwait(false);

    public static async Task<string> GetWebTokenAsync(string executable, Uri application, CancellationToken cancellationToken)
        => (await RunSignInAsync(executable, application.AbsoluteUri, captureToken: true, cancellationToken).ConfigureAwait(false)).Trim();

    private static async Task<string> RunSignInAsync(string executable, string application, bool captureToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var signIn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        signIn.CancelAfter(TimeSpan.FromMinutes(5));
        using Process child = Start(executable, "access", "login", captureToken ? "--no-verbose" : "--quiet", application);
        Task<string> output = ReadSignInOutputAsync(child, captureToken, signIn.Token);
        Task errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, signIn.Token);
        try
        {
            await child.WaitForExitAsync(signIn.Token).ConfigureAwait(false);
            if (child.ExitCode != 0)
            {
                throw StorageException.InteractionRequired("Cloudflare Access sign-in for the published application");
            }
            // A browser launched by the helper can inherit a pipe. Once the helper
            // itself has exited, only buffered output should remain to be read.
            return await output.WaitAsync(TimeSpan.FromSeconds(2), signIn.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw StorageException.Timeout("reading the Cloudflare Access sign-in result");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout("Cloudflare Access sign-in");
        }
        finally
        {
            Stop(child);
            await IgnorePipeEndAsync(output, errors).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadSignInOutputAsync(Process child, bool captureToken, CancellationToken cancellationToken)
    {
        if (!captureToken)
        {
            await child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            return string.Empty;
        }

        char[] buffer = new char[16 * 1024 + 1];
        int read = await child.StandardOutput.ReadBlockAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (read == buffer.Length)
        {
            await child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            return string.Empty;
        }
        return new string(buffer, 0, read);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _accepting.ConfigureAwait(false);
        await Task.WhenAll(_sessions.Keys).ConfigureAwait(false);
        _stopping.Dispose();
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                if (!_sessionLimit.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                Task session = RunSessionAsync(client, cancellationToken);
                _sessions.TryAdd(session, 0);
                _ = session.ContinueWith(completed =>
                {
                    _sessions.TryRemove(completed, out _);
                    _sessionLimit.Release();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunSessionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                NetworkStream socket = client.GetStream();
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                if (!await AuthenticateAsync(socket, handshake.Token).ConfigureAwait(false))
                {
                    return;
                }

                using Process child = Start(_executable, "access", "ssh", "--hostname", _host);
                using var relay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, relay.Token);
                Task send = Task.CompletedTask;
                Task receive = Task.CompletedTask;
                try
                {
                    await socket.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, handshake.Token).ConfigureAwait(false);
                    Stream input = child.StandardInput.BaseStream;
                    send = socket.CopyToAsync(input, relay.Token);
                    receive = child.StandardOutput.BaseStream.CopyToAsync(socket, relay.Token);
                    if (await Task.WhenAny(send, receive).ConfigureAwait(false) == send
                        && send.IsCompletedSuccessfully && !receive.IsCompleted && !relay.IsCancellationRequested)
                    {
                        // EOF from the local client closes only the upload direction. Let the helper
                        // deliver its last reply, without holding a session open indefinitely.
                        input.Close();
                        try { await receive.WaitAsync(TimeSpan.FromSeconds(3), relay.Token).ConfigureAwait(false); }
                        catch (TimeoutException) { }
                    }
                }
                finally
                {
                    await relay.CancelAsync().ConfigureAwait(false);
                    Stop(child);
                    await IgnorePipeEndAsync(errors, send, receive).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or StorageException)
            {
                // Reject the SOCKS connection or let SSH observe the closed stream. Process output can contain login URLs.
            }
        }
    }

    private async Task<bool> AuthenticateAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] greeting = await ReadAsync(stream, 2, cancellationToken).ConfigureAwait(false);
        byte[] methods = await ReadAsync(stream, greeting[1], cancellationToken).ConfigureAwait(false);
        bool canAuthenticate = greeting[0] == 5 && methods.Contains((byte)2);
        await stream.WriteAsync(new byte[] { 5, canAuthenticate ? (byte)2 : (byte)255 }, cancellationToken).ConfigureAwait(false);
        if (!canAuthenticate)
        {
            return false;
        }

        byte[] login = await ReadAsync(stream, 2, cancellationToken).ConfigureAwait(false);
        byte[] user = await ReadAsync(stream, login[1], cancellationToken).ConfigureAwait(false);
        byte[] length = await ReadAsync(stream, 1, cancellationToken).ConfigureAwait(false);
        byte[] password = await ReadAsync(stream, length[0], cancellationToken).ConfigureAwait(false);
        bool authenticated = login[0] == 1 && Encoding.ASCII.GetString(user) == ProxyUser
            && CryptographicOperations.FixedTimeEquals(password, Encoding.ASCII.GetBytes(_password));
        CryptographicOperations.ZeroMemory(password);
        await stream.WriteAsync(new byte[] { 1, authenticated ? (byte)0 : (byte)1 }, cancellationToken).ConfigureAwait(false);
        if (!authenticated)
        {
            return false;
        }

        byte[] request = await ReadAsync(stream, 4, cancellationToken).ConfigureAwait(false);
        bool supported = request is [5, 1, 0, 3];
        if (supported)
        {
            length = await ReadAsync(stream, 1, cancellationToken).ConfigureAwait(false);
            byte[] host = await ReadAsync(stream, length[0], cancellationToken).ConfigureAwait(false);
            byte[] port = await ReadAsync(stream, 2, cancellationToken).ConfigureAwait(false);
            supported = string.Equals(Encoding.ASCII.GetString(host), _host, StringComparison.OrdinalIgnoreCase)
                && BinaryPrimitives.ReadUInt16BigEndian(port) == _port;
        }
        if (!supported)
        {
            await stream.WriteAsync(new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }, cancellationToken).ConfigureAwait(false);
        }

        return supported;
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        byte[] result = new byte[length];
        await stream.ReadExactlyAsync(result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static Process Start(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // Access uses the logged-in user's session and the selected published application.
        start.Environment.Remove("TUNNEL_SERVICE_URL");
        start.Environment.Remove("TUNNEL_SERVICE_DESTINATION");
        start.Environment.Remove("TUNNEL_SERVICE_TOKEN_ID");
        start.Environment.Remove("TUNNEL_SERVICE_TOKEN_SECRET");
        try
        {
            return Process.Start(start) ?? throw StorageException.Offline("The Cloudflare Access client did not start.");
        }
        catch (Win32Exception)
        {
            throw StorageException.Offline("The Cloudflare Access client could not start.");
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
        }
    }

    private static async Task IgnorePipeEndAsync(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException
            or TimeoutException or ObjectDisposedException) { }
    }
}

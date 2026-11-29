using System.Buffers;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.App.Interop;
using Drivio.Core.Hosting;
using Drivio.Ipc;

namespace Drivio.App.Hosting;

/// <summary>Creates <see cref="WindowsSingleInstance"/> objects.</summary>
/// <param name="loggerFactory">Logging; <see langword="null"/> for none.</param>
internal sealed class WindowsSingleInstanceProvider(ILoggerFactory? loggerFactory = null) : ISingleInstanceProvider
{
    /// <inheritdoc />
    public ISingleInstance Acquire(SingleInstanceScope scope) =>
        new WindowsSingleInstance(scope, (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<WindowsSingleInstance>());
}

/// <summary>
/// The single-instance contract over the operating system: a named kernel object decides who is the primary
/// process of a scope, and the activation pipe (current user only) carries the request of a later launch to
/// the primary, framed like every pipe message of the product (4-byte little-endian length, UTF-8 JSON).
/// </summary>
/// <remarks>
/// The primary holds the kernel object without owning it, so that no thread affinity is involved; the object
/// exists exactly as long as a handle to it is open, which is as long as the primary lives. The primary starts
/// listening on the activation pipe when the first handler subscribes to <see cref="Activated"/>, so that no
/// request is answered before somebody can carry it out.
/// </remarks>
internal sealed class WindowsSingleInstance : ISingleInstance
{
    private const int MaxActivationFrameBytes = 64 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly Mutex _object;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly System.Threading.Lock _gate = new();
    private EventHandler<ActivationEventArgs>? _activated;
    private Task? _listener;
    private bool _disposed;

    /// <summary>Acquires the scope's object or finds that another process holds it.</summary>
    /// <param name="scope">The scope.</param>
    /// <param name="logger">Logging.</param>
    public WindowsSingleInstance(SingleInstanceScope scope, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(logger);
        Scope = scope;
        _logger = logger;
        _object = new Mutex(initiallyOwned: false, scope.ObjectName, out bool createdNew);
        IsPrimary = createdNew;
    }

    /// <inheritdoc />
    public SingleInstanceScope Scope { get; }

    /// <inheritdoc />
    public bool IsPrimary { get; }

    /// <inheritdoc />
    public event EventHandler<ActivationEventArgs>? Activated
    {
        add
        {
            lock (_gate)
            {
                _activated += value;
                if (IsPrimary && !_disposed && _listener is null)
                {
                    _listener = Task.Run(() => ListenAsync(_stopping.Token));
                }
            }
        }

        remove
        {
            lock (_gate)
            {
                _activated -= value;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<ActivationResponse?> ForwardAsync(ActivationRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IsPrimary)
        {
            throw new InvalidOperationException("The primary instance does not forward to itself.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await using var client = new NamedPipeClientStream(
                ".", Scope.ActivationPipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);

            // The launch the user just started owns the right to take the foreground; hand it to the primary,
            // otherwise Windows only flashes its taskbar button instead of activating its window.
            if (NativeMethods.GetNamedPipeServerProcessId(client.SafePipeHandle, out uint serverProcessId))
            {
                NativeMethods.AllowSetForegroundWindow(serverProcessId);
            }

            byte[] body = JsonSerializer.SerializeToUtf8Bytes(request, IpcJsonContext.Default.ActivationRequest);
            await WriteFrameAsync(client, body, deadline.Token).ConfigureAwait(false);
            byte[]? answer = await ReadFrameAsync(client, deadline.Token).ConfigureAwait(false);
            return answer is null ? null : JsonSerializer.Deserialize(answer, IpcJsonContext.Default.ActivationResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The running instance did not answer within {Timeout}.", timeout);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or TimeoutException)
        {
            _logger.LogWarning(exception, "The request could not be handed to the running instance.");
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Task? listener;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            listener = _listener;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        if (listener is not null)
        {
            try
            {
                await listener.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("The activation listener did not stop in time.");
            }
        }

        _object.Dispose();
        _stopping.Dispose();
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    Scope.ActivationPipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                await ServeAsync(server, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
            {
                // A launch that died half-way, garbage on the pipe, or a read that timed out: serve the next one.
                _logger.LogWarning(exception, "An activation request could not be read.");
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readLimit.CancelAfter(ReadTimeout);
        byte[]? body = await ReadFrameAsync(server, readLimit.Token).ConfigureAwait(false);
        if (body is null)
        {
            return;
        }

        ActivationResponse response;
        ActivationRequest? request = JsonSerializer.Deserialize(body, IpcJsonContext.Default.ActivationRequest);
        if (request is null)
        {
            return;
        }

        if (request.Version != new ActivationRequest().Version)
        {
            response = new ActivationResponse { Outcome = ActivationOutcome.VersionMismatch, ExitCode = ExitCodes.InstanceNotResponding };
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            response = new ActivationResponse { Outcome = ActivationOutcome.ShuttingDown, ExitCode = ExitCodes.InstanceNotResponding };
        }
        else
        {
            var args = new ActivationEventArgs(request);
            EventHandler<ActivationEventArgs>? handlers;
            lock (_gate)
            {
                handlers = _activated;
            }

            try
            {
                handlers?.Invoke(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "An activation handler failed.");
                args.Response = new ActivationResponse { Outcome = ActivationOutcome.Refused, ExitCode = ExitCodes.CommandFailed };
            }

            response = args.Response ?? new ActivationResponse { Outcome = ActivationOutcome.Accepted, ExitCode = ExitCodes.Success };
        }

        byte[] answer = JsonSerializer.SerializeToUtf8Bytes(response, IpcJsonContext.Default.ActivationResponse);
        await WriteFrameAsync(server, answer, cancellationToken).ConfigureAwait(false);
        server.WaitForPipeDrain();
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] body, CancellationToken cancellationToken)
    {
        byte[] header = new byte[IpcProtocol.FrameHeaderLength];
        IpcFrame.WriteHeader(header, body.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[IpcProtocol.FrameHeaderLength];
        if (!await ReadExactlyOrEndAsync(stream, header, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (IpcFrame.ReadHeader(header, MaxActivationFrameBytes, out int length) != IpcFrameStatus.Ok)
        {
            throw new IOException("The activation frame has an invalid length.");
        }

        byte[] body = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!await ReadExactlyOrEndAsync(stream, body.AsMemory(0, length), cancellationToken).ConfigureAwait(false))
            {
                throw new IOException("The activation frame ended early.");
            }

            return body.AsSpan(0, length).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(body);
        }
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return read == 0 ? false : throw new IOException("The pipe closed in the middle of a frame.");
            }

            read += count;
        }

        return true;
    }
}

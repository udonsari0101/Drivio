using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Drivio.Core.Engine;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.ShellExtension.Interop;

namespace Drivio.ShellExtension.Shell;

/// <summary>Why a call on a drive's pipe produced no answer.</summary>
internal enum ShellCallFailure
{
    /// <summary>It produced one.</summary>
    None = 0,

    /// <summary>The pipe does not exist or did not accept the connection in time: not (or no longer) a drive of the product.</summary>
    Unreachable = 1,

    /// <summary>The engine did not answer in time.</summary>
    TimedOut = 2,

    /// <summary>The connection broke.</summary>
    Broken = 3,

    /// <summary>The engine answered with an envelope error (<see cref="ShellCallResult{T}.Error"/>).</summary>
    Refused = 4,

    /// <summary>The user cancelled.</summary>
    Cancelled = 5,
}

/// <summary>The outcome of a call on a drive's pipe.</summary>
/// <typeparam name="T">The response type.</typeparam>
/// <param name="Value">The response; <see langword="null"/> when there is none.</param>
/// <param name="Failure">Why there is none.</param>
/// <param name="Error">The envelope error, for <see cref="ShellCallFailure.Refused"/>.</param>
internal sealed record ShellCallResult<T>(T? Value, ShellCallFailure Failure, IpcError? Error = null)
    where T : class;

/// <summary>
/// The client side of a drive's shell pipe (EXP-003): the existence test without waiting, a connection with
/// the time limit of <see cref="IpcProtocol.ShellConnectTimeoutMilliseconds"/> that only accepts a pipe of the
/// current Windows user, one-shot calls with a reply time limit, and long-lived calls with progress events
/// and cancellation. Frames and envelopes as on every channel; JSON through <see cref="ShellJsonContext"/> only.
/// </summary>
internal sealed class ShellPipeClient : IDisposable
{
    /// <summary>How long a one-shot call (menu, state, capabilities) waits for its answer before the extension draws what it has: 1 second.</summary>
    public static readonly TimeSpan OneShotReplyTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long a call without progress (links, locks, check-out, refresh) waits at most: 2 minutes.</summary>
    public static readonly TimeSpan PlainCallTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How often a long-lived call looks whether the user cancelled: every 100 ms (EXP-008).</summary>
    public static readonly TimeSpan CancelPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly NamedPipeClientStream _pipe;
    private Task<IpcEnvelope?>? _pendingRead;
    private long _nextId;

    private ShellPipeClient(NamedPipeClientStream pipe) => _pipe = pipe;

    /// <summary>The identification every request carries.</summary>
    public static ShellCaller Caller { get; } = CreateCaller();

    /// <summary>Replaces how a pipe is opened (tests); <see langword="null"/> for the real pipe.</summary>
    internal static Func<string, NamedPipeClientStream?>? ConnectOverride { get; set; }

    /// <summary>The existence test that does not wait (EXP-002): a missing pipe fails at once, whatever the time limit.</summary>
    /// <param name="pipeName">The pipe name from the marker.</param>
    /// <returns>False when no pipe of that name exists.</returns>
    public static bool Exists(string pipeName)
    {
        if (!Drivio.Core.Hosting.InstanceNames.IsValidPipeName(pipeName))
        {
            return false;
        }

        if (ConnectOverride is not null)
        {
            return true;
        }

        return Win32.WaitNamedPipe(IpcProtocol.PipePathPrefix + pipeName, 1)
            || System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != Win32.ERROR_FILE_NOT_FOUND;
    }

    /// <summary>Opens a drive's pipe.</summary>
    /// <param name="pipeName">The pipe name from the marker.</param>
    /// <returns>The connection, or <see langword="null"/> when the pipe does not exist, does not accept in time, or belongs to another user than this one or the local system account.</returns>
    public static ShellPipeClient? Open(string pipeName)
    {
        if (!Drivio.Core.Hosting.InstanceNames.IsValidPipeName(pipeName))
        {
            return null;
        }

        if (ConnectOverride is { } connect)
        {
            return connect(pipeName) is { } stream ? new ShellPipeClient(stream) : null;
        }

        if (!Exists(pipeName))
        {
            return null;
        }

        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            pipe.Connect(IpcProtocol.ShellConnectTimeoutMilliseconds);
            if (!PipeOwner.IsTrustedServer(pipe.SafePipeHandle.DangerousGetHandle()))
            {
                pipe.Dispose();
                return null;
            }

            return new ShellPipeClient(pipe);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            pipe.Dispose();
            return null;
        }
    }

    /// <summary>Connects, sends one request, waits for its answer and closes.</summary>
    public static ShellCallResult<TResponse> Call<TBody, TResponse>(string pipeName, IpcMethod<ShellRequest<TBody>, TResponse> method, TBody body, TimeSpan timeout)
        where TResponse : class
    {
        using ShellPipeClient? client = Open(pipeName);
        if (client is null)
        {
            return new ShellCallResult<TResponse>(null, ShellCallFailure.Unreachable);
        }

        return client.Run(method, body, timeout, null, null);
    }

    /// <summary>Connects and runs one long-lived request with progress until its answer or the user's cancellation.</summary>
    /// <param name="pipeName">The pipe.</param>
    /// <param name="method">The method.</param>
    /// <param name="body">The body.</param>
    /// <param name="progress">Receives the progress events; called on the calling thread.</param>
    /// <param name="cancelRequested">Asked every <see cref="CancelPollInterval"/>; true sends the cancellation (once) and keeps waiting for the answer.</param>
    /// <returns>The answer.</returns>
    public static ShellCallResult<TResponse> CallWithProgress<TBody, TResponse>(
        string pipeName,
        IpcMethod<ShellRequest<TBody>, TResponse> method,
        TBody body,
        Action<ItemOperationProgress>? progress,
        Func<bool>? cancelRequested)
        where TResponse : class
    {
        using ShellPipeClient? client = Open(pipeName);
        if (client is null)
        {
            return new ShellCallResult<TResponse>(null, ShellCallFailure.Unreachable);
        }

        return client.Run(method, body, Timeout.InfiniteTimeSpan, progress, cancelRequested);
    }

    /// <summary>Sends one request on this connection and waits for its answer.</summary>
    public ShellCallResult<TResponse> Run<TBody, TResponse>(
        IpcMethod<ShellRequest<TBody>, TResponse> method,
        TBody body,
        TimeSpan timeout,
        Action<ItemOperationProgress>? progress,
        Func<bool>? cancelRequested)
        where TResponse : class
    {
        long id = Interlocked.Increment(ref _nextId);
        JsonElement payload = JsonSerializer.SerializeToElement(new ShellRequest<TBody>(Caller, body), TypeInfo<ShellRequest<TBody>>());
        try
        {
            Send(IpcEnvelope.Request(id, method.Name, payload));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return new ShellCallResult<TResponse>(null, ShellCallFailure.Broken);
        }

        DateTime deadline = timeout == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : DateTime.UtcNow + timeout;
        bool cancelSent = false;
        while (true)
        {
            TimeSpan wait = CancelPollInterval;
            if (deadline != DateTime.MaxValue)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero)
                {
                    TrySend(IpcEnvelope.Cancel(id));
                    return new ShellCallResult<TResponse>(null, ShellCallFailure.TimedOut);
                }

                wait = cancelRequested is null ? left : (left < wait ? left : wait);
            }

            if (!TryReceive(wait, out IpcEnvelope? envelope, out bool broken))
            {
                if (broken)
                {
                    return new ShellCallResult<TResponse>(null, cancelSent ? ShellCallFailure.Cancelled : ShellCallFailure.Broken);
                }

                if (!cancelSent && cancelRequested?.Invoke() == true)
                {
                    cancelSent = true;
                    TrySend(IpcEnvelope.Cancel(id));
                }

                continue;
            }

            if (envelope!.Id != id)
            {
                continue;
            }

            if (envelope.Kind == IpcMessageKind.Event)
            {
                if (progress is not null && envelope.Payload is { } eventPayload && string.Equals(envelope.Method, ShellEvents.Progress.Name, StringComparison.Ordinal))
                {
                    ItemOperationProgress? report = Deserialize(eventPayload, ShellJsonContext.Default.ItemOperationProgress);
                    if (report is not null)
                    {
                        progress(report);
                    }
                }

                if (!cancelSent && cancelRequested?.Invoke() == true)
                {
                    cancelSent = true;
                    TrySend(IpcEnvelope.Cancel(id));
                }

                continue;
            }

            if (envelope.Kind != IpcMessageKind.Response)
            {
                continue;
            }

            if (envelope.Error is { } error)
            {
                return new ShellCallResult<TResponse>(null, error.Code == IpcErrorCode.Cancelled ? ShellCallFailure.Cancelled : ShellCallFailure.Refused, error);
            }

            TResponse? value = envelope.Payload is { } responsePayload ? Deserialize(responsePayload, TypeInfo<TResponse>()) : null;
            return value is null
                ? new ShellCallResult<TResponse>(null, ShellCallFailure.Broken)
                : new ShellCallResult<TResponse>(value, ShellCallFailure.None);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _pipe.Dispose();

    /// <summary>Writes an envelope as one frame.</summary>
    /// <param name="envelope">The envelope.</param>
    public void Send(IpcEnvelope envelope)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(envelope, ShellJsonContext.Default.IpcEnvelope);
        if (body.Length > IpcProtocol.MaxShellFrameBytes)
        {
            throw new IOException("The request is larger than a frame of the shell channel.");
        }

        byte[] frame = new byte[IpcProtocol.FrameHeaderLength + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsSpan(IpcProtocol.FrameHeaderLength));
        _pipe.Write(frame);
        _pipe.Flush();
    }

    /// <summary>Waits for the next envelope.</summary>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="envelope">The envelope when the result is true.</param>
    /// <param name="broken">True when the connection ended (the result is then false).</param>
    /// <returns>True when an envelope arrived.</returns>
    public bool TryReceive(TimeSpan timeout, out IpcEnvelope? envelope, out bool broken)
    {
        envelope = null;
        broken = false;
        _pendingRead ??= ReadEnvelopeAsync();
        try
        {
            if (!_pendingRead.Wait(timeout))
            {
                return false;
            }
        }
        catch (AggregateException)
        {
            _pendingRead = null;
            broken = true;
            return false;
        }

        envelope = _pendingRead.Result;
        _pendingRead = null;
        if (envelope is null)
        {
            broken = true;
            return false;
        }

        return true;
    }

    private void TrySend(IpcEnvelope envelope)
    {
        try
        {
            Send(envelope);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection is gone; the reader sees it.
        }
    }

    private async Task<IpcEnvelope?> ReadEnvelopeAsync()
    {
        byte[] header = new byte[IpcProtocol.FrameHeaderLength];
        int read = await _pipe.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false).ConfigureAwait(false);
        if (read < header.Length)
        {
            return null;
        }

        if (IpcFrame.ReadHeader(header, IpcProtocol.MaxShellFrameBytes, out int length) != IpcFrameStatus.Ok)
        {
            return null;
        }

        byte[] body = new byte[length];
        await _pipe.ReadExactlyAsync(body).ConfigureAwait(false);
        IpcEnvelope? envelope = Deserialize(body, ShellJsonContext.Default.IpcEnvelope);
        return envelope is not null && envelope.Validate() == IpcEnvelopeProblem.None ? envelope : null;
    }

    private static T? Deserialize<T>(JsonElement element, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            return element.Deserialize(typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static T? Deserialize<T>(byte[] body, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(body, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonTypeInfo<T> TypeInfo<T>() =>
        (JsonTypeInfo<T>)(ShellJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new NotSupportedException("The type is not part of the shell channel's contract."));

    private static ShellCaller CreateCaller()
    {
        uint process = (uint)Environment.ProcessId;
        int session = Win32.ProcessIdToSessionId(process, out uint value) ? (int)value : 0;
        return new ShellCaller(IpcProtocol.Version, (int)process, session, Texts.Language);
    }
}

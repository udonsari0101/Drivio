using System.Runtime.Versioning;
using System.Text.Json;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;

namespace Drivio.Ipc.Server;

/// <summary>What a handler of the dispatch table gets besides its request.</summary>
[SupportedOSPlatform("windows")]
internal sealed class RequestContext
{
    private List<Action>? _afterResponse;
    private List<IClosableProgress>? _progress;

    public RequestContext(EngineServer server, ServerConnection connection, long requestId, IpcMethod method)
    {
        Server = server;
        Connection = connection;
        RequestId = requestId;
        Method = method;
    }

    /// <summary>The server.</summary>
    public EngineServer Server { get; }

    /// <summary>The engine behind the server.</summary>
    public IDrivioEngine Engine => Server.Engine;

    /// <summary>The connection the request arrived on.</summary>
    public ServerConnection Connection { get; }

    /// <summary>The request's id.</summary>
    public long RequestId { get; }

    /// <summary>The method.</summary>
    public IpcMethod Method { get; }

    /// <summary>
    /// A progress sink that sends each report as the method's progress event with the request's id, at once
    /// and in order, until the response is sent; reports after that are dropped.
    /// </summary>
    /// <typeparam name="T">The payload type of the progress event.</typeparam>
    /// <param name="definition">The progress event.</param>
    /// <returns>The sink.</returns>
    public IProgress<T> Progress<T>(IpcEvent<T> definition)
    {
        var progress = new RequestProgress<T>(Connection, definition, RequestId);
        (_progress ??= []).Add(progress);
        return progress;
    }

    /// <summary>Registers an action that runs right after the response has been queued.</summary>
    /// <param name="action">The action.</param>
    public void AfterResponse(Action action) => (_afterResponse ??= []).Add(action);

    /// <summary>Stops the progress sinks (called before the response is queued).</summary>
    public void CloseProgress()
    {
        if (_progress is null)
        {
            return;
        }

        foreach (IClosableProgress progress in _progress)
        {
            progress.Close();
        }
    }

    /// <summary>Runs the actions registered with <see cref="AfterResponse"/>.</summary>
    public void RunAfterResponse()
    {
        if (_afterResponse is null)
        {
            return;
        }

        foreach (Action action in _afterResponse)
        {
            action();
        }
    }

    private interface IClosableProgress
    {
        void Close();
    }

    private sealed class RequestProgress<T>(ServerConnection connection, IpcEvent<T> definition, long requestId)
        : IProgress<T>, IClosableProgress
    {
        private readonly object _gate = new();
        private bool _closed;

        public void Report(T value)
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                connection.SendEvent(IpcSerializer.CreateEvent(definition, value, requestId), Transport.OutboundKind.Essential, null);
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _closed = true;
            }
        }
    }
}

/// <summary>One entry of the dispatch table.</summary>
[SupportedOSPlatform("windows")]
internal abstract class MethodHandler
{
    /// <summary>The method served.</summary>
    public abstract IpcMethod Method { get; }

    /// <summary>Runs the method for one request.</summary>
    /// <param name="context">The request's context.</param>
    /// <param name="payload">The request payload.</param>
    /// <param name="cancellationToken">Signalled by the client's cancellation or the connection's end.</param>
    /// <returns>The response envelope (payload or error).</returns>
    public abstract ValueTask<IpcEnvelope> ExecuteAsync(RequestContext context, JsonElement payload, CancellationToken cancellationToken);
}

/// <summary>A typed entry: reads the request, applies the lock rule of the method, calls the engine, writes the response.</summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
[SupportedOSPlatform("windows")]
internal sealed class MethodHandler<TRequest, TResponse> : MethodHandler
{
    private readonly IpcMethod<TRequest, TResponse> _method;
    private readonly Func<RequestContext, TRequest, CancellationToken, ValueTask<TResponse>> _invoke;
    private readonly Func<RequestContext, TRequest, CancellationToken, ValueTask<TResponse>>? _whileLocked;

    public MethodHandler(
        IpcMethod<TRequest, TResponse> method,
        Func<RequestContext, TRequest, CancellationToken, ValueTask<TResponse>> invoke,
        Func<RequestContext, TRequest, CancellationToken, ValueTask<TResponse>>? whileLocked)
    {
        _method = method;
        _invoke = invoke;
        _whileLocked = whileLocked;
    }

    public override IpcMethod Method => _method;

    /// <summary>True when the entry answers the locked state with a typed outcome or a neutral answer rather than an error.</summary>
    public bool HasTypedLockAnswer => _whileLocked is not null;

    public override async ValueTask<IpcEnvelope> ExecuteAsync(RequestContext context, JsonElement payload, CancellationToken cancellationToken)
    {
        TRequest request;
        try
        {
            request = IpcSerializer.FromPayload<TRequest>(IpcChannel.Control, payload);
        }
        catch (JsonException)
        {
            return IpcEnvelope.Failure(
                context.RequestId,
                _method.Name,
                IpcError.Create(IpcErrorCode.InvalidPayload, $"The payload is not a valid {typeof(TRequest).Name}."));
        }

        TResponse response;
        if (_method.Guard is { } guard && AppLockPolicy.IsRefusedWhileLocked(guard) && context.Server.IsApplicationLocked())
        {
            if (_whileLocked is null)
            {
                return IpcEnvelope.Failure(context.RequestId, _method.Name, IpcError.FromEngineError(LockAnswers.LockedError()));
            }

            response = await _whileLocked(context, request, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            response = await _invoke(context, request, cancellationToken).ConfigureAwait(false);
        }

        if (response is null)
        {
            return IpcEnvelope.Failure(
                context.RequestId,
                _method.Name,
                IpcError.Create(IpcErrorCode.Internal, $"The engine answered {_method.Name} with nothing."));
        }

        return IpcSerializer.CreateResponse(_method, context.RequestId, response);
    }
}

/// <summary>
/// The dispatch table of the control channel: one typed entry per method of <see cref="ControlMethods"/>,
/// keyed by the method's name. Entries are added with the typed method descriptors, so a request type and
/// the engine member it is handed to cannot drift apart; <see cref="FindMissing"/> tells which methods of the
/// table have no entry.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ControlDispatchTable
{
    private readonly Dictionary<string, MethodHandler> _handlers = new(StringComparer.Ordinal);

    /// <summary>The entries.</summary>
    public IReadOnlyCollection<MethodHandler> Handlers => _handlers.Values;

    /// <summary>Adds an entry.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="method">The method.</param>
    /// <param name="invoke">What the method does.</param>
    /// <param name="whileLocked">The typed or neutral answer while the application is locked; <see langword="null"/> for <see cref="IpcErrorCode.AppLocked"/>. Used only when the method's guard is refused while locked.</param>
    /// <exception cref="InvalidOperationException">The method is not of the control channel or already has an entry.</exception>
    public void Add<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method,
        Func<RequestContext, TRequest, CancellationToken, ValueTask<TResponse>> invoke,
        Func<RequestContext, TRequest, CancellationToken, ValueTask<TResponse>>? whileLocked = null)
    {
        if (method.Channel != IpcChannel.Control)
        {
            throw new InvalidOperationException($"{method.Name} is not a method of the control channel.");
        }

        if (!_handlers.TryAdd(method.Name, new MethodHandler<TRequest, TResponse>(method, invoke, whileLocked)))
        {
            throw new InvalidOperationException($"{method.Name} has two entries.");
        }
    }

    /// <summary>Finds the entry of a method.</summary>
    /// <param name="name">The name on the wire.</param>
    /// <returns>The entry, or <see langword="null"/>.</returns>
    public MethodHandler? Find(string? name) => name is not null && _handlers.TryGetValue(name, out MethodHandler? handler) ? handler : null;

    /// <summary>The methods of <see cref="ControlMethods.All"/> without an entry.</summary>
    /// <returns>The names; empty when the table is complete.</returns>
    public IReadOnlyList<string> FindMissing()
    {
        var missing = new List<string>();
        foreach (IpcMethod method in ControlMethods.All)
        {
            if (!_handlers.TryGetValue(method.Name, out MethodHandler? handler) || !ReferenceEquals(handler.Method, method))
            {
                missing.Add(method.Name);
            }
        }

        return missing;
    }
}

/// <summary>The typed and neutral answers of guarded methods while the application is locked.</summary>
[SupportedOSPlatform("windows")]
internal static class LockAnswers
{
    /// <summary>The engine error of a refusal.</summary>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>An error of kind <see cref="EngineErrorKind.AppLocked"/>.</returns>
    public static EngineError LockedError(Guid? driveId = null) =>
        EngineError.Create(EngineErrorKind.AppLocked, "The application is locked.", driveId);

    /// <summary>The failed result of a method that returns <see cref="EngineResult"/>.</summary>
    /// <returns>The result.</returns>
    public static EngineResult Result() => EngineResult.Failure(LockedError());

    /// <summary>The failed result of a method that returns <see cref="EngineResult{T}"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <returns>The result.</returns>
    public static EngineResult<T> Result<T>() => EngineResult<T>.Failure(LockedError());

    /// <summary>The refusal of an operation on one drive: the drive as it is (when it exists) and the error.</summary>
    /// <param name="context">The request context.</param>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the read of the drive.</param>
    /// <returns>The result.</returns>
    public static async ValueTask<DriveOperationResult> DriveAsync(RequestContext context, Guid driveId, CancellationToken cancellationToken)
    {
        DriveSnapshot? drive = await context.Engine.Drives.GetDriveAsync(driveId, cancellationToken).ConfigureAwait(false);
        return new DriveOperationResult { DriveId = driveId, Drive = drive, Error = LockedError(driveId) };
    }
}

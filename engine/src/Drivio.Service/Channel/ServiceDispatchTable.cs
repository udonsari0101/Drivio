using System.Text.Json;
using Drivio.Core.Engine;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Service.Security;

namespace Drivio.Service.Channel;

/// <summary>A request refused before or while it ran, answered with an envelope error.</summary>
public sealed class ServiceRequestException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="error">The error to answer with.</param>
    public ServiceRequestException(IpcError error)
        : base(error?.Message)
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
    }

    /// <summary>The error to answer with.</summary>
    public IpcError Error { get; }

    /// <summary>A refusal for a drive the caller may not manage.</summary>
    /// <returns>The exception.</returns>
    public static ServiceRequestException AccessDenied() =>
        new(IpcError.Create(IpcErrorCode.AccessDenied, "Only the drive's owner and administrators may do this."));

    /// <summary>A request about a drive the service does not have.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The exception.</returns>
    public static ServiceRequestException DriveNotFound(Guid? driveId) =>
        new(IpcError.FromEngineError(Drivio.Core.Drives.EngineError.Create(
            Drivio.Core.Drives.EngineErrorKind.DriveNotFound, "The service has no such drive.", driveId)));

    /// <summary>A request that is not valid.</summary>
    /// <param name="message">What is wrong.</param>
    /// <returns>The exception.</returns>
    public static ServiceRequestException Invalid(string message) => new(IpcError.Create(IpcErrorCode.InvalidPayload, message));
}

/// <summary>Everything a handler of the service channel works with for one request.</summary>
public sealed class ServiceRequestContext
{
    private List<Action>? _afterResponse;

    internal ServiceRequestContext(ServiceConnection connection, ServiceCaller caller, long requestId, IpcMethod method)
    {
        Connection = connection;
        Caller = caller;
        RequestId = requestId;
        Method = method;
    }

    /// <summary>Runs an action once the response has been queued (an activity stream starts after its id was answered).</summary>
    /// <param name="action">The action.</param>
    public void AfterResponse(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        (_afterResponse ??= []).Add(action);
    }

    /// <summary>Runs the actions registered with <see cref="AfterResponse"/>.</summary>
    internal void RunAfterResponse()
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

    /// <summary>The connection the request arrived on.</summary>
    public ServiceConnection Connection { get; }

    /// <summary>The caller as the connection identified it.</summary>
    public ServiceCaller Caller { get; }

    /// <summary>The request's id.</summary>
    public long RequestId { get; }

    /// <summary>The method.</summary>
    public IpcMethod Method { get; }

    /// <summary>A progress sink that sends the method's progress events to the caller, before the response.</summary>
    /// <typeparam name="T">The progress payload.</typeparam>
    /// <param name="definition">The progress event.</param>
    /// <returns>The sink.</returns>
    public IProgress<T> Progress<T>(IpcEvent<T> definition) => new RequestProgress<T>(Connection, definition, RequestId);

    private sealed class RequestProgress<T>(ServiceConnection connection, IpcEvent<T> definition, long requestId) : IProgress<T>
    {
        public void Report(T value)
        {
            if (value is not null)
            {
                connection.SendEvent(definition, value, requestId);
            }
        }
    }
}

/// <summary>One entry of the dispatch table.</summary>
public abstract class ServiceMethodHandler
{
    /// <summary>The method served.</summary>
    public abstract IpcMethod Method { get; }

    /// <summary>Reads the request, runs the handler and builds the response envelope.</summary>
    /// <param name="context">The request's context.</param>
    /// <param name="payload">The request payload.</param>
    /// <param name="cancellationToken">Signalled when the caller cancels or the service stops.</param>
    /// <returns>The response envelope.</returns>
    public abstract ValueTask<IpcEnvelope> ExecuteAsync(ServiceRequestContext context, JsonElement payload, CancellationToken cancellationToken);
}

/// <summary>A typed entry of the dispatch table.</summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
internal sealed class ServiceMethodHandler<TRequest, TResponse>(
    IpcMethod<TRequest, TResponse> method,
    Func<ServiceRequestContext, TRequest, CancellationToken, ValueTask<TResponse>> invoke) : ServiceMethodHandler
{
    public override IpcMethod Method => method;

    public override async ValueTask<IpcEnvelope> ExecuteAsync(ServiceRequestContext context, JsonElement payload, CancellationToken cancellationToken)
    {
        TRequest request;
        try
        {
            request = IpcSerializer.FromPayload<TRequest>(IpcChannel.Service, payload);
        }
        catch (JsonException)
        {
            return IpcEnvelope.Failure(context.RequestId, method.Name, IpcError.Create(IpcErrorCode.InvalidPayload, $"The payload is not a valid {typeof(TRequest).Name}."));
        }

        TResponse response;
        try
        {
            response = await invoke(context, request, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceRequestException exception)
        {
            return IpcEnvelope.Failure(context.RequestId, method.Name, exception.Error);
        }
        catch (EngineException exception)
        {
            return IpcEnvelope.Failure(context.RequestId, method.Name, IpcError.FromEngineError(exception.Error));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return IpcEnvelope.Failure(context.RequestId, method.Name, IpcError.Create(IpcErrorCode.Cancelled, "The request was cancelled."));
        }

        if (response is null)
        {
            return IpcEnvelope.Failure(context.RequestId, method.Name, IpcError.Create(IpcErrorCode.Internal, $"{method.Name} produced no answer."));
        }

        return IpcEnvelope.Response(context.RequestId, method.Name, IpcSerializer.ToPayload(IpcChannel.Service, response));
    }
}

/// <summary>
/// The dispatch table of the service channel: one typed handler per method of <see cref="ServiceMethods.All"/>
/// (except the hello, which the connection answers itself) and of <see cref="ServiceMethods.Forwarded"/>,
/// built from the typed method tables so that it cannot drift from them.
/// </summary>
public sealed class ServiceDispatchTable
{
    private readonly Dictionary<string, ServiceMethodHandler> _handlers = new(StringComparer.Ordinal);

    /// <summary>The handlers.</summary>
    public IReadOnlyCollection<ServiceMethodHandler> Handlers => _handlers.Values;

    /// <summary>Adds a handler.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="method">The method; of the service channel or forwarded by it.</param>
    /// <param name="invoke">The handler.</param>
    /// <exception cref="InvalidOperationException">The method is not served by the service or has an entry already.</exception>
    public void Add<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method, Func<ServiceRequestContext, TRequest, CancellationToken, ValueTask<TResponse>> invoke)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(invoke);
        if (!ReferenceEquals(ServiceMethods.Find(method.Name), method))
        {
            throw new InvalidOperationException($"{method.Name} is not served by the service.");
        }

        if (!_handlers.TryAdd(method.Name, new ServiceMethodHandler<TRequest, TResponse>(method, invoke)))
        {
            throw new InvalidOperationException($"{method.Name} has two entries.");
        }
    }

    /// <summary>Finds the handler of a method name.</summary>
    /// <param name="name">The name on the wire.</param>
    /// <returns>The handler, or <see langword="null"/>.</returns>
    public ServiceMethodHandler? Find(string? name) => name is not null && _handlers.TryGetValue(name, out ServiceMethodHandler? handler) ? handler : null;

    /// <summary>Lists the methods the service must serve and has no handler for (the hello excepted).</summary>
    /// <returns>The names; empty when the table is complete.</returns>
    public IReadOnlyList<string> FindMissing() =>
        [.. ServiceMethods.All.Concat(ServiceMethods.Forwarded)
            .Where(method => !ReferenceEquals(method, ServiceMethods.Hello))
            .Where(method => !_handlers.TryGetValue(method.Name, out ServiceMethodHandler? handler) || !ReferenceEquals(handler.Method, method))
            .Select(method => method.Name)];
}

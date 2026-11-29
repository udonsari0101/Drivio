using System.Text.Json;
using Drivio.Ipc;

namespace Drivio.Engine.ServiceBridge;

/// <summary>The control methods and events of public drives hosted by the machine service.</summary>
internal interface IForwardedService
{
    /// <summary>Whether the service currently answers.</summary>
    bool IsAvailable { get; }

    /// <summary>Raised when the service appears or disappears.</summary>
    event EventHandler<ServiceAvailability>? AvailabilityChanged;

    /// <summary>Raised for a forwarded activity or saving event.</summary>
    event EventHandler<ForwardedServiceEvent>? ForwardedEventReceived;

    /// <summary>Forwards a control method unchanged to the service.</summary>
    ValueTask<TResponse> ForwardAsync<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method, TRequest request, Action<JsonElement>? progress, CancellationToken cancellationToken);
}

using Drivio.Core.Security;

namespace Drivio.Ipc;

/// <summary>Properties of a method that the transport and the dispatcher act on.</summary>
[Flags]
public enum IpcMethodTraits
{
    /// <summary>None: an ordinary request with the default time limit.</summary>
    None = 0,

    /// <summary>
    /// The request payload can contain secret values (passwords, keys, PINs, prompt answers). Its frame is
    /// never logged, traced or kept; diagnostics show the method name only.
    /// </summary>
    CarriesSecrets = 1 << 0,

    /// <summary>
    /// The method can take as long as the user or the storage needs (a connect that waits for a sign-in, an
    /// import, a quick copy). The client applies no time limit; it ends the wait with a cancellation.
    /// </summary>
    LongRunning = 1 << 1,

    /// <summary>The method changes nothing. A client may send it again after a reconnect without asking the user.</summary>
    ReadOnly = 1 << 2,

    /// <summary>The method is the hello: the only one accepted as the first message of a connection.</summary>
    Handshake = 1 << 3,

    /// <summary>The server still answers the method while it is shutting down.</summary>
    AllowedWhileShuttingDown = 1 << 4,

    /// <summary>
    /// The method is still accepted, once, from a client whose hello was refused because of its protocol
    /// version: the one request such a client may send before the server closes the connection. Only the
    /// shutdown of the engine carries it, so that a client of another version can replace the engine
    /// without killing its process. The method's request and response keep one shape in every protocol
    /// version.
    /// </summary>
    AllowedAfterRefusedHello = 1 << 5,
}

/// <summary>The groups of unsolicited events a control client can receive.</summary>
[Flags]
public enum IpcEventTopics
{
    /// <summary>None. Events that concern the connection itself and the progress events of the client's own requests are delivered regardless.</summary>
    None = 0,

    /// <summary>Engine status changes.</summary>
    Engine = 1 << 0,

    /// <summary>Changes of the drive list and of drive states.</summary>
    Drives = 1 << 1,

    /// <summary>Changes of the settings and of the presentation.</summary>
    Settings = 1 << 2,

    /// <summary>Changes of the application lock.</summary>
    Lock = 1 << 3,

    /// <summary>The saving state.</summary>
    Saving = 1 << 4,

    /// <summary>Notices.</summary>
    Notices = 1 << 5,

    /// <summary>State changes of interactions.</summary>
    Interactions = 1 << 6,

    /// <summary>Every topic. What a client receives until it says otherwise.</summary>
    All = Engine | Drives | Settings | Lock | Saving | Notices | Interactions,
}

/// <summary>One method of a channel: its name and the types of its request and response payloads.</summary>
/// <remarks>Instances are created once by the method tables and compared by reference. Immutable.</remarks>
public abstract class IpcMethod
{
    private protected IpcMethod(IpcChannel channel, string name, Type requestType, Type responseType)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Channel = channel;
        Name = name;
        RequestType = requestType;
        ResponseType = responseType;
    }

    /// <summary>The channel the method belongs to.</summary>
    public IpcChannel Channel { get; }

    /// <summary>The name on the wire: dot-separated lower-case words, the first naming the service (<c>drives.connect</c>).</summary>
    public string Name { get; }

    /// <summary>The type of the request payload.</summary>
    public Type RequestType { get; }

    /// <summary>The type of the response payload.</summary>
    public Type ResponseType { get; }

    /// <summary>The method's traits.</summary>
    public IpcMethodTraits Traits { get; init; }

    /// <summary>
    /// The operation the application lock guards this method as; <see langword="null"/> for a method that is
    /// always served. A server refuses a guarded method while the application is locked when
    /// <see cref="AppLockPolicy.IsRefusedWhileLocked"/> says so: with the typed "locked" outcome of the
    /// method's result where it has one; with the neutral answer the engine member documents for the locked
    /// state where it documents one (the settings document, cache figures, activity snapshots); otherwise
    /// with <see cref="IpcErrorCode.AppLocked"/>, which a client-side proxy turns into the engine exception
    /// of the same kind.
    /// </summary>
    public GuardedOperation? Guard { get; init; }

    /// <summary>The event that reports this method's progress while it runs (its envelopes carry the request's id); <see langword="null"/> for a method without progress.</summary>
    public IpcEvent? Progress { get; init; }

    /// <summary>The time limit a client applies; <see langword="null"/> for <see cref="IpcProtocol.DefaultRequestTimeout"/>. Ignored for <see cref="IpcMethodTraits.LongRunning"/> methods.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The member of the engine surface the method stands for, as <c>Interface.Member</c>; for the documentation and for the test that checks the table against the interfaces.</summary>
    public string Member { get; init; } = string.Empty;

    /// <summary>True when the request can contain secrets.</summary>
    public bool CarriesSecrets => (Traits & IpcMethodTraits.CarriesSecrets) != 0;

    /// <summary>True when the client applies no time limit.</summary>
    public bool IsLongRunning => (Traits & IpcMethodTraits.LongRunning) != 0;

    /// <summary>Returns the method's name.</summary>
    /// <returns><see cref="Name"/>.</returns>
    public override string ToString() => Name;
}

/// <summary>A method with its payload types known at compile time.</summary>
/// <typeparam name="TRequest">The type of the request payload.</typeparam>
/// <typeparam name="TResponse">The type of the response payload.</typeparam>
public sealed class IpcMethod<TRequest, TResponse> : IpcMethod
{
    /// <summary>Creates the descriptor.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="name">The name on the wire; must not be <see langword="null"/> or empty.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/> or empty.</exception>
    public IpcMethod(IpcChannel channel, string name)
        : base(channel, name, typeof(TRequest), typeof(TResponse))
    {
    }
}

/// <summary>One event of a channel: its name and the type of its payload.</summary>
/// <remarks>Instances are created once by the event tables and compared by reference. Immutable.</remarks>
public abstract class IpcEvent
{
    private protected IpcEvent(IpcChannel channel, string name, Type payloadType)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Channel = channel;
        Name = name;
        PayloadType = payloadType;
    }

    /// <summary>The channel the event belongs to.</summary>
    public IpcChannel Channel { get; }

    /// <summary>The name on the wire, in the form of method names.</summary>
    public string Name { get; }

    /// <summary>The type of the payload.</summary>
    public Type PayloadType { get; }

    /// <summary>The topic a control client must have subscribed to receive the event; <see cref="IpcEventTopics.None"/> for events that are delivered regardless (connection events, progress events, events addressed to one client).</summary>
    public IpcEventTopics Topic { get; init; }

    /// <summary>True for an event that reports the progress of a running request: its envelopes carry that request's id and go to its sender only.</summary>
    public bool IsProgress { get; init; }

    /// <summary>The event of the engine surface this event carries, as <c>Interface.Member</c>; empty for events of the channel itself.</summary>
    public string Member { get; init; } = string.Empty;

    /// <summary>Returns the event's name.</summary>
    /// <returns><see cref="Name"/>.</returns>
    public override string ToString() => Name;
}

/// <summary>An event with its payload type known at compile time.</summary>
/// <typeparam name="TPayload">The type of the payload.</typeparam>
public sealed class IpcEvent<TPayload> : IpcEvent
{
    /// <summary>Creates the descriptor.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="name">The name on the wire; must not be <see langword="null"/> or empty.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/> or empty.</exception>
    public IpcEvent(IpcChannel channel, string name)
        : base(channel, name, typeof(TPayload))
    {
    }
}

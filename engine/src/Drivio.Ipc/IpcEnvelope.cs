using System.Text.Json;
using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Ipc;

/// <summary>The four kinds of message. Written in JSON as the lower-case words <c>request</c>, <c>response</c>, <c>event</c>, <c>cancel</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IpcMessageKind>))]
public enum IpcMessageKind
{
    /// <summary>Not a valid kind; the value of an envelope that was never filled in.</summary>
    [JsonStringEnumMemberName("none")]
    None = 0,

    /// <summary>A client asks the server to carry out a method. Answered by exactly one response.</summary>
    [JsonStringEnumMemberName("request")]
    Request = 1,

    /// <summary>The server's answer to a request: a payload or an error.</summary>
    [JsonStringEnumMemberName("response")]
    Response = 2,

    /// <summary>The server tells the client something it did not ask for, or reports progress of a running request.</summary>
    [JsonStringEnumMemberName("event")]
    Event = 3,

    /// <summary>A client asks the server to stop working on a request it sent earlier.</summary>
    [JsonStringEnumMemberName("cancel")]
    Cancel = 4,
}

/// <summary>Why a request got no payload. The numeric values are stable.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IpcErrorCode>))]
public enum IpcErrorCode
{
    /// <summary>A failure without a more specific code.</summary>
    Unknown = 0,

    // ---- connection

    /// <summary>The frame body is not one JSON object or not a valid envelope. The connection is closed after this response.</summary>
    MalformedEnvelope = 1,

    /// <summary>The first message of the connection was not the hello request.</summary>
    HandshakeRequired = 2,

    /// <summary>
    /// The hello named another protocol, or its payload could not be read and a version the server does not
    /// serve is the likely reason. Arguments: client version (when known), server version, oldest version
    /// served. A hello that can be read but names a version the server does not serve is not answered with
    /// this code: it gets a normal response whose handshake payload carries the refusal and the server's
    /// description. Also the code of a shell request with a version the server does not serve.
    /// </summary>
    VersionMismatch = 3,

    /// <summary>
    /// The server already serves its maximum number of clients and cannot produce a handshake answer.
    /// Argument: the limit. A readable hello beyond the limit is answered with a normal response whose
    /// handshake payload carries the refusal.
    /// </summary>
    TooManyClients = 4,

    /// <summary>The caller is not allowed to use this channel or this method (another Windows user, a drive that is not the caller's).</summary>
    AccessDenied = 5,

    // ---- dispatch

    /// <summary>The server has no method with that name on this channel. Argument: the name.</summary>
    UnknownMethod = 10,

    /// <summary>The payload is missing, is not an object of the method's request type, or violates a precondition of the method.</summary>
    InvalidPayload = 11,

    /// <summary>The method exists but this server cannot carry it out (not in this build, not for this drive).</summary>
    NotSupported = 12,

    // ---- execution

    /// <summary>The request was cancelled by its sender before it produced a result.</summary>
    Cancelled = 20,

    /// <summary>The server gave the request up after its time limit.</summary>
    Timeout = 21,

    /// <summary>The server is shutting down and takes no new work.</summary>
    ShuttingDown = 22,

    /// <summary>The application is locked and the method is a guarded operation.</summary>
    AppLocked = 23,

    /// <summary>The method failed with an engine error before it could produce its typed result; <see cref="IpcError.EngineError"/> carries it.</summary>
    Engine = 30,

    /// <summary>A defect in the server.</summary>
    Internal = 99,
}

/// <summary>
/// The error of a response: why the request has no payload. Carries, across the pipe, everything a client
/// needs to show or act on the failure: a code, the string key of the message with its arguments, and - when
/// the failure came from deeper down - the engine error with its storage failure
/// (<see cref="StorageErrorKind"/>) or mount failure, and the file-system status.
/// </summary>
/// <remarks>
/// <para>Most failures of an operation do <b>not</b> travel here: a method whose response type has an error
/// member (a result record) reports the outcome of the operation inside its payload, exactly as the engine
/// interface returns it. The envelope error is for what has no typed result: the method never ran (unknown
/// method, bad payload, wrong version, too many clients, shutting down), or the method's response type
/// cannot express a failure.</para>
/// <para>Immutable. <see cref="Message"/> is English diagnostic text without secrets; clients show the text
/// of <see cref="MessageKey"/>.</para>
/// </remarks>
public sealed record IpcError
{
    /// <summary>The category.</summary>
    [JsonPropertyName("code")]
    public required IpcErrorCode Code { get; init; }

    /// <summary>Diagnostic text for logs; never <see langword="null"/>, never a secret.</summary>
    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    /// <summary>Values to insert into the text of <see cref="MessageKey"/>, in the order it expects them. Invariant text; never <see langword="null"/>.</summary>
    [JsonPropertyName("arguments")]
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The engine error behind the failure, with its storage or mount failure; <see langword="null"/> when there is none.</summary>
    [JsonPropertyName("engineError")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineError? EngineError { get; init; }

    /// <summary>The file-system status behind the failure, for operations on files of a drive; <see langword="null"/> when there is none.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VfsStatus? Status { get; init; }

    /// <summary>The string key of the user-visible text: the engine error's key when one is attached, otherwise <see cref="GetMessageKey"/> of <see cref="Code"/>.</summary>
    [JsonIgnore]
    public string MessageKey => EngineError?.MessageKey ?? GetMessageKey(Code);

    /// <summary>The kind of the storage failure behind the error; <see langword="null"/> when there is none.</summary>
    [JsonIgnore]
    public StorageErrorKind? StorageKind => EngineError?.Storage?.Kind;

    /// <summary>The string key of a code: <c>error.ipc.</c> followed by the dot-separated lower-case words of the code. The keys themselves are declared with the engine surface (<see cref="EngineStringKeys.Channel"/>), so that the catalogue of all string keys contains them.</summary>
    /// <param name="code">The code.</param>
    /// <returns>The key; <c>error.ipc.unknown</c> for undefined values.</returns>
    public static string GetMessageKey(IpcErrorCode code) => code switch
    {
        IpcErrorCode.MalformedEnvelope => EngineStringKeys.Channel.MalformedEnvelope,
        IpcErrorCode.HandshakeRequired => EngineStringKeys.Channel.HandshakeRequired,
        IpcErrorCode.VersionMismatch => EngineStringKeys.Channel.VersionMismatch,
        IpcErrorCode.TooManyClients => EngineStringKeys.Channel.TooManyClients,
        IpcErrorCode.AccessDenied => EngineStringKeys.Channel.AccessDenied,
        IpcErrorCode.UnknownMethod => EngineStringKeys.Channel.UnknownMethod,
        IpcErrorCode.InvalidPayload => EngineStringKeys.Channel.InvalidPayload,
        IpcErrorCode.NotSupported => EngineStringKeys.Channel.NotSupported,
        IpcErrorCode.Cancelled => EngineStringKeys.Channel.Cancelled,
        IpcErrorCode.Timeout => EngineStringKeys.Channel.Timeout,
        IpcErrorCode.ShuttingDown => EngineStringKeys.Channel.ShuttingDown,
        IpcErrorCode.AppLocked => EngineStringKeys.Channel.AppLocked,
        IpcErrorCode.Engine => EngineStringKeys.Channel.Engine,
        IpcErrorCode.Internal => EngineStringKeys.Channel.Internal,
        _ => EngineStringKeys.Channel.Unknown,
    };

    /// <summary>Every string key this type can produce by itself, in ordinal order.</summary>
    public static IReadOnlyList<string> MessageKeys { get; } = BuildMessageKeys();

    /// <summary>Creates an error of a code.</summary>
    /// <param name="code">The category.</param>
    /// <param name="message">Diagnostic text; <see langword="null"/> becomes empty.</param>
    /// <param name="arguments">Values for the user-visible message.</param>
    /// <returns>The error.</returns>
    public static IpcError Create(IpcErrorCode code, string? message = null, params string[] arguments) =>
        new() { Code = code, Message = message ?? string.Empty, Arguments = arguments ?? [] };

    /// <summary>Wraps an engine error.</summary>
    /// <param name="error">The engine error; must not be <see langword="null"/>.</param>
    /// <returns>
    /// An error whose code is <see cref="IpcErrorCode.AppLocked"/>, <see cref="IpcErrorCode.Cancelled"/>,
    /// <see cref="IpcErrorCode.Timeout"/>, <see cref="IpcErrorCode.NotSupported"/>,
    /// <see cref="IpcErrorCode.VersionMismatch"/> or <see cref="IpcErrorCode.TooManyClients"/> for the engine
    /// kinds of the same meaning and <see cref="IpcErrorCode.Engine"/> for every other kind; the engine
    /// error is attached in all cases.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static IpcError FromEngineError(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        IpcErrorCode code = error.Kind switch
        {
            EngineErrorKind.AppLocked => IpcErrorCode.AppLocked,
            EngineErrorKind.Cancelled => IpcErrorCode.Cancelled,
            EngineErrorKind.Timeout => IpcErrorCode.Timeout,
            EngineErrorKind.NotSupported => IpcErrorCode.NotSupported,
            EngineErrorKind.ProtocolVersionMismatch => IpcErrorCode.VersionMismatch,
            EngineErrorKind.TooManyClients => IpcErrorCode.TooManyClients,
            _ => IpcErrorCode.Engine,
        };

        return new IpcError { Code = code, Message = error.Message, Arguments = error.Arguments, EngineError = error };
    }

    /// <summary>
    /// Turns the error into the engine error a client-side proxy reports: the attached engine error when
    /// there is one, otherwise an engine error of the kind that matches <see cref="Code"/>.
    /// </summary>
    /// <returns>
    /// Mapping without an attached engine error: version mismatch to
    /// <see cref="EngineErrorKind.ProtocolVersionMismatch"/>; too many clients to
    /// <see cref="EngineErrorKind.TooManyClients"/>; locked to <see cref="EngineErrorKind.AppLocked"/>;
    /// cancelled to <see cref="EngineErrorKind.Cancelled"/>; time-out to <see cref="EngineErrorKind.Timeout"/>;
    /// unknown method and not supported to <see cref="EngineErrorKind.NotSupported"/>; handshake required and
    /// shutting down to <see cref="EngineErrorKind.EngineUnavailable"/>; everything else to
    /// <see cref="EngineErrorKind.Internal"/>. Message and arguments are carried over.
    /// </returns>
    public EngineError ToEngineError()
    {
        if (EngineError is not null)
        {
            return EngineError;
        }

        EngineErrorKind kind = Code switch
        {
            IpcErrorCode.VersionMismatch => EngineErrorKind.ProtocolVersionMismatch,
            IpcErrorCode.TooManyClients => EngineErrorKind.TooManyClients,
            IpcErrorCode.AppLocked => EngineErrorKind.AppLocked,
            IpcErrorCode.Cancelled => EngineErrorKind.Cancelled,
            IpcErrorCode.Timeout => EngineErrorKind.Timeout,
            IpcErrorCode.UnknownMethod or IpcErrorCode.NotSupported => EngineErrorKind.NotSupported,
            IpcErrorCode.HandshakeRequired or IpcErrorCode.ShuttingDown => EngineErrorKind.EngineUnavailable,
            _ => EngineErrorKind.Internal,
        };

        return new EngineError { Kind = kind, Message = Message, Arguments = Arguments };
    }

    private static IReadOnlyList<string> BuildMessageKeys()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (IpcErrorCode code in Enum.GetValues<IpcErrorCode>())
        {
            keys.Add(GetMessageKey(code));
        }

        return Array.AsReadOnly(keys.ToArray());
    }
}

/// <summary>What is wrong with an envelope.</summary>
public enum IpcEnvelopeProblem
{
    /// <summary>Nothing: the envelope is well-formed.</summary>
    None = 0,

    /// <summary>The kind is missing or not one of the four kinds.</summary>
    InvalidKind = 1,

    /// <summary>The id is not valid for the kind (a request or cancellation needs a positive id, a response the id of its request, an event zero or the id of a request).</summary>
    InvalidId = 2,

    /// <summary>A request or event has no method name.</summary>
    MissingMethod = 3,

    /// <summary>A request or event has no payload, or a response has neither payload nor error.</summary>
    MissingPayload = 4,

    /// <summary>A member is present that the kind does not allow: an error outside a response, a payload together with an error, a payload or method in a cancellation.</summary>
    UnexpectedMember = 5,
}

/// <summary>
/// The envelope: the one JSON object every frame of every channel carries.
/// </summary>
/// <remarks>
/// <para>Members and their JSON names: <c>id</c>, <c>kind</c>, <c>method</c>, <c>payload</c>, <c>error</c>.
/// Members that do not apply to a kind are omitted.</para>
/// <list type="table">
/// <listheader><term>Kind</term><description>Rules</description></listheader>
/// <item><term>request</term><description>Sent by the client. <c>id</c> is positive, chosen by the client,
/// larger than every id it used before on this connection. <c>method</c> names an entry of the channel's
/// method table. <c>payload</c> is an object of the method's request type (an empty object for methods
/// without input).</description></item>
/// <item><term>response</term><description>Sent by the server, exactly once per request. <c>id</c> repeats
/// the request's id; <c>method</c> repeats its name. Exactly one of <c>payload</c> (an object of the method's
/// response type) and <c>error</c> is present. Responses may arrive in any order. One exception to "repeats
/// the request's id": a failure answered to a frame whose id cannot be read - <see cref="IpcErrorCode.MalformedEnvelope"/>,
/// and <see cref="IpcErrorCode.HandshakeRequired"/> for a first frame that is not a readable request - carries
/// id 0 (and the method when it could be read). A client treats such a response as the server's last word
/// about the connection, not as a malformed frame.</description></item>
/// <item><term>event</term><description>Sent by the server. <c>method</c> names an entry of the channel's
/// event table; <c>payload</c> is an object of the event's type. <c>id</c> is 0 for an event that belongs to
/// no request, and the id of a running request for its progress events, which all arrive before that
/// request's response.</description></item>
/// <item><term>cancel</term><description>Sent by the client. <c>id</c> names a request the client sent; no
/// other member. It has no response of its own: the cancelled request is still answered - with its typed
/// "cancelled" result, with <see cref="IpcErrorCode.Cancelled"/>, or normally when it had already finished.
/// A cancellation for an id the server does not know is ignored.</description></item>
/// </list>
/// <para><b>Ordering.</b> A server processes the requests of one connection concurrently and in no
/// particular order, except that the hello comes first. Events of one source arrive in the order they were
/// raised. The events an operation caused are sent on the connection of the client that asked for it before
/// the operation's response, so that a client's picture is up to date when its call returns.</para>
/// <para><b>Unknown content.</b> A receiver ignores members of the envelope and of payloads that it does not
/// know. A server answers a request for an unknown method with <see cref="IpcErrorCode.UnknownMethod"/>; a
/// client ignores an event with an unknown name.</para>
/// </remarks>
public sealed record IpcEnvelope
{
    /// <summary>The correlation id; see the type remarks for its meaning per kind.</summary>
    [JsonPropertyName("id")]
    public long Id { get; init; }

    /// <summary>The kind of message.</summary>
    [JsonPropertyName("kind")]
    public required IpcMessageKind Kind { get; init; }

    /// <summary>The name of the method or event; <see langword="null"/> for a cancellation.</summary>
    [JsonPropertyName("method")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Method { get; init; }

    /// <summary>The payload, a JSON object typed by the method or event table; <see langword="null"/> when absent.</summary>
    [JsonPropertyName("payload")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Payload { get; init; }

    /// <summary>The error of a response without payload; <see langword="null"/> otherwise.</summary>
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IpcError? Error { get; init; }

    /// <summary>Creates a request.</summary>
    /// <param name="id">The request id; positive.</param>
    /// <param name="method">The method name; must not be <see langword="null"/>.</param>
    /// <param name="payload">The request payload.</param>
    /// <returns>The envelope.</returns>
    public static IpcEnvelope Request(long id, string method, JsonElement payload) =>
        new() { Id = id, Kind = IpcMessageKind.Request, Method = method, Payload = payload };

    /// <summary>Creates a successful response.</summary>
    /// <param name="id">The id of the request answered.</param>
    /// <param name="method">The method name of the request.</param>
    /// <param name="payload">The response payload.</param>
    /// <returns>The envelope.</returns>
    public static IpcEnvelope Response(long id, string? method, JsonElement payload) =>
        new() { Id = id, Kind = IpcMessageKind.Response, Method = method, Payload = payload };

    /// <summary>Creates a failed response.</summary>
    /// <param name="id">The id of the request answered.</param>
    /// <param name="method">The method name of the request; <see langword="null"/> when it could not be read.</param>
    /// <param name="error">The error; must not be <see langword="null"/>.</param>
    /// <returns>The envelope.</returns>
    public static IpcEnvelope Failure(long id, string? method, IpcError error) =>
        new() { Id = id, Kind = IpcMessageKind.Response, Method = method, Error = error };

    /// <summary>Creates an event.</summary>
    /// <param name="name">The event name; must not be <see langword="null"/>.</param>
    /// <param name="payload">The event payload.</param>
    /// <param name="requestId">The id of the running request the event reports progress of; 0 for an event that belongs to no request.</param>
    /// <returns>The envelope.</returns>
    public static IpcEnvelope Event(string name, JsonElement payload, long requestId = 0) =>
        new() { Id = requestId, Kind = IpcMessageKind.Event, Method = name, Payload = payload };

    /// <summary>Creates a cancellation.</summary>
    /// <param name="requestId">The id of the request to cancel.</param>
    /// <returns>The envelope.</returns>
    public static IpcEnvelope Cancel(long requestId) => new() { Id = requestId, Kind = IpcMessageKind.Cancel };

    /// <summary>Checks the envelope against the rules of its kind. Pure.</summary>
    /// <returns><see cref="IpcEnvelopeProblem.None"/> when it is well-formed; otherwise the first problem found.</returns>
    public IpcEnvelopeProblem Validate()
    {
        switch (Kind)
        {
            case IpcMessageKind.Request:
                if (Id <= 0)
                {
                    return IpcEnvelopeProblem.InvalidId;
                }

                if (string.IsNullOrEmpty(Method))
                {
                    return IpcEnvelopeProblem.MissingMethod;
                }

                if (Payload is null)
                {
                    return IpcEnvelopeProblem.MissingPayload;
                }

                return Error is null ? IpcEnvelopeProblem.None : IpcEnvelopeProblem.UnexpectedMember;

            case IpcMessageKind.Response:
                if (Id < 0 || (Id == 0 && Error?.Code is not (IpcErrorCode.MalformedEnvelope or IpcErrorCode.HandshakeRequired)))
                {
                    return IpcEnvelopeProblem.InvalidId;
                }

                if (Payload is null && Error is null)
                {
                    return IpcEnvelopeProblem.MissingPayload;
                }

                return Payload is not null && Error is not null ? IpcEnvelopeProblem.UnexpectedMember : IpcEnvelopeProblem.None;

            case IpcMessageKind.Event:
                if (Id < 0)
                {
                    return IpcEnvelopeProblem.InvalidId;
                }

                if (string.IsNullOrEmpty(Method))
                {
                    return IpcEnvelopeProblem.MissingMethod;
                }

                if (Payload is null)
                {
                    return IpcEnvelopeProblem.MissingPayload;
                }

                return Error is null ? IpcEnvelopeProblem.None : IpcEnvelopeProblem.UnexpectedMember;

            case IpcMessageKind.Cancel:
                if (Id <= 0)
                {
                    return IpcEnvelopeProblem.InvalidId;
                }

                return Method is null && Payload is null && Error is null
                    ? IpcEnvelopeProblem.None
                    : IpcEnvelopeProblem.UnexpectedMember;

            default:
                return IpcEnvelopeProblem.InvalidKind;
        }
    }
}

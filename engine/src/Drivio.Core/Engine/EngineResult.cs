using System.Text.Json.Serialization;
using Drivio.Core.Drives;

namespace Drivio.Core.Engine;

/// <summary>
/// The version numbers of the engine surface. One number covers the members of the engine interfaces, the
/// shape of every record they exchange and the wire protocol that carries them between processes.
/// </summary>
/// <remarks>
/// The number is raised whenever a client built against the older surface could misread an answer or send
/// something the engine would misread: a removed or renamed member, a changed meaning, a changed frame
/// layout. Purely additive changes (a new method, a new optional member with a default) keep the number.
/// </remarks>
public static class EngineContract
{
    /// <summary>The protocol version this build speaks: 1.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>The oldest client protocol version an engine of this build still serves: 1.</summary>
    public const int OldestCompatibleProtocolVersion = 1;

    /// <summary>Tells whether an engine of this build serves a client of the given protocol version.</summary>
    /// <param name="clientProtocolVersion">The version the client announced.</param>
    /// <returns><see langword="true"/> from <see cref="OldestCompatibleProtocolVersion"/> to <see cref="ProtocolVersion"/> inclusive.</returns>
    public static bool IsCompatible(int clientProtocolVersion) =>
        clientProtocolVersion is >= OldestCompatibleProtocolVersion and <= ProtocolVersion;
}

/// <summary>
/// The outcome of an engine operation that has nothing to return but success or failure.
/// </summary>
/// <remarks>
/// Immutable and serialisable. Operations of the engine surface report their outcome in the value they
/// return; they do not throw for failures of the operation itself (see <see cref="IDrivioEngine"/> for the
/// two exceptions every member can still raise).
/// </remarks>
public sealed record EngineResult
{
    /// <summary>The result of an operation that succeeded.</summary>
    public static EngineResult Success { get; } = new();

    /// <summary>The failure; <see langword="null"/> when the operation succeeded.</summary>
    public EngineError? Error { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;

    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static EngineResult Failure(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new EngineResult { Error = error };
    }

    /// <summary>Creates a failed result from a kind.</summary>
    /// <param name="kind">The category of the failure.</param>
    /// <param name="message">Diagnostic text without secrets; <see langword="null"/> becomes empty.</param>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>The result.</returns>
    public static EngineResult Failure(EngineErrorKind kind, string? message = null, Guid? driveId = null) =>
        new() { Error = EngineError.Create(kind, message, driveId) };

    /// <summary>Throws an <see cref="EngineException"/> that carries <see cref="Error"/> when the operation failed; does nothing otherwise.</summary>
    /// <exception cref="EngineException">The operation failed.</exception>
    public void ThrowIfFailed()
    {
        if (Error is not null)
        {
            throw new EngineException(Error);
        }
    }
}

/// <summary>The outcome of an engine operation that returns a value on success.</summary>
/// <typeparam name="T">The type of the value.</typeparam>
/// <remarks>Immutable and serialisable when <typeparamref name="T"/> is. Exactly one of <see cref="Value"/> and <see cref="Error"/> is meaningful.</remarks>
public sealed record EngineResult<T>
{
    /// <summary>The value; meaningful only when <see cref="Succeeded"/> is true (otherwise the default of <typeparamref name="T"/>).</summary>
    public T? Value { get; init; }

    /// <summary>The failure; <see langword="null"/> when the operation succeeded.</summary>
    public EngineError? Error { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;

    /// <summary>Creates a successful result.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The result.</returns>
    public static EngineResult<T> Success(T value) => new() { Value = value };

    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static EngineResult<T> Failure(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new EngineResult<T> { Error = error };
    }

    /// <summary>Returns the value of a successful result.</summary>
    /// <returns>The value.</returns>
    /// <exception cref="EngineException">The operation failed; the exception carries <see cref="Error"/>.</exception>
    public T GetValueOrThrow()
    {
        if (Error is not null)
        {
            throw new EngineException(Error);
        }

        return Value!;
    }
}

/// <summary>
/// An engine failure as an exception. The engine surface returns failures as values; this type exists for
/// the one failure that cannot be a return value - the engine cannot be reached - and for callers that
/// prefer to unwind (<see cref="EngineResult.ThrowIfFailed"/>).
/// </summary>
/// <remarks>
/// A proxy that reaches the engine through the control channel throws it from any member with one of the
/// kinds <see cref="EngineErrorKind.EngineUnavailable"/> (channel lost, engine exited, no answer in time),
/// <see cref="EngineErrorKind.ProtocolVersionMismatch"/> or <see cref="EngineErrorKind.TooManyClients"/>.
/// An engine hosted in the caller's own process never throws it by itself.
/// </remarks>
public sealed class EngineException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public EngineException(EngineError error, Exception? innerException = null)
        : base(GetMessage(error), innerException)
    {
        Error = error;
    }

    /// <summary>The failure. Never <see langword="null"/>.</summary>
    public EngineError Error { get; }

    /// <summary>The category of the failure.</summary>
    public EngineErrorKind Kind => Error.Kind;

    private static string GetMessage(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Message.Length > 0 ? error.Message : error.Kind.ToString();
    }
}

/// <summary>The data of an engine event: one immutable, serialisable value.</summary>
/// <typeparam name="T">The type of the value.</typeparam>
/// <remarks>
/// Every event of the engine surface that is not inherited from an earlier contract uses this type, so that
/// the same value travels unchanged as the payload of the matching control-channel event.
/// </remarks>
public sealed class EngineEventArgs<T> : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="data">The value; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="data"/> is <see langword="null"/>.</exception>
    public EngineEventArgs(T data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Data = data;
    }

    /// <summary>The value. Never <see langword="null"/>.</summary>
    public T Data { get; }
}

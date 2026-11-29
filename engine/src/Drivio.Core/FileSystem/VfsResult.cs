using System.Diagnostics.CodeAnalysis;

namespace Drivio.Core.FileSystem;

/// <summary>
/// The outcome of a seam operation that returns no value: a <see cref="VfsStatus"/> and nothing else.
/// </summary>
/// <remarks>
/// <para><b>Failure model of the file-system seam (the result pattern).</b></para>
/// <para>
/// Every member of <see cref="IVirtualVolume"/> and <see cref="IVirtualFile"/> reports its outcome as a
/// <see cref="VfsResult"/> or <see cref="VfsResult{T}"/>. An implementation must <b>not</b> throw for any
/// outcome a file system can have - "not found", "access denied", "disk full", an unreachable storage, a
/// cancelled request, a call on a closed handle. Those are statuses. The reason is cost and noise: probes
/// for names that do not exist arrive by the thousand, and each one would otherwise be an exception.
/// </para>
/// <para>
/// Throwing is reserved for programming errors of the caller that no status describes, in practice only a
/// <see langword="null"/> argument (<see cref="ArgumentNullException"/>). The adapter still wraps every call:
/// an exception that escapes is translated with <see cref="FromException"/>, logged as a defect (except
/// cancellation) and answered to Windows as that status, so that one faulty code path cannot take the
/// volume down.
/// </para>
/// <para>
/// Cancellation: when the supplied token is cancelled, a seam method completes with
/// <see cref="VfsStatus.Cancelled"/> as soon as it can stop safely. It does not throw
/// <see cref="OperationCanceledException"/>; if it does anyway, <see cref="FromException"/> yields the same
/// status.
/// </para>
/// <para>
/// "Not finished yet" is expressed by an incomplete task. <see cref="VfsStatus.Pending"/>,
/// <see cref="VfsStatus.BufferOverflow"/> and <see cref="VfsStatus.NoMoreFiles"/> are never returned across
/// the seam.
/// </para>
/// <para>The default value of this struct is a success.</para>
/// </remarks>
public readonly record struct VfsResult
{
    /// <summary>Creates a result with the given status.</summary>
    /// <param name="status">The outcome.</param>
    public VfsResult(VfsStatus status)
    {
        Status = status;
    }

    /// <summary>The outcome.</summary>
    public VfsStatus Status { get; }

    /// <summary>True when <see cref="Status"/> is <see cref="VfsStatus.Success"/>.</summary>
    public bool IsSuccess => Status == VfsStatus.Success;

    /// <summary>A successful result.</summary>
    public static VfsResult Success => default;

    /// <summary>Wraps a status. Lets implementations write <c>return VfsStatus.AccessDenied;</c>.</summary>
    /// <param name="status">The outcome.</param>
    public static implicit operator VfsResult(VfsStatus status) => new(status);

    /// <summary>Creates a successful result carrying <paramref name="value"/>.</summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="value">The value; may be <see langword="null"/> only if <typeparamref name="T"/> allows it.</param>
    /// <returns>A result whose <see cref="VfsResult{T}.IsSuccess"/> is <see langword="true"/>.</returns>
    public static VfsResult<T> Ok<T>(T value) => VfsResult<T>.Ok(value);

    /// <summary>Creates a failed result of the given value type.</summary>
    /// <typeparam name="T">Type of the value the operation would have returned.</typeparam>
    /// <param name="status">Any status except <see cref="VfsStatus.Success"/>.</param>
    /// <returns>A result without a value.</returns>
    /// <exception cref="ArgumentException"><paramref name="status"/> is <see cref="VfsStatus.Success"/>.</exception>
    public static VfsResult<T> Fail<T>(VfsStatus status) => VfsResult<T>.Fail(status);

    /// <summary>
    /// The last-resort translation of an exception that escaped a seam implementation; see
    /// <see cref="VfsException.GetStatus"/> for the table.
    /// </summary>
    /// <param name="exception">The escaped exception.</param>
    /// <returns>A failed result; never a success.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public static VfsResult FromException(Exception exception) => new(VfsException.GetStatus(exception));

    /// <summary>
    /// Throws a <see cref="VfsException"/> carrying <see cref="Status"/> when the result is a failure.
    /// For code <i>above</i> the seam (tests, tools) that prefers exceptions; implementations of the seam
    /// do not let it escape.
    /// </summary>
    /// <exception cref="VfsException">The result is not a success.</exception>
    public void ThrowIfFailed()
    {
        if (!IsSuccess)
            throw new VfsException(Status);
    }

    /// <summary>Returns the symbolic name of <see cref="Status"/>.</summary>
    /// <returns>The enum member name.</returns>
    public override string ToString() => Status.ToString();
}

/// <summary>
/// The outcome of a seam operation that returns a value: either <see cref="VfsStatus.Success"/> together
/// with the value, or a failure status and no value. See <see cref="VfsResult"/> for the failure model.
/// </summary>
/// <typeparam name="T">Type of the value.</typeparam>
/// <remarks>
/// The default value of this struct (<c>default(VfsResult&lt;T&gt;)</c>) is <b>not</b> a success: it reports
/// <see cref="VfsStatus.InternalError"/>, so that a forgotten assignment cannot masquerade as a result with
/// a <see langword="null"/> value. The struct is immutable and safe to copy between threads.
/// </remarks>
public readonly struct VfsResult<T> : IEquatable<VfsResult<T>>
{
    private readonly bool _succeeded;
    private readonly VfsStatus _failure;
    private readonly T? _value;

    private VfsResult(bool succeeded, VfsStatus failure, T? value)
    {
        _succeeded = succeeded;
        _failure = failure;
        _value = value;
    }

    /// <summary>
    /// The outcome. <see cref="VfsStatus.Success"/> exactly when a value is present.
    /// </summary>
    public VfsStatus Status =>
        _succeeded ? VfsStatus.Success : (_failure == VfsStatus.Success ? VfsStatus.InternalError : _failure);

    /// <summary>True when the operation succeeded and <see cref="Value"/> is available.</summary>
    public bool IsSuccess => _succeeded;

    /// <summary>The value of a successful result.</summary>
    /// <exception cref="VfsException">The result is a failure; the exception carries <see cref="Status"/>.</exception>
    public T Value => _succeeded ? _value! : throw new VfsException(Status);

    /// <summary>The value of a successful result, or the default of <typeparamref name="T"/> for a failure.</summary>
    public T? ValueOrDefault => _value;

    // The public factories live on the non-generic VfsResult (VfsResult.Ok / VfsResult.Fail).
    internal static VfsResult<T> Ok(T value) => new(true, VfsStatus.Success, value);

    internal static VfsResult<T> Fail(VfsStatus status)
    {
        if (status == VfsStatus.Success)
            throw new ArgumentException("A failed result needs a failure status.", nameof(status));
        return new VfsResult<T>(false, status, default);
    }

    /// <summary>Reads the value without the risk of an exception.</summary>
    /// <param name="value">The value when the method returns <see langword="true"/>; otherwise the default.</param>
    /// <returns><see langword="true"/> for a successful result.</returns>
    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        value = _value;
        return _succeeded;
    }

    /// <summary>Drops the value and keeps the status.</summary>
    /// <returns>A value-less result with the same <see cref="Status"/>.</returns>
    public VfsResult ToResult() => new(Status);

    /// <summary>Wraps a value as a successful result. Lets implementations write <c>return info;</c>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator VfsResult<T>(T value) => Ok(value);

    /// <summary>
    /// Wraps a failure status. Lets implementations write <c>return VfsStatus.ObjectNameNotFound;</c>.
    /// </summary>
    /// <param name="status">Any status except <see cref="VfsStatus.Success"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="status"/> is <see cref="VfsStatus.Success"/>.</exception>
    public static implicit operator VfsResult<T>(VfsStatus status) => Fail(status);

    /// <summary>Two results are equal when their statuses are equal and, for successes, their values are.</summary>
    /// <param name="other">The result to compare with.</param>
    /// <returns><see langword="true"/> when equal.</returns>
    public bool Equals(VfsResult<T> other) =>
        Status == other.Status && EqualityComparer<T?>.Default.Equals(_value, other._value);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is VfsResult<T> other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Status, _value);

    /// <summary>Equality operator; see <see cref="Equals(VfsResult{T})"/>.</summary>
    /// <param name="left">First result.</param>
    /// <param name="right">Second result.</param>
    /// <returns><see langword="true"/> when equal.</returns>
    public static bool operator ==(VfsResult<T> left, VfsResult<T> right) => left.Equals(right);

    /// <summary>Inequality operator; see <see cref="Equals(VfsResult{T})"/>.</summary>
    /// <param name="left">First result.</param>
    /// <param name="right">Second result.</param>
    /// <returns><see langword="true"/> when not equal.</returns>
    public static bool operator !=(VfsResult<T> left, VfsResult<T> right) => !left.Equals(right);

    /// <summary>Returns the status name, followed by the value for a success.</summary>
    /// <returns>A short diagnostic text.</returns>
    public override string ToString() => _succeeded ? $"Success({_value})" : Status.ToString();
}

/// <summary>
/// An exception that carries a <see cref="VfsStatus"/>.
/// </summary>
/// <remarks>
/// The seam itself uses the result pattern (see <see cref="VfsResult"/>); this type is <b>not</b> part of
/// the seam's normal flow. It exists for two purposes: (1) code inside an implementation may throw it to
/// unwind a deep call chain and convert it back to a status at the seam boundary with
/// <see cref="GetStatus"/>; (2) <see cref="VfsResult{T}.Value"/> and <see cref="VfsResult.ThrowIfFailed"/>
/// raise it for callers above the seam that prefer exceptions.
/// </remarks>
public class VfsException : Exception
{
    /// <summary>Creates the exception with a default message built from the status name.</summary>
    /// <param name="status">The status to carry. <see cref="VfsStatus.Success"/> is stored as given but makes no sense.</param>
    public VfsException(VfsStatus status)
        : this(status, null, null)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="status">The status to carry.</param>
    /// <param name="message">Diagnostic text for logs (not shown to users); <see langword="null"/> uses the status name.</param>
    /// <param name="innerException">The underlying failure, if any.</param>
    public VfsException(VfsStatus status, string? message, Exception? innerException = null)
        : base(message ?? $"The file-system operation failed with {status} ({NtStatusMap.GetSymbolicName(status)}).", innerException)
    {
        Status = status;
    }

    /// <summary>The status this exception stands for.</summary>
    public VfsStatus Status { get; }

    /// <summary>
    /// Translates any exception into the status the adapter answers with when that exception escapes a
    /// seam implementation.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>
    /// <list type="table">
    /// <item><term><see cref="VfsException"/></term><description>its <see cref="Status"/> (<see cref="VfsStatus.InternalError"/> if that is <see cref="VfsStatus.Success"/>)</description></item>
    /// <item><term><see cref="AggregateException"/> with one inner exception</term><description>the translation of that inner exception</description></item>
    /// <item><term><see cref="OperationCanceledException"/></term><description><see cref="VfsStatus.Cancelled"/></description></item>
    /// <item><term><see cref="TimeoutException"/></term><description><see cref="VfsStatus.IoTimeout"/></description></item>
    /// <item><term><see cref="UnauthorizedAccessException"/></term><description><see cref="VfsStatus.AccessDenied"/></description></item>
    /// <item><term><see cref="FileNotFoundException"/></term><description><see cref="VfsStatus.ObjectNameNotFound"/></description></item>
    /// <item><term><see cref="DirectoryNotFoundException"/></term><description><see cref="VfsStatus.ObjectPathNotFound"/></description></item>
    /// <item><term><see cref="PathTooLongException"/></term><description><see cref="VfsStatus.NameTooLong"/></description></item>
    /// <item><term><see cref="ObjectDisposedException"/></term><description><see cref="VfsStatus.FileClosed"/></description></item>
    /// <item><term><see cref="NotImplementedException"/></term><description><see cref="VfsStatus.NotImplemented"/></description></item>
    /// <item><term><see cref="NotSupportedException"/></term><description><see cref="VfsStatus.NotSupported"/></description></item>
    /// <item><term><see cref="OutOfMemoryException"/></term><description><see cref="VfsStatus.InsufficientResources"/></description></item>
    /// <item><term><see cref="ArgumentException"/></term><description><see cref="VfsStatus.InvalidParameter"/></description></item>
    /// <item><term>any other <see cref="IOException"/></term><description><see cref="VfsStatus.UnexpectedIoError"/></description></item>
    /// <item><term>anything else</term><description><see cref="VfsStatus.InternalError"/></description></item>
    /// </list>
    /// The result is never <see cref="VfsStatus.Success"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public static VfsStatus GetStatus(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            VfsException vfs => vfs.Status == VfsStatus.Success ? VfsStatus.InternalError : vfs.Status,
            AggregateException { InnerExceptions.Count: 1 } aggregate => GetStatus(aggregate.InnerExceptions[0]),
            OperationCanceledException => VfsStatus.Cancelled,
            TimeoutException => VfsStatus.IoTimeout,
            UnauthorizedAccessException => VfsStatus.AccessDenied,
            FileNotFoundException => VfsStatus.ObjectNameNotFound,
            DirectoryNotFoundException => VfsStatus.ObjectPathNotFound,
            PathTooLongException => VfsStatus.NameTooLong,
            ObjectDisposedException => VfsStatus.FileClosed,
            NotImplementedException => VfsStatus.NotImplemented,
            NotSupportedException => VfsStatus.NotSupported,
            OutOfMemoryException => VfsStatus.InsufficientResources,
            ArgumentException => VfsStatus.InvalidParameter,
            IOException => VfsStatus.UnexpectedIoError,
            _ => VfsStatus.InternalError,
        };
    }
}

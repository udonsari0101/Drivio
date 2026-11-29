using System.Buffers;
using System.Security.Cryptography;

namespace Drivio.Ipc.Transport;

/// <summary>What one attempt to read a frame produced.</summary>
public enum IpcFrameReadStatus
{
    /// <summary>A complete frame was read; <see cref="IpcFrameReadResult.Envelope"/> holds its envelope.</summary>
    Frame = 0,

    /// <summary>The peer closed the stream cleanly between two frames.</summary>
    EndOfStream = 1,

    /// <summary>The stream ended in the middle of a frame. The connection is broken.</summary>
    Truncated = 2,

    /// <summary>The header announced a body shorter than <see cref="IpcProtocol.MinFrameBytes"/>. The connection is closed; nothing after the header is read.</summary>
    TooSmall = 3,

    /// <summary>The header announced a body longer than the channel's frame limit. The connection is closed; the body is not read.</summary>
    TooLarge = 4,

    /// <summary>The body was read but is not one JSON object that can be read as an envelope (<see cref="IpcErrorCode.MalformedEnvelope"/>).</summary>
    Malformed = 5,
}

/// <summary>The outcome of <see cref="IpcFrameReader.ReadAsync"/>.</summary>
/// <param name="Status">What was read.</param>
/// <param name="Envelope">The envelope, for <see cref="IpcFrameReadStatus.Frame"/>; otherwise <see langword="null"/>. Its payload owns its data.</param>
/// <param name="BodyLength">The length of the body the header announced; 0 when no header was read.</param>
public readonly record struct IpcFrameReadResult(IpcFrameReadStatus Status, IpcEnvelope? Envelope, int BodyLength);

/// <summary>
/// Reads frames (<see cref="IpcFrame"/>) from a stream and turns their bodies into envelopes with the
/// generated contract (<see cref="IpcSerializer"/>).
/// </summary>
/// <remarks>
/// <para>One reader per stream; <see cref="ReadAsync"/> must not be called concurrently. A body is read into
/// a pooled buffer that is cleared before it is returned to the pool, so that a frame that carried secrets
/// (<see cref="IpcSecretPolicy"/>) does not linger in memory that other code may later rent.</para>
/// <para>I/O failures of the stream (a broken pipe) surface as the stream's own exceptions
/// (<see cref="IOException"/>, <see cref="ObjectDisposedException"/>, <see cref="OperationCanceledException"/>).</para>
/// </remarks>
public sealed class IpcFrameReader
{
    private readonly Stream _stream;
    private readonly int _maxFrameBytes;
    private readonly byte[] _header = new byte[IpcProtocol.FrameHeaderLength];

    /// <summary>Creates a reader.</summary>
    /// <param name="stream">The stream to read from; must not be <see langword="null"/>. The reader does not own it.</param>
    /// <param name="maxFrameBytes">The channel's frame limit (<see cref="IpcProtocol.GetMaxFrameBytes"/>); at least <see cref="IpcProtocol.MinFrameBytes"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxFrameBytes"/> is below <see cref="IpcProtocol.MinFrameBytes"/>.</exception>
    public IpcFrameReader(Stream stream, int maxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameBytes, IpcProtocol.MinFrameBytes);
        _stream = stream;
        _maxFrameBytes = maxFrameBytes;
    }

    /// <summary>
    /// A hook that sees every frame body before it is parsed and cleared; for diagnostics in tests only.
    /// The span is valid during the call only.
    /// </summary>
    internal FrameTap? Tap { get; set; }

    /// <summary>Reads the next frame.</summary>
    /// <param name="cancellationToken">Cancels the read; the stream is then in an undefined position and must be closed.</param>
    /// <returns>The outcome; see <see cref="IpcFrameReadStatus"/>.</returns>
    public async ValueTask<IpcFrameReadResult> ReadAsync(CancellationToken cancellationToken)
    {
        int headerRead = await _stream.ReadAtLeastAsync(_header, _header.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (headerRead == 0)
        {
            return new IpcFrameReadResult(IpcFrameReadStatus.EndOfStream, null, 0);
        }

        if (headerRead < _header.Length)
        {
            return new IpcFrameReadResult(IpcFrameReadStatus.Truncated, null, 0);
        }

        IpcFrameStatus status = IpcFrame.ReadHeader(_header, _maxFrameBytes, out int bodyLength);
        switch (status)
        {
            case IpcFrameStatus.TooSmall:
                return new IpcFrameReadResult(IpcFrameReadStatus.TooSmall, null, 0);
            case IpcFrameStatus.TooLarge:
                return new IpcFrameReadResult(IpcFrameReadStatus.TooLarge, null, 0);
            case IpcFrameStatus.Ok:
                break;
            default:
                return new IpcFrameReadResult(IpcFrameReadStatus.Truncated, null, 0);
        }

        byte[] body = ArrayPool<byte>.Shared.Rent(bodyLength);
        try
        {
            try
            {
                await _stream.ReadExactlyAsync(body.AsMemory(0, bodyLength), cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return new IpcFrameReadResult(IpcFrameReadStatus.Truncated, null, bodyLength);
            }

            Tap?.Invoke(body.AsSpan(0, bodyLength));
            IpcEnvelope? envelope = IpcSerializer.ReadEnvelope(body.AsSpan(0, bodyLength));
            return envelope is null
                ? new IpcFrameReadResult(IpcFrameReadStatus.Malformed, null, bodyLength)
                : new IpcFrameReadResult(IpcFrameReadStatus.Frame, envelope, bodyLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body.AsSpan(0, bodyLength));
            ArrayPool<byte>.Shared.Return(body);
        }
    }
}

/// <summary>Receives the body of a frame; see <see cref="IpcFrameReader"/>.</summary>
/// <param name="body">The body; valid during the call only.</param>
internal delegate void FrameTap(ReadOnlySpan<byte> body);

/// <summary>A frame could not be written because its body exceeds the channel's frame limit.</summary>
public sealed class IpcFrameTooLargeException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="bodyLength">The length of the body that did not fit.</param>
    /// <param name="maxFrameBytes">The frame limit.</param>
    public IpcFrameTooLargeException(int bodyLength, int maxFrameBytes)
        : base($"The frame body of {bodyLength} bytes exceeds the frame limit of {maxFrameBytes} bytes.")
    {
        BodyLength = bodyLength;
        MaxFrameBytes = maxFrameBytes;
    }

    /// <summary>The length of the body that did not fit.</summary>
    public int BodyLength { get; }

    /// <summary>The frame limit.</summary>
    public int MaxFrameBytes { get; }
}

/// <summary>Turns envelopes into complete frames: header and body in one array. Pure.</summary>
public static class IpcFrameWriter
{
    /// <summary>Encodes an envelope as one frame.</summary>
    /// <param name="envelope">The envelope; must not be <see langword="null"/>.</param>
    /// <param name="maxFrameBytes">The channel's frame limit (<see cref="IpcProtocol.GetMaxFrameBytes"/>).</param>
    /// <returns>A new array: the 4-byte header followed by the body. The caller owns it and should clear it after use when it may carry secrets.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="envelope"/> is <see langword="null"/>.</exception>
    /// <exception cref="IpcFrameTooLargeException">The body is longer than <paramref name="maxFrameBytes"/>.</exception>
    public static byte[] Encode(IpcEnvelope envelope, int maxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        byte[] body = IpcSerializer.WriteEnvelope(envelope);
        try
        {
            if (body.Length > maxFrameBytes || body.Length > IpcProtocol.MaxFrameBytes)
            {
                throw new IpcFrameTooLargeException(body.Length, Math.Min(maxFrameBytes, IpcProtocol.MaxFrameBytes));
            }

            byte[] frame = new byte[IpcProtocol.FrameHeaderLength + body.Length];
            IpcFrame.WriteHeader(frame, body.Length);
            body.AsSpan().CopyTo(frame.AsSpan(IpcProtocol.FrameHeaderLength));
            return frame;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }

    /// <summary>Encodes an envelope and writes it to a stream as one write.</summary>
    /// <param name="stream">The stream; must not be <see langword="null"/>.</param>
    /// <param name="envelope">The envelope; must not be <see langword="null"/>.</param>
    /// <param name="maxFrameBytes">The channel's frame limit.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the frame was handed to the stream.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="IpcFrameTooLargeException">The body is longer than <paramref name="maxFrameBytes"/>.</exception>
    public static async ValueTask WriteAsync(Stream stream, IpcEnvelope envelope, int maxFrameBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] frame = Encode(envelope, maxFrameBytes);
        try
        {
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
        }
    }
}

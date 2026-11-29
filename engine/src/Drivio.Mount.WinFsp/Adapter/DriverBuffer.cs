using System.Buffers;

namespace Drivio.Mount.WinFsp.Adapter;

/// <summary>
/// A <see cref="Memory{T}"/> window onto a buffer the driver owns (the data of a read or a write). Valid
/// until the request is answered; the volume is told so by the seam contract and must not keep it.
/// </summary>
internal sealed unsafe class DriverBuffer : MemoryManager<byte>
{
    private readonly byte* _pointer;
    private readonly int _length;

    /// <summary>Wraps a driver buffer.</summary>
    /// <param name="pointer">The start of the buffer.</param>
    /// <param name="length">Its length in bytes.</param>
    public DriverBuffer(IntPtr pointer, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _pointer = (byte*)pointer;
        _length = length;
    }

    /// <inheritdoc/>
    public override Span<byte> GetSpan() => new(_pointer, _length);

    /// <inheritdoc/>
    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _length);
        return new MemoryHandle(_pointer + elementIndex);
    }

    /// <inheritdoc/>
    public override void Unpin()
    {
        // The memory belongs to the driver and is never moved.
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        // Nothing to release: the driver frees the buffer when the request is answered.
    }
}

using System.Security.Cryptography;

namespace Drivio.Ipc.Transport;

/// <summary>How a queued frame is treated when its receiver does not keep up.</summary>
internal enum OutboundKind
{
    /// <summary>Never dropped: responses, progress, events that carry a change nobody can re-read.</summary>
    Essential = 0,

    /// <summary>A snapshot of a subject: under pressure, a newer frame of the same subject replaces the queued one.</summary>
    Coalescable = 1,

    /// <summary>Dropped and counted under pressure (activity batches).</summary>
    Droppable = 2,
}

/// <summary>One complete frame waiting to be written.</summary>
internal sealed class OutboundFrame
{
    public OutboundFrame(byte[] bytes, OutboundKind kind = OutboundKind.Essential, string? coalesceKey = null, bool confidential = false)
    {
        Bytes = bytes;
        Kind = kind;
        CoalesceKey = coalesceKey;
        Confidential = confidential;
    }

    /// <summary>Header and body.</summary>
    public byte[] Bytes { get; }

    /// <summary>How the frame is treated under pressure.</summary>
    public OutboundKind Kind { get; }

    /// <summary>The subject of a coalescable frame; <see langword="null"/> otherwise.</summary>
    public string? CoalesceKey { get; }

    /// <summary>True when the frame may carry secrets; its bytes are cleared after writing or dropping.</summary>
    public bool Confidential { get; }

    /// <summary>Clears the bytes when the frame is confidential.</summary>
    public void Scrub()
    {
        if (Confidential)
        {
            CryptographicOperations.ZeroMemory(Bytes);
        }
    }
}

/// <summary>What became of a frame handed to <see cref="OutboundQueue.Enqueue"/>.</summary>
internal enum EnqueueOutcome
{
    /// <summary>Queued at the end.</summary>
    Queued = 0,

    /// <summary>Queued at the end; an older frame of the same subject was removed.</summary>
    Coalesced = 1,

    /// <summary>Not queued: the receiver is behind and the frame may be dropped.</summary>
    Dropped = 2,

    /// <summary>Not queued: the queue is full of frames that must not be dropped. The receiver is too slow.</summary>
    Overflow = 3,

    /// <summary>Not queued: the queue was completed.</summary>
    Closed = 4,
}

/// <summary>
/// The bounded queue of frames of one connection, with the back-pressure rules of the control channel:
/// above a pressure threshold snapshots are coalesced per subject and droppable frames are dropped; beyond
/// the capacity (frames or bytes) the receiver is too slow. One consumer (the writer loop), any number of
/// producers. Thread-safe.
/// </summary>
internal sealed class OutboundQueue
{
    private readonly object _gate = new();
    private readonly LinkedList<OutboundFrame> _frames = new();
    private readonly int _capacity;
    private readonly long _maxBytes;
    private readonly int _pressureThreshold;
    private long _queuedBytes;
    private bool _completed;
    private TaskCompletionSource? _available;

    public OutboundQueue(int capacity, long maxBytes, int pressureThreshold)
    {
        _capacity = Math.Max(1, capacity);
        _maxBytes = Math.Max(1, maxBytes);
        _pressureThreshold = Math.Clamp(pressureThreshold, 0, _capacity);
    }

    /// <summary>Frames dropped under pressure since the queue was created.</summary>
    public long DroppedFrames { get; private set; }

    /// <summary>Frames replaced by a newer frame of the same subject since the queue was created.</summary>
    public long CoalescedFrames { get; private set; }

    /// <summary>The number of frames waiting.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _frames.Count;
            }
        }
    }

    /// <summary>Queues a frame by the rules of the type.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>What became of it. A frame that was not queued has been scrubbed.</returns>
    public EnqueueOutcome Enqueue(OutboundFrame frame)
    {
        TaskCompletionSource? toSignal;
        EnqueueOutcome outcome = EnqueueOutcome.Queued;
        lock (_gate)
        {
            if (_completed)
            {
                frame.Scrub();
                return EnqueueOutcome.Closed;
            }

            bool underPressure = _frames.Count >= _pressureThreshold;
            if (underPressure && frame.Kind == OutboundKind.Droppable)
            {
                DroppedFrames++;
                frame.Scrub();
                return EnqueueOutcome.Dropped;
            }

            if (underPressure && frame.Kind == OutboundKind.Coalescable && frame.CoalesceKey is not null)
            {
                for (LinkedListNode<OutboundFrame>? node = _frames.Last; node is not null; node = node.Previous)
                {
                    if (node.Value.Kind == OutboundKind.Coalescable
                        && string.Equals(node.Value.CoalesceKey, frame.CoalesceKey, StringComparison.Ordinal))
                    {
                        _queuedBytes -= node.Value.Bytes.Length;
                        node.Value.Scrub();
                        _frames.Remove(node);
                        CoalescedFrames++;
                        outcome = EnqueueOutcome.Coalesced;
                        break;
                    }
                }
            }

            if (_frames.Count >= _capacity || _queuedBytes + frame.Bytes.Length > _maxBytes)
            {
                if (frame.Kind == OutboundKind.Droppable)
                {
                    DroppedFrames++;
                    frame.Scrub();
                    return EnqueueOutcome.Dropped;
                }

                frame.Scrub();
                return EnqueueOutcome.Overflow;
            }

            _frames.AddLast(frame);
            _queuedBytes += frame.Bytes.Length;
            toSignal = _available;
            _available = null;
        }

        toSignal?.TrySetResult();
        return outcome;
    }

    /// <summary>Waits for the next frame.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The next frame, or <see langword="null"/> when the queue was completed and is empty.</returns>
    public async ValueTask<OutboundFrame?> DequeueAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_frames.First is { } first)
                {
                    _frames.RemoveFirst();
                    _queuedBytes -= first.Value.Bytes.Length;
                    return first.Value;
                }

                if (_completed)
                {
                    return null;
                }

                _available ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _available.Task;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes the queue: no frame is accepted any more. With <paramref name="discardPending"/> the frames
    /// still waiting are dropped first; <paramref name="finalFrame"/>, when given, is queued last.
    /// </summary>
    /// <param name="finalFrame">A frame to write after everything else (the closing event); may be <see langword="null"/>.</param>
    /// <param name="discardPending">True to drop what is waiting (a receiver that is too slow); false to write it first.</param>
    /// <returns><see langword="true"/> when this call completed the queue; <see langword="false"/> when it was completed already.</returns>
    public bool Complete(OutboundFrame? finalFrame, bool discardPending)
    {
        TaskCompletionSource? toSignal;
        lock (_gate)
        {
            if (_completed)
            {
                finalFrame?.Scrub();
                return false;
            }

            if (discardPending)
            {
                foreach (OutboundFrame frame in _frames)
                {
                    frame.Scrub();
                }

                _frames.Clear();
                _queuedBytes = 0;
            }

            if (finalFrame is not null)
            {
                _frames.AddLast(finalFrame);
                _queuedBytes += finalFrame.Bytes.Length;
            }

            _completed = true;
            toSignal = _available;
            _available = null;
        }

        toSignal?.TrySetResult();
        return true;
    }

    /// <summary>Drops whatever is still waiting (after the writer stopped).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (OutboundFrame frame in _frames)
            {
                frame.Scrub();
            }

            _frames.Clear();
            _queuedBytes = 0;
            _completed = true;
            _available?.TrySetResult();
            _available = null;
        }
    }
}

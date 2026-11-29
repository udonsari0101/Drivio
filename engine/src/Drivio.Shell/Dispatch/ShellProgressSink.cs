using Drivio.Core.Engine;
using Drivio.Ipc;

namespace Drivio.Shell.Dispatch;

/// <summary>
/// Turns the progress of a running operation into <see cref="ShellEvents.Progress"/> events on the caller's
/// connection: state changes and item failures at once, running figures at most every
/// <see cref="IpcProtocol.ShellProgressMinIntervalMilliseconds"/> milliseconds. A report that is held back
/// is sent before the next state change, so that the last figures are never lost.
/// </summary>
/// <remarks>Reports are handed to the connection's send queue synchronously, so every event of the operation
/// is queued before its response.</remarks>
internal sealed class ShellProgressSink : IProgress<ItemOperationProgress>
{
    private readonly object _gate = new();
    private readonly long _requestId;
    private readonly Action<IpcEnvelope> _send;
    private readonly TimeProvider _time;
    private readonly TimeSpan _minInterval = TimeSpan.FromMilliseconds(IpcProtocol.ShellProgressMinIntervalMilliseconds);
    private long _lastSentTimestamp;
    private bool _anySent;
    private ItemOperationProgress? _held;
    private bool _closed;

    public ShellProgressSink(long requestId, Action<IpcEnvelope> send, TimeProvider time)
    {
        _requestId = requestId;
        _send = send;
        _time = time;
    }

    /// <summary>The number of events sent.</summary>
    public int Sent { get; private set; }

    public void Report(ItemOperationProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            bool runningFigures = value.State == ItemOperationState.Running && value.Failure is null;
            if (!runningFigures)
            {
                FlushHeld();
                SendNow(value);
                return;
            }

            long now = _time.GetTimestamp();
            if (!_anySent || _time.GetElapsedTime(_lastSentTimestamp, now) >= _minInterval)
            {
                _held = null;
                SendNow(value);
            }
            else
            {
                _held = value;
            }
        }
    }

    /// <summary>Sends a held report and accepts nothing more; called before the response is queued.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            FlushHeld();
            _closed = true;
        }
    }

    private void FlushHeld()
    {
        if (_held is { } held)
        {
            _held = null;
            SendNow(held);
        }
    }

    private void SendNow(ItemOperationProgress value)
    {
        _send(IpcSerializer.CreateEvent(ShellEvents.Progress, value, _requestId));
        _lastSentTimestamp = _time.GetTimestamp();
        _anySent = true;
        Sent++;
    }
}

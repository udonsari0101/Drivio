using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using FspNotifyInfo = Fsp.Interop.NotifyInfo;

namespace Drivio.Mount.WinFsp.Adapter;

/// <summary>
/// Receives the volume's own changes and hands them to the driver, so that Windows drops cached
/// information and file managers refresh open folders. The volume's thread only queues; a pump sends.
/// </summary>
internal sealed class ChangeNotifier : IVolumeChangeSink, IAsyncDisposable
{
    private const uint LockWaitMilliseconds = 250;
    private const int MaxAttempts = 40;

    private readonly VolumeAdapter _adapter;
    private readonly ILogger _logger;
    private readonly Channel<IReadOnlyList<VolumeChange>> _queue =
        Channel.CreateUnbounded<IReadOnlyList<VolumeChange>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private long _sentBatches;
    private long _droppedBatches;

    /// <summary>Starts the pump.</summary>
    /// <param name="adapter">The adapter that owns the driver connection.</param>
    /// <param name="logger">The logger.</param>
    public ChangeNotifier(VolumeAdapter adapter, ILogger logger)
    {
        _adapter = adapter;
        _logger = logger;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Batches handed to the driver.</summary>
    public long SentBatches => Interlocked.Read(ref _sentBatches);

    /// <summary>Batches that could not be delivered.</summary>
    public long DroppedBatches => Interlocked.Read(ref _droppedBatches);

    /// <summary>Raised after a batch was handed to the driver (tests and diagnostics).</summary>
    public event Action<IReadOnlyList<VolumeChange>>? BatchSent;

    /// <inheritdoc/>
    public void OnVolumeChanged(IReadOnlyList<VolumeChange> changes)
    {
        if (changes is null || changes.Count == 0)
            return;
        if (!_queue.Writer.TryWrite(changes))
            Interlocked.Increment(ref _droppedBatches);
    }

    /// <summary>Converts one record to the driver's form; paths beyond the driver's limit fall back to the nearest ancestor that fits.</summary>
    /// <param name="change">The record.</param>
    /// <returns>The driver record.</returns>
    internal static FspNotifyInfo ToDriver(VolumeChange change)
    {
        string path = change.Path;
        var action = change.Action;
        var filter = change.Filter;
        if (path.Length > EngineLimits.MaxChangeNotificationPathLength)
        {
            while (path.Length > EngineLimits.MaxChangeNotificationPathLength)
                path = VfsPath.GetParent(path) ?? VfsPath.Root;
            action = ChangeAction.Modified;
            filter = ChangeFilter.Size | ChangeFilter.LastWrite | ChangeFilter.Attributes;
        }

        return new FspNotifyInfo
        {
            FileName = path,
            Action = (Fsp.Interop.NotifyAction)(int)action,
            Filter = (Fsp.Interop.NotifyFilter)(int)filter,
        };
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out IReadOnlyList<VolumeChange>? batch))
                    await SendAsync(batch).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Stopped by the unmount.
        }
    }

    private async Task SendAsync(IReadOnlyList<VolumeChange> batch)
    {
        FspNotifyInfo[] records = new FspNotifyInfo[batch.Count];
        for (int i = 0; i < batch.Count; i++)
            records[i] = ToDriver(batch[i]);

        for (int attempt = 0; attempt < MaxAttempts && !_stop.IsCancellationRequested; attempt++)
        {
            int status = _adapter.Notify(records, LockWaitMilliseconds);
            if (status >= 0)
            {
                Interlocked.Increment(ref _sentBatches);
                try
                {
                    BatchSent?.Invoke(batch);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.ChangeObserverFailed(_logger, ex);
                }

                return;
            }

            if (status != NtStatusMap.ToNtStatus(VfsStatus.DeviceNotReady) && status != StatusCantWait)
            {
                Interlocked.Increment(ref _droppedBatches);
                Log.ChangeNotificationFailed(_logger, status);
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Interlocked.Increment(ref _droppedBatches);
    }

    private const int StatusCantWait = unchecked((int)0xC00000D8);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when the pump was waiting.
        }

        _stop.Dispose();
    }
}

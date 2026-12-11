using Microsoft.Extensions.Logging;

namespace Drivio.Engine.Runtime;

/// <summary>
/// Sleep and resume notifications of Windows through a power-notification callback (no window needed).
/// </summary>
internal sealed class PowerEventSource : IPowerEventSource
{
    private readonly ILogger _logger;
    private readonly NativeMethods.DeviceNotifyCallbackRoutine _callback;
    private IntPtr _registration;
    private int _disposed;

    public PowerEventSource(ILogger<PowerEventSource> logger)
    {
        _logger = logger;
        _callback = OnPowerEvent;

        var parameters = new NativeMethods.DeviceNotifySubscribeParameters { Callback = _callback, Context = IntPtr.Zero };
        uint result = NativeMethods.PowerRegisterSuspendResumeNotification(NativeMethods.DeviceNotifyCallback, ref parameters, out _registration);
        if (result != 0)
        {
            _registration = IntPtr.Zero;
            _logger.LogWarning("Sleep and resume notifications are not available (error {Error}).", result);
        }
    }

    public event EventHandler<PowerTransition>? PowerChanged;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _registration != IntPtr.Zero)
        {
            NativeMethods.PowerUnregisterSuspendResumeNotification(_registration);
            _registration = IntPtr.Zero;
        }

        GC.KeepAlive(_callback);
    }

    private uint OnPowerEvent(IntPtr context, uint type, IntPtr setting)
    {
        PowerTransition? transition = type switch
        {
            NativeMethods.PbtApmSuspend => PowerTransition.Suspending,
            // ResumeAutomatic is sent on every wake. ResumeSuspend follows when there is user activity.
            NativeMethods.PbtApmResumeAutomatic => PowerTransition.Resumed,
            _ => null,
        };

        if (transition is { } value && Volatile.Read(ref _disposed) == 0)
        {
            // The callback runs on a system thread that must not be held up.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    PowerChanged?.Invoke(this, value);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogError(exception, "A power event handler failed.");
                }
            });
        }

        return 0;
    }
}

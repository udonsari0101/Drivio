using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Drivio.Engine.Runtime;

/// <summary>
/// Receives the end of the Windows session in a process without windows: a hidden top-level window on a
/// thread of its own answers the end-session messages. When Windows asks whether the session may end and
/// the engine still has changes to upload, a shutdown-block reason is registered so that Windows shows why
/// the engine holds the end of the session; when the session really ends the engine is shut down (saving
/// what it can within the allowance) before the window answers.
/// </summary>
internal sealed class SessionEndWatcher : IDisposable
{
    private const string ClassName = "Drivio.Engine.SessionEnd";
    private readonly Func<bool> _hasPendingWork;
    private readonly Func<TimeSpan, Task> _endSession;
    private readonly Func<string> _blockReason;
    private readonly TimeSpan _allowance;
    private readonly ILogger _logger;
    private readonly NativeMethods.WindowProcedure _procedure;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private IntPtr _window;
    private bool _blocking;
    private int _disposed;

    /// <param name="hasPendingWork">Tells whether the engine has changes that are not uploaded yet.</param>
    /// <param name="endSession">Shuts the engine down for the end of the session; gets the allowance.</param>
    /// <param name="blockReason">The text Windows shows while the engine holds the end of the session.</param>
    /// <param name="allowance">The longest time the engine holds the end of the session.</param>
    /// <param name="logger">The logger.</param>
    public SessionEndWatcher(Func<bool> hasPendingWork, Func<TimeSpan, Task> endSession, Func<string> blockReason, TimeSpan allowance, ILogger logger)
    {
        _hasPendingWork = hasPendingWork;
        _endSession = endSession;
        _blockReason = blockReason;
        _allowance = allowance;
        _logger = logger;
        _procedure = WindowProcedure;
        _thread = new Thread(Run) { IsBackground = true, Name = "Drivio session end" };
        _thread.Start();
        _ready.Task.Wait(TimeSpan.FromSeconds(10));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IntPtr window = Volatile.Read(ref _window);
        if (window != IntPtr.Zero)
        {
            NativeMethods.PostMessage(window, NativeMethods.WmClose, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(TimeSpan.FromSeconds(5));
        }

        GC.KeepAlive(_procedure);
    }

    private void Run()
    {
        IntPtr instance = NativeMethods.GetModuleHandle(null);
        string className = ClassName + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "." + Environment.CurrentManagedThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var windowClass = new NativeMethods.WindowClassEx
        {
            Size = (uint)Marshal.SizeOf<NativeMethods.WindowClassEx>(),
            WindowProcedure = Marshal.GetFunctionPointerForDelegate(_procedure),
            Instance = instance,
            ClassName = className,
        };

        if (NativeMethods.RegisterClassEx(ref windowClass) == 0)
        {
            _logger.LogWarning("The session-end window class could not be registered (error {Error}).", Marshal.GetLastWin32Error());
            _ready.TrySetResult();
            return;
        }

        try
        {
            // A hidden top-level window: message-only windows do not receive the end-session broadcast.
            IntPtr window = NativeMethods.CreateWindowEx(0, className, "Drivio", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (window == IntPtr.Zero)
            {
                _logger.LogWarning("The session-end window could not be created (error {Error}).", Marshal.GetLastWin32Error());
                _ready.TrySetResult();
                return;
            }

            Volatile.Write(ref _window, window);
            _ready.TrySetResult();

            while (NativeMethods.GetMessage(out NativeMethods.Message message, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(ref message);
                NativeMethods.DispatchMessage(ref message);
            }
        }
        finally
        {
            NativeMethods.UnregisterClass(className, instance);
            _ready.TrySetResult();
        }
    }

    private IntPtr WindowProcedure(IntPtr window, int message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (message)
            {
                case NativeMethods.WmQueryEndSession:
                    if (!_blocking && _hasPendingWork())
                    {
                        _blocking = NativeMethods.ShutdownBlockReasonCreate(window, _blockReason());
                    }

                    return new IntPtr(1);

                case NativeMethods.WmEndSession:
                    if (wParam != IntPtr.Zero)
                    {
                        _logger.LogInformation("The Windows session is ending; the engine stops.");
                        try
                        {
                            // Windows waits for this answer while the block reason is shown.
                            _endSession(_allowance).Wait(_allowance + TimeSpan.FromSeconds(30));
                        }
                        catch (AggregateException exception)
                        {
                            _logger.LogError(exception, "The engine did not stop cleanly at the end of the session.");
                        }
                    }

                    if (_blocking)
                    {
                        NativeMethods.ShutdownBlockReasonDestroy(window);
                        _blocking = false;
                    }

                    return IntPtr.Zero;

                case NativeMethods.WmClose:
                    NativeMethods.DestroyWindow(window);
                    return IntPtr.Zero;

                case NativeMethods.WmDestroy:
                    NativeMethods.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The session-end window failed to handle message {Message}.", message);
        }

        return NativeMethods.DefWindowProc(window, message, wParam, lParam);
    }
}

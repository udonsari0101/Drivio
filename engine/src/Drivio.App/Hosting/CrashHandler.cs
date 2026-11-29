using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Drivio.App.Interop;
using Drivio.Core.Hosting;

namespace Drivio.App.Hosting;

/// <summary>How the user is told about an unexpected error.</summary>
internal interface ICrashNotifier
{
    /// <summary>Tells the user that an error occurred and the application keeps running. Called on the user-interface thread.</summary>
    /// <param name="exception">The error.</param>
    void ShowRecoverable(Exception exception);

    /// <summary>Tells the user that the window has to close. Called on any thread, possibly while the process is going down.</summary>
    /// <param name="exception">The error.</param>
    void ShowFatal(Exception exception);
}

/// <summary>
/// Catches unhandled exceptions at the three levels a WPF process has - the user-interface thread's
/// dispatcher, tasks whose failure nobody observed, and any other thread (the application domain) - logs
/// them, tells the user, and writes a crash dump when the process cannot continue.
/// </summary>
/// <remarks>
/// <para><b>Dispatcher.</b> An exception in a command or an event handler is logged, the user sees a notice
/// in the window, and the application keeps running (UIS-009). When such errors repeat quickly
/// (<see cref="MaxRecoverableErrors"/> within <see cref="RecoverableWindow"/>) the state is presumed broken and
/// the error is treated as fatal. In a self-test run every dispatcher error fails the run instead.</para>
/// <para><b>Unobserved tasks.</b> Logged and marked observed; nothing is shown.</para>
/// <para><b>Application domain.</b> The process is going down: the error is logged, a mini dump is written to
/// the dumps folder (at most <see cref="AppPathLayout.RetainedCrashDumps"/> are kept), the user sees a plain
/// message box, and the log is flushed. The drives are not affected: they belong to the engine process.</para>
/// </remarks>
internal sealed class CrashHandler
{
    /// <summary>Errors on the dispatcher within <see cref="RecoverableWindow"/> that are still treated as recoverable: 5.</summary>
    public const int MaxRecoverableErrors = 5;

    /// <summary>The window in which repeated dispatcher errors are counted: 10 seconds.</summary>
    public static readonly TimeSpan RecoverableWindow = TimeSpan.FromSeconds(10);

    private const int MiniDumpWithThreadInfo = 0x00001000;
    private const int MiniDumpWithIndirectlyReferencedMemory = 0x00000040;

    private readonly ILogger _logger;
    private readonly IAppPaths _paths;
    private readonly TimeProvider _time;
    private readonly Queue<DateTimeOffset> _recentErrors = new();
    private int _fatalShown;

    /// <summary>Creates the handler.</summary>
    /// <param name="logger">Where errors are logged.</param>
    /// <param name="paths">Where dumps are written.</param>
    /// <param name="timeProvider">The clock.</param>
    public CrashHandler(ILogger logger, IAppPaths paths, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _logger = logger;
        _paths = paths;
        _time = timeProvider;
    }

    /// <summary>Who tells the user; set once the user interface can show something. <see langword="null"/> logs only.</summary>
    public ICrashNotifier? Notifier { get; set; }

    /// <summary>True in a self-test run: dispatcher errors fail the run.</summary>
    public bool IsSelfTest { get; set; }

    /// <summary>Raised on the dispatcher thread when an error has failed a self-test run.</summary>
    public event EventHandler<Exception>? SelfTestFailed;

    /// <summary>The number of dispatcher errors seen since start.</summary>
    public int DispatcherErrorCount { get; private set; }

    /// <summary>Installs the process-wide handlers (application domain and unobserved tasks).</summary>
    public void InstallProcessHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>Installs the handler of the user-interface thread's dispatcher.</summary>
    /// <param name="dispatcher">The dispatcher.</param>
    public void Attach(Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.UnhandledException += OnDispatcherUnhandledException;
    }

    /// <summary>Decides what a dispatcher error means and acts on it.</summary>
    /// <param name="exception">The error.</param>
    /// <returns><see langword="true"/> when the application keeps running; <see langword="false"/> when the error was treated as fatal.</returns>
    internal bool HandleDispatcherError(Exception exception)
    {
        DispatcherErrorCount++;
        _logger.LogError(exception, "Unhandled exception on the user-interface thread.");

        if (IsSelfTest)
        {
            SelfTestFailed?.Invoke(this, exception);
            return true;
        }

        DateTimeOffset now = _time.GetUtcNow();
        _recentErrors.Enqueue(now);
        while (_recentErrors.Count > 0 && now - _recentErrors.Peek() > RecoverableWindow)
        {
            _recentErrors.Dequeue();
        }

        if (_recentErrors.Count > MaxRecoverableErrors)
        {
            _logger.LogCritical("{Count} errors within {Window}; the window closes.", _recentErrors.Count, RecoverableWindow);
            ReportFatal(exception, writeDump: false);
            return false;
        }

        try
        {
            Notifier?.ShowRecoverable(exception);
        }
        catch (Exception notifyError) when (notifyError is not OutOfMemoryException)
        {
            _logger.LogError(notifyError, "The error notice could not be shown.");
        }

        return true;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        bool keepRunning = HandleDispatcherError(e.Exception);
        e.Handled = true;
        if (!keepRunning)
        {
            System.Windows.Application.Current?.Shutdown(ExitCodes.Crashed);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger.LogError(e.Exception, "A task failed and nobody observed its failure.");
        e.SetObserved();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Exception exception = e.ExceptionObject as Exception ?? new InvalidOperationException(Convert.ToString(e.ExceptionObject, System.Globalization.CultureInfo.InvariantCulture));
        _logger.LogCritical(exception, "Unhandled exception; the process ends (terminating: {Terminating}).", e.IsTerminating);
        ReportFatal(exception, writeDump: e.IsTerminating);
        Serilog.Log.CloseAndFlush();
    }

    private void ReportFatal(Exception exception, bool writeDump)
    {
        if (Interlocked.Exchange(ref _fatalShown, 1) != 0)
        {
            return;
        }

        if (writeDump)
        {
            TryWriteDump();
        }

        try
        {
            Notifier?.ShowFatal(exception);
        }
        catch (Exception notifyError) when (notifyError is not OutOfMemoryException)
        {
            _logger.LogError(notifyError, "The crash notice could not be shown.");
        }
    }

    private void TryWriteDump()
    {
        try
        {
            Directory.CreateDirectory(_paths.CrashDumpsDirectory);
            string file = _paths.GetCrashDumpFile(ProcessRole.App, _time.GetUtcNow(), Environment.ProcessId);
            using (Process self = Process.GetCurrentProcess())
            using (FileStream stream = new(file, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                bool written = NativeMethods.MiniDumpWriteDump(
                    self.Handle, self.Id, stream.SafeFileHandle, MiniDumpWithThreadInfo | MiniDumpWithIndirectlyReferencedMemory,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                _logger.LogInformation("Crash dump {Result}: {File}", written ? "written" : "not written", file);
            }

            PruneDumps();
        }
        catch (Exception dumpError) when (dumpError is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(dumpError, "No crash dump could be written.");
        }
    }

    private void PruneDumps()
    {
        string prefix = AppPathLayout.FileNamePrefix + AppPathLayout.GetRoleName(ProcessRole.App) + "-";
        FileInfo[] dumps = new DirectoryInfo(_paths.CrashDumpsDirectory)
            .GetFiles(prefix + "*" + AppPathLayout.CrashDumpExtension)
            .OrderByDescending(file => file.CreationTimeUtc)
            .ToArray();
        foreach (FileInfo old in dumps.Skip(AppPathLayout.RetainedCrashDumps))
        {
            old.Delete();
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Drivio.Core.FileSystem;
using Drivio.Service.Interop;
using Drivio.Service.Security;

namespace Drivio.Service.Installation;

/// <summary>The fixed names of the service.</summary>
public static class ServiceNames
{
    /// <summary>The service's key name in the service control manager.</summary>
    public const string ServiceName = "DrivioService";

    /// <summary>The name shown in the services list.</summary>
    public const string DisplayName = "Drivio Service";

    /// <summary>The description shown in the services list.</summary>
    public const string Description =
        "Hosts the public Drivio drives, connects them when Windows starts and defines drive letters for elevated programs. Optional.";

    /// <summary>
    /// The event-log source earlier builds registered for the service. The service has no event-log source
    /// (SVC-011): it is never created, and uninstall removes it when an earlier build left it.
    /// </summary>
    public const string EventSource = "Drivio Service";

    /// <summary>The event log that source belonged to.</summary>
    public const string EventLogName = "Application";
}

/// <summary>Where an installed service stands.</summary>
public enum ServiceInstallState
{
    /// <summary>The service is not registered.</summary>
    NotInstalled = 0,

    /// <summary>Registered and not running.</summary>
    Stopped = 1,

    /// <summary>Starting.</summary>
    StartPending = 2,

    /// <summary>Stopping.</summary>
    StopPending = 3,

    /// <summary>Running.</summary>
    Running = 4,

    /// <summary>Paused, continuing or pausing: not used by this service.</summary>
    Other = 5,
}

/// <summary>Everything that is registered with Windows when the service is installed.</summary>
public sealed record ServiceInstallPlan
{
    /// <summary>The service's key name.</summary>
    public string ServiceName { get; init; } = ServiceNames.ServiceName;

    /// <summary>The displayed name.</summary>
    public string DisplayName { get; init; } = ServiceNames.DisplayName;

    /// <summary>The description.</summary>
    public string Description { get; init; } = ServiceNames.Description;

    /// <summary>The command line the service control manager runs: the quoted executable path, no arguments.</summary>
    public required string BinaryPath { get; init; }

    /// <summary>The machine-wide data root, created with its protected descriptor at installation.</summary>
    public required string DataRoot { get; init; }

    /// <summary>
    /// How long Windows waits at shutdown for the service to save pending uploads (pre-shutdown):
    /// <see cref="EngineLimits.ShutdownFlushAllowanceMilliseconds"/>.
    /// </summary>
    public int PreshutdownTimeoutMilliseconds { get; init; } = EngineLimits.ShutdownFlushAllowanceMilliseconds;

    /// <summary>The pauses before the service control manager restarts a service that ended without a stop: one minute, twice; then it is left stopped.</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)];

    /// <summary>After how long without a failure the restart count starts again: one day.</summary>
    public TimeSpan FailureResetPeriod { get; init; } = TimeSpan.FromDays(1);

    /// <summary>The event-log source an earlier build may have registered, removed at uninstall (<see cref="ServiceNames.EventSource"/>).</summary>
    public string EventSource { get; init; } = ServiceNames.EventSource;

    /// <summary>Builds the plan for an executable.</summary>
    /// <param name="executablePath">The absolute path of the service executable.</param>
    /// <param name="dataRoot">The machine-wide data root.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="ArgumentException">A path is not absolute.</exception>
    public static ServiceInstallPlan Create(string executablePath, string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        if (!Path.IsPathFullyQualified(executablePath) || !Path.IsPathFullyQualified(dataRoot))
        {
            throw new ArgumentException("The executable and the data root need absolute paths.");
        }

        return new ServiceInstallPlan { BinaryPath = "\"" + Path.GetFullPath(executablePath) + "\"", DataRoot = Path.GetFullPath(dataRoot) };
    }
}

/// <summary>The service control manager and the other machine-wide registrations, as the installer uses them.</summary>
public interface IServiceControlManager
{
    /// <summary>True when the process runs with administrator rights.</summary>
    bool IsElevated { get; }

    /// <summary>Tells where a service stands.</summary>
    /// <param name="serviceName">The service.</param>
    /// <returns>The state.</returns>
    ServiceInstallState Query(string serviceName);

    /// <summary>Registers the service: own process, automatic start, Local System, normal error control.</summary>
    /// <param name="plan">The plan.</param>
    void Create(ServiceInstallPlan plan);

    /// <summary>Sets description, failure actions, pre-shutdown time-out and the service's own security identifier.</summary>
    /// <param name="plan">The plan.</param>
    void Configure(ServiceInstallPlan plan);

    /// <summary>Removes the registration (the service must be stopped).</summary>
    /// <param name="serviceName">The service.</param>
    void Delete(string serviceName);

    /// <summary>Asks the service to start.</summary>
    /// <param name="serviceName">The service.</param>
    void Start(string serviceName);

    /// <summary>Asks the service to stop.</summary>
    /// <param name="serviceName">The service.</param>
    void Stop(string serviceName);

    /// <summary>Waits until a service reaches a state.</summary>
    /// <param name="serviceName">The service.</param>
    /// <param name="state">The state.</param>
    /// <param name="timeout">The longest wait.</param>
    /// <returns>True when the state was reached.</returns>
    bool WaitFor(string serviceName, ServiceInstallState state, TimeSpan timeout);

    /// <summary>Removes the event-log source when it exists.</summary>
    /// <param name="source">The source.</param>
    void RemoveEventSource(string source);

    /// <summary>Creates the data root with its protected descriptor, or applies the descriptor to it.</summary>
    /// <param name="path">The folder.</param>
    void SecureDataRoot(string path);

    /// <summary>Deletes the data root with everything in it.</summary>
    /// <param name="path">The folder.</param>
    void DeleteDataRoot(string path);
}

/// <summary>
/// The command-line modes that manage the service: install, uninstall, start, stop and status. Each needs
/// administrator rights except status; nothing is done without them.
/// </summary>
/// <remarks>Install is idempotent: an existing registration is reconfigured. Uninstall stops the service first.</remarks>
public sealed class ServiceInstaller
{
    /// <summary>The exit code of a successful run.</summary>
    public const int Success = 0;

    /// <summary>The exit code of a failure.</summary>
    public const int Failure = 1;

    /// <summary>The exit code when administrator rights are missing (the Win32 "access denied").</summary>
    public const int AccessDenied = 5;

    /// <summary>The exit code of "the service is not installed" (the Win32 code).</summary>
    public const int NotInstalled = NativeMethods.ErrorServiceDoesNotExist;

    private static readonly TimeSpan StateWait = TimeSpan.FromSeconds(90);

    private readonly IServiceControlManager _scm;
    private readonly TextWriter _output;

    /// <summary>Creates the installer.</summary>
    /// <param name="scm">The service control manager.</param>
    /// <param name="output">Where messages go.</param>
    public ServiceInstaller(IServiceControlManager scm, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(scm);
        ArgumentNullException.ThrowIfNull(output);
        _scm = scm;
        _output = output;
    }

    /// <summary>Carries out a management mode.</summary>
    /// <param name="commandLine">The command line; its mode is install, uninstall, start, stop or status.</param>
    /// <param name="plan">What to register.</param>
    /// <returns>The process exit code.</returns>
    public int Execute(ServiceCommandLine commandLine, ServiceInstallPlan plan)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(plan);
        if (commandLine.Mode == ServiceCommandMode.Status)
        {
            return Status(plan);
        }

        if (!_scm.IsElevated)
        {
            _output.WriteLine("This needs administrator rights. Run it from an elevated command prompt.");
            return AccessDenied;
        }

        try
        {
            return commandLine.Mode switch
            {
                ServiceCommandMode.Install => Install(plan, commandLine.StartAfterInstall),
                ServiceCommandMode.Uninstall => Uninstall(plan, commandLine.Purge),
                ServiceCommandMode.Start => Start(plan),
                ServiceCommandMode.Stop => Stop(plan),
                _ => throw new ArgumentException("Not a management mode.", nameof(commandLine)),
            };
        }
        catch (Win32Exception exception)
        {
            _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Windows refused: {exception.Message} ({exception.NativeErrorCode})."));
            return exception.NativeErrorCode == AccessDenied ? AccessDenied : Failure;
        }
    }

    private int Status(ServiceInstallPlan plan)
    {
        ServiceInstallState state = _scm.Query(plan.ServiceName);
        _output.WriteLine(state switch
        {
            ServiceInstallState.NotInstalled => "The service is not installed.",
            ServiceInstallState.Running => "The service is running.",
            ServiceInstallState.Stopped => "The service is installed and stopped.",
            _ => "The service is installed: " + state + ".",
        });
        return state switch
        {
            ServiceInstallState.NotInstalled => NotInstalled,
            ServiceInstallState.Running => Success,
            _ => Failure,
        };
    }

    private int Install(ServiceInstallPlan plan, bool start)
    {
        _scm.SecureDataRoot(plan.DataRoot);

        // No event-log source is created (SVC-011: the service writes its file log only). Uninstall still removes a
        // source an earlier build created.
        if (_scm.Query(plan.ServiceName) == ServiceInstallState.NotInstalled)
        {
            _scm.Create(plan);
            _output.WriteLine("The service was installed.");
        }
        else
        {
            _output.WriteLine("The service was installed already; its settings were renewed.");
        }

        _scm.Configure(plan);
        return start ? Start(plan) : Success;
    }

    private int Uninstall(ServiceInstallPlan plan, bool purge)
    {
        ServiceInstallState state = _scm.Query(plan.ServiceName);
        if (state != ServiceInstallState.NotInstalled)
        {
            if (state != ServiceInstallState.Stopped)
            {
                int stopped = Stop(plan);
                if (stopped != Success)
                {
                    return stopped;
                }
            }

            _scm.Delete(plan.ServiceName);
            _output.WriteLine("The service was removed.");
        }
        else
        {
            _output.WriteLine("The service is not installed.");
        }

        _scm.RemoveEventSource(plan.EventSource);
        if (purge)
        {
            _scm.DeleteDataRoot(plan.DataRoot);
            _output.WriteLine("The service's data was deleted.");
        }

        return Success;
    }

    private int Start(ServiceInstallPlan plan)
    {
        switch (_scm.Query(plan.ServiceName))
        {
            case ServiceInstallState.NotInstalled:
                _output.WriteLine("The service is not installed.");
                return NotInstalled;
            case ServiceInstallState.Running:
                _output.WriteLine("The service is running already.");
                return Success;
        }

        _scm.Start(plan.ServiceName);
        if (!_scm.WaitFor(plan.ServiceName, ServiceInstallState.Running, StateWait))
        {
            _output.WriteLine("The service did not report that it runs.");
            return Failure;
        }

        _output.WriteLine("The service is running.");
        return Success;
    }

    private int Stop(ServiceInstallPlan plan)
    {
        switch (_scm.Query(plan.ServiceName))
        {
            case ServiceInstallState.NotInstalled:
                _output.WriteLine("The service is not installed.");
                return NotInstalled;
            case ServiceInstallState.Stopped:
                _output.WriteLine("The service is stopped already.");
                return Success;
        }

        _scm.Stop(plan.ServiceName);
        if (!_scm.WaitFor(plan.ServiceName, ServiceInstallState.Stopped, StateWait))
        {
            _output.WriteLine("The service did not stop in time.");
            return Failure;
        }

        _output.WriteLine("The service is stopped.");
        return Success;
    }
}

/// <summary>The real service control manager. Used only by the management modes of the executable.</summary>
[SupportedOSPlatform("windows")]
public sealed class Win32ServiceControlManager : IServiceControlManager
{
    private const uint ServiceStopped = 1;
    private const uint ServiceStartPending = 2;
    private const uint ServiceStopPending = 3;
    private const uint ServiceRunning = 4;

    /// <inheritdoc />
    public bool IsElevated
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <inheritdoc />
    public ServiceInstallState Query(string serviceName)
    {
        using Handle manager = OpenManager(NativeMethods.ScManagerConnect);
        IntPtr service = NativeMethods.OpenService(manager.Value, serviceName, NativeMethods.ServiceQueryStatus);
        if (service == IntPtr.Zero)
        {
            int error = Marshal.GetLastPInvokeError();
            return error == NativeMethods.ErrorServiceDoesNotExist ? ServiceInstallState.NotInstalled : throw new Win32Exception(error);
        }

        using var handle = new Handle(service);
        if (!NativeMethods.QueryServiceStatusEx(handle.Value, NativeMethods.ScStatusProcessInfo, out NativeMethods.ServiceStatusProcess status,
                Marshal.SizeOf<NativeMethods.ServiceStatusProcess>(), out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return status.CurrentState switch
        {
            ServiceStopped => ServiceInstallState.Stopped,
            ServiceStartPending => ServiceInstallState.StartPending,
            ServiceStopPending => ServiceInstallState.StopPending,
            ServiceRunning => ServiceInstallState.Running,
            _ => ServiceInstallState.Other,
        };
    }

    /// <inheritdoc />
    public void Create(ServiceInstallPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using Handle manager = OpenManager(NativeMethods.ScManagerConnect | NativeMethods.ScManagerCreateService);
        IntPtr service = NativeMethods.CreateService(
            manager.Value, plan.ServiceName, plan.DisplayName, NativeMethods.ServiceAllAccess, NativeMethods.ServiceWin32OwnProcess,
            NativeMethods.ServiceAutoStart, NativeMethods.ServiceErrorNormal, plan.BinaryPath, null, IntPtr.Zero, null, null, null);
        if (service == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        NativeMethods.CloseServiceHandle(service);
    }

    /// <inheritdoc />
    public void Configure(ServiceInstallPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using Handle manager = OpenManager(NativeMethods.ScManagerConnect);
        using Handle service = OpenService(manager, plan.ServiceName, NativeMethods.ServiceChangeConfig | NativeMethods.ServiceStart);

        IntPtr description = Marshal.StringToHGlobalUni(plan.Description);
        IntPtr descriptionInfo = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(descriptionInfo, description);
            Check(NativeMethods.ChangeServiceConfig2(service.Value, NativeMethods.ServiceConfigDescription, descriptionInfo));
        }
        finally
        {
            Marshal.FreeHGlobal(descriptionInfo);
            Marshal.FreeHGlobal(description);
        }

        IntPtr preshutdown = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(preshutdown, plan.PreshutdownTimeoutMilliseconds);
            Check(NativeMethods.ChangeServiceConfig2(service.Value, NativeMethods.ServiceConfigPreshutdownInfo, preshutdown));
        }
        finally
        {
            Marshal.FreeHGlobal(preshutdown);
        }

        IntPtr sidType = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(sidType, (int)NativeMethods.ServiceSidTypeUnrestricted);
            Check(NativeMethods.ChangeServiceConfig2(service.Value, NativeMethods.ServiceConfigServiceSidInfo, sidType));
        }
        finally
        {
            Marshal.FreeHGlobal(sidType);
        }

        int actionSize = Marshal.SizeOf<NativeMethods.ScAction>();
        IntPtr actions = Marshal.AllocHGlobal(actionSize * Math.Max(1, plan.RestartDelays.Count));
        IntPtr failure = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.ServiceFailureActions>());
        try
        {
            for (int index = 0; index < plan.RestartDelays.Count; index++)
            {
                Marshal.StructureToPtr(
                    new NativeMethods.ScAction { Type = NativeMethods.ScActionRestart, Delay = (uint)plan.RestartDelays[index].TotalMilliseconds },
                    actions + (index * actionSize),
                    fDeleteOld: false);
            }

            Marshal.StructureToPtr(
                new NativeMethods.ServiceFailureActions
                {
                    ResetPeriod = (uint)plan.FailureResetPeriod.TotalSeconds,
                    ActionCount = (uint)plan.RestartDelays.Count,
                    Actions = actions,
                },
                failure,
                fDeleteOld: false);
            Check(NativeMethods.ChangeServiceConfig2(service.Value, NativeMethods.ServiceConfigFailureActions, failure));
        }
        finally
        {
            Marshal.FreeHGlobal(failure);
            Marshal.FreeHGlobal(actions);
        }
    }

    /// <inheritdoc />
    public void Delete(string serviceName)
    {
        using Handle manager = OpenManager(NativeMethods.ScManagerConnect);
        using Handle service = OpenService(manager, serviceName, NativeMethods.Delete);
        if (!NativeMethods.DeleteService(service.Value))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != NativeMethods.ErrorServiceMarkedForDelete)
            {
                throw new Win32Exception(error);
            }
        }
    }

    /// <inheritdoc />
    public void Start(string serviceName)
    {
        using Handle manager = OpenManager(NativeMethods.ScManagerConnect);
        using Handle service = OpenService(manager, serviceName, NativeMethods.ServiceStart);
        if (!NativeMethods.StartService(service.Value, 0, IntPtr.Zero))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != NativeMethods.ErrorServiceAlreadyRunning)
            {
                throw new Win32Exception(error);
            }
        }
    }

    /// <inheritdoc />
    public void Stop(string serviceName)
    {
        using Handle manager = OpenManager(NativeMethods.ScManagerConnect);
        using Handle service = OpenService(manager, serviceName, NativeMethods.ServiceStop);
        if (!NativeMethods.ControlService(service.Value, NativeMethods.ServiceControlStop, out _))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != NativeMethods.ErrorServiceNotActive)
            {
                throw new Win32Exception(error);
            }
        }
    }

    /// <inheritdoc />
    public bool WaitFor(string serviceName, ServiceInstallState state, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (Query(serviceName) == state)
            {
                return true;
            }

            Thread.Sleep(250);
        }

        return Query(serviceName) == state;
    }

    /// <inheritdoc />
    public void RemoveEventSource(string source)
    {
        if (EventLog.SourceExists(source))
        {
            EventLog.DeleteEventSource(source);
        }
    }

    /// <inheritdoc />
    public void SecureDataRoot(string path) => new AclDataDirectoryGuard().Secure(path);

    /// <inheritdoc />
    public void DeleteDataRoot(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static Handle OpenManager(uint access)
    {
        IntPtr manager = NativeMethods.OpenSCManager(null, null, access);
        return manager == IntPtr.Zero ? throw new Win32Exception(Marshal.GetLastPInvokeError()) : new Handle(manager);
    }

    private static Handle OpenService(Handle manager, string serviceName, uint access)
    {
        IntPtr service = NativeMethods.OpenService(manager.Value, serviceName, access);
        return service == IntPtr.Zero ? throw new Win32Exception(Marshal.GetLastPInvokeError()) : new Handle(service);
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private sealed class Handle(IntPtr value) : IDisposable
    {
        public IntPtr Value { get; } = value;

        public void Dispose() => NativeMethods.CloseServiceHandle(Value);
    }
}

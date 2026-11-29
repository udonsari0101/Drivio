using System.Reflection;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Drivio.Service.Hosting;

/// <summary>Why the host is stopping, as the service control manager said; read by the hosted service when it stops.</summary>
public sealed class ServiceStopSignal
{
    private int _reason = (int)ServiceStopReason.Stop;

    /// <summary>The reason; <see cref="ServiceStopReason.Stop"/> until Windows announced a shutdown.</summary>
    public ServiceStopReason Reason => (ServiceStopReason)Volatile.Read(ref _reason);

    /// <summary>Records a reason; a pre-shutdown is not overwritten by the late shutdown notification that follows it.</summary>
    /// <param name="reason">The reason.</param>
    public void Set(ServiceStopReason reason)
    {
        if (reason == ServiceStopReason.SystemShutdown)
        {
            Interlocked.CompareExchange(ref _reason, (int)reason, (int)ServiceStopReason.Stop);
        }
        else
        {
            Volatile.Write(ref _reason, (int)reason);
        }
    }
}

/// <summary>
/// The Windows-service lifetime of the host, with what the service needs beyond start and stop: session
/// changes, sleep and resume, the pre-shutdown notification (so that pending uploads can be saved before the
/// network goes away) and extra time for the stop.
/// </summary>
/// <remarks>
/// The base class of the framework accepts no pre-shutdown notification. The service asks for it by adding the
/// "accept pre-shutdown" flag to the controls the base class reports, before the service starts; the
/// notification then arrives as custom command 15. When the framework does not expose the field (a future
/// runtime), the service falls back to the late shutdown notification and logs that.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class DrivioServiceLifetime : WindowsServiceLifetime
{
    /// <summary>The control code of the pre-shutdown notification.</summary>
    public const int PreshutdownControl = 0x0F;

    /// <summary>The flag that makes the service control manager send the pre-shutdown notification.</summary>
    public const int AcceptPreshutdown = 0x100;

    private readonly ServiceRuntime _runtime;
    private readonly ServiceStopSignal _signal;
    private readonly IHostApplicationLifetime _application;
    private readonly ILogger _logger;

    /// <summary>Creates the lifetime.</summary>
    /// <param name="environment">The host environment.</param>
    /// <param name="application">The application lifetime.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="hostOptions">The host options.</param>
    /// <param name="serviceOptions">The service options (name).</param>
    /// <param name="runtime">The service.</param>
    /// <param name="signal">Where the stop reason is recorded.</param>
    public DrivioServiceLifetime(
        IHostEnvironment environment,
        IHostApplicationLifetime application,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> hostOptions,
        IOptions<WindowsServiceLifetimeOptions> serviceOptions,
        ServiceRuntime runtime,
        ServiceStopSignal signal)
        : base(environment, application, loggerFactory, hostOptions, serviceOptions)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(signal);
        _runtime = runtime;
        _signal = signal;
        _application = application;
        _logger = loggerFactory.CreateLogger<DrivioServiceLifetime>();
        CanHandleSessionChangeEvent = true;
        CanHandlePowerEvent = true;
        CanShutdown = true;
        PreshutdownAccepted = TryAcceptPreshutdown(this);
    }

    /// <summary>True when the service receives the pre-shutdown notification.</summary>
    public bool PreshutdownAccepted { get; }

    /// <summary>Adds the "accept pre-shutdown" flag to the controls a service reports.</summary>
    /// <param name="service">The service, before it starts.</param>
    /// <returns>True when the flag could be added.</returns>
    public static bool TryAcceptPreshutdown(ServiceBase service)
    {
        ArgumentNullException.ThrowIfNull(service);
        FieldInfo? accepted = typeof(ServiceBase).GetField("_acceptedCommands", BindingFlags.Instance | BindingFlags.NonPublic);
        if (accepted?.FieldType != typeof(int))
        {
            return false;
        }

        accepted.SetValue(service, (int)accepted.GetValue(service)! | AcceptPreshutdown);
        return true;
    }

    /// <inheritdoc />
    protected override void OnStart(string[] args)
    {
        if (!PreshutdownAccepted)
        {
            _logger.LogWarning("The service cannot ask for the pre-shutdown notification; at shutdown pending uploads get only a short time.");
        }

        base.OnStart(args);
    }

    /// <inheritdoc />
    protected override void OnStop()
    {
        _signal.Set(ServiceStopReason.Stop);
        RequestAdditionalTime((int)(_runtime.Options.StopFlushAllowance + TimeSpan.FromSeconds(30)).TotalMilliseconds);
        base.OnStop();
    }

    /// <inheritdoc />
    protected override void OnShutdown()
    {
        _signal.Set(ServiceStopReason.SystemShutdown);
        base.OnShutdown();
    }

    /// <inheritdoc />
    protected override void OnCustomCommand(int command)
    {
        if (command == PreshutdownControl)
        {
            _logger.LogInformation("Windows announced its shutdown; the service saves pending uploads and stops.");
            _signal.Set(ServiceStopReason.Preshutdown);
            _application.StopApplication();
            return;
        }

        base.OnCustomCommand(command);
    }

    /// <inheritdoc />
    protected override void OnSessionChange(SessionChangeDescription changeDescription)
    {
        try
        {
            _runtime.OnSessionChange((SessionChangeKind)(int)changeDescription.Reason, changeDescription.SessionId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A session change could not be handled.");
        }

        base.OnSessionChange(changeDescription);
    }

    /// <inheritdoc />
    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        try
        {
            switch (powerStatus)
            {
                case PowerBroadcastStatus.Suspend:
                    _runtime.OnPowerChange(resumed: false);
                    break;
                case PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeCritical:
                    _runtime.OnPowerChange(resumed: true);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A power event could not be handled.");
        }

        return true;
    }
}

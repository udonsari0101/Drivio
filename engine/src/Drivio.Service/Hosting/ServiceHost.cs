using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Drivio.Core.Hosting;
using Drivio.Engine.ServiceBridge;
using Drivio.Service.Drives;
using Drivio.Service.Installation;
using Drivio.Service.Security;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Drivio.Service.Hosting;

/// <summary>Runs the <see cref="ServiceRuntime"/> as a hosted service of the generic host.</summary>
public sealed class ServiceHostedService : IHostedService
{
    private readonly ServiceRuntime _runtime;
    private readonly ServiceStopSignal _signal;
    private readonly IHostApplicationLifetime _application;
    private readonly ILogger<ServiceHostedService> _logger;

    /// <summary>Creates the hosted service.</summary>
    /// <param name="runtime">The service.</param>
    /// <param name="signal">The stop reason.</param>
    /// <param name="application">The application lifetime.</param>
    /// <param name="logger">The logger.</param>
    public ServiceHostedService(ServiceRuntime runtime, ServiceStopSignal signal, IHostApplicationLifetime application, ILogger<ServiceHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(logger);
        _runtime = runtime;
        _signal = signal;
        _application = application;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _runtime.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            // 1064: "an exception occurred in the service when handling the control request".
            _logger.LogCritical(exception, "The service could not start.");
            Environment.ExitCode = 1064;
            _application.StopApplication();
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => _runtime.StopAsync(_signal.Reason, cancellationToken);
}

/// <summary>Builds the host of the service executable for a run as a Windows service or in a console.</summary>
[SupportedOSPlatform("windows")]
public static class ServiceHost
{
    /// <summary>Builds the host.</summary>
    /// <param name="commandLine">The command line; mode <see cref="ServiceCommandMode.Run"/> or <see cref="ServiceCommandMode.Console"/>.</param>
    /// <param name="parts">Builds the service's parts from the host's logger factory (tests); <see langword="null"/> for the real parts.</param>
    /// <returns>The host; the caller runs and disposes it.</returns>
    public static IHost Build(ServiceCommandLine commandLine, Func<ILoggerFactory, ServiceRuntimeParts>? parts = null)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        bool asService = commandLine.Mode == ServiceCommandMode.Run;
        string dataRoot = commandLine.DataRoot ?? ServiceDataLayout.DefaultRoot();
        var layout = new ServiceDataLayout(dataRoot);
        var options = new ServiceRuntimeOptions
        {
            DataRoot = layout.Root,
            RunsAsService = asService,
            ConnectAtBoot = commandLine.ConnectAtBoot,
            Channel = new Channel.ServiceChannelOptions { PipeName = commandLine.PipeName ?? InstanceNames.ServicePipe },
        };

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [],
            ApplicationName = "Drivio.Service",
            ContentRootPath = AppContext.BaseDirectory,
        });

        // The data root is protected before anything (the log first of all) is created below it.
        IDataDirectoryGuard guard = commandLine.DataRoot is null ? new AclDataDirectoryGuard() : new PlainDataDirectoryGuard();
        guard.Secure(layout.Root);
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(commandLine.LogLevel ?? LogLevel.Information);
        Directory.CreateDirectory(layout.LogsDirectory);
        Logger file = ServiceLogging.CreateFileLogger(layout.LogFileTemplate, commandLine.LogLevel ?? LogLevel.Information, console: !asService);
        builder.Logging.AddSerilog(file, dispose: true);
        if (asService)
        {
            builder.Services.AddWindowsService(service => service.ServiceName = ServiceNames.ServiceName);
            builder.Services.AddSingleton<IHostLifetime, DrivioServiceLifetime>();
        }

        // The service writes its file log only: no event-log source (SVC-011). The Windows-service lifetime adds
        // an event-log provider of its own, which would create a source at the first warning.
        RemoveEventLogLogging(builder.Services);

        builder.Services.Configure<HostOptions>(host =>
        {
            host.ShutdownTimeout = options.PreshutdownFlushAllowance + TimeSpan.FromSeconds(30);
            host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<ServiceStopSignal>();
        builder.Services.AddSingleton(provider =>
        {
            ILoggerFactory loggers = provider.GetRequiredService<ILoggerFactory>();
            ServiceRuntimeParts built = parts?.Invoke(loggers) ?? new ServiceRuntimeParts
            {
                LoggerFactory = loggers,
                DriverMounter = ServiceEngineComposition.CreateDefaultMounter(loggers, layout.RuntimeDirectory),
                DataGuard = guard,
            };
            return new ServiceRuntime(options, built);
        });
        builder.Services.AddHostedService<ServiceHostedService>();
        return builder.Build();
    }

    /// <summary>Removes every event-log logger provider from a service collection (SVC-011: the service has no event-log source).</summary>
    /// <param name="services">The services of the host being built.</param>
    internal static void RemoveEventLogLogging(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        for (int index = services.Count - 1; index >= 0; index--)
        {
            ServiceDescriptor descriptor = services[index];
            if (descriptor.ServiceType == typeof(ILoggerProvider)
                && (descriptor.ImplementationType == typeof(EventLogLoggerProvider) || descriptor.ImplementationInstance is EventLogLoggerProvider))
            {
                services.RemoveAt(index);
            }
        }
    }
}

/// <summary>The service's log: one rolling file per day below the data root, and the console in a console run.</summary>
public static class ServiceLogging
{
    private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    /// <summary>The largest size of one log file: 10 MB.</summary>
    public const long MaxFileBytes = 10L * 1024 * 1024;

    /// <summary>The number of log files kept: 14.</summary>
    public const int RetainedFiles = 14;

    /// <summary>Creates the logger.</summary>
    /// <param name="pathTemplate">The file template (<see cref="ServiceDataLayout.LogFileTemplate"/>).</param>
    /// <param name="level">The lowest level written.</param>
    /// <param name="console">True to write to the console as well.</param>
    /// <returns>The logger; the caller disposes it.</returns>
    public static Logger CreateFileLogger(string pathTemplate, LogLevel level, bool console)
    {
        ArgumentException.ThrowIfNullOrEmpty(pathTemplate);
        LoggerConfiguration configuration = new LoggerConfiguration()
            .MinimumLevel.Is(ToSerilog(level))
            .Enrich.With(new SecretMaskingEnricher())
            .Enrich.WithProperty("ProcessId", Environment.ProcessId)
            .WriteTo.File(
                pathTemplate,
                outputTemplate: Template,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: MaxFileBytes,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: RetainedFiles,
                shared: false,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture);
        if (console)
        {
            configuration = configuration.WriteTo.Sink(new ConsoleSink());
        }

        return configuration.CreateLogger();
    }

    private static LogEventLevel ToSerilog(LogLevel level) => level switch
    {
        LogLevel.Trace or LogLevel.Debug => LogEventLevel.Debug,
        LogLevel.Warning => LogEventLevel.Warning,
        LogLevel.Error or LogLevel.Critical => LogEventLevel.Error,
        _ => LogEventLevel.Information,
    };

    /// <summary>Replaces the value of every property whose name names a secret.</summary>
    private sealed class SecretMaskingEnricher : ILogEventEnricher
    {
        private static readonly string[] SecretWords = ["password", "secret", "token", "pin", "key", "cookie", "credential", "passphrase"];

        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
        {
            foreach (KeyValuePair<string, LogEventPropertyValue> property in logEvent.Properties.ToArray())
            {
                if (SecretWords.Any(word => property.Key.Contains(word, StringComparison.OrdinalIgnoreCase)))
                {
                    logEvent.AddOrUpdateProperty(new LogEventProperty(property.Key, new ScalarValue("***")));
                }
            }
        }
    }

    /// <summary>Writes rendered lines to the console.</summary>
    private sealed class ConsoleSink : ILogEventSink
    {
        private readonly object _gate = new();

        public void Emit(LogEvent logEvent)
        {
            string line = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{logEvent.Timestamp:HH:mm:ss} [{logEvent.Level.ToString()[..3].ToUpperInvariant()}] {logEvent.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)}");
            lock (_gate)
            {
                Console.Out.WriteLine(line);
                if (logEvent.Exception is { } exception)
                {
                    Console.Out.WriteLine(exception.Message);
                }
            }
        }
    }
}

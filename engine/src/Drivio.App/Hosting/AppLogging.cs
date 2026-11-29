using System.Globalization;
using System.Text.RegularExpressions;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Drivio.App.Hosting;

/// <summary>The user-interface process's rolling log and its live settings controls.</summary>
internal static class AppLogging
{
    public const string OutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] ({ProcessId}) {SourceContext}: {Message:lj}{NewLine}{Exception}";

    public static Logger CreateLogger(IAppPaths paths, AppLogLevel level, out LoggingLevelSwitch levelSwitch,
        out AppLogControls controls)
    {
        ArgumentNullException.ThrowIfNull(paths);
        levelSwitch = new LoggingLevelSwitch(ToSerilog(level));
        controls = new AppLogControls(paths.GetLogFile(ProcessRole.App), levelSwitch);
        return new LoggerConfiguration()
            .MinimumLevel.ControlledBy(levelSwitch)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.With(controls.Redactor)
            .Enrich.WithProperty("ProcessId", Environment.ProcessId)
            .WriteTo.Sink(controls.Sink)
            .CreateLogger();
    }

    public static LogEventLevel ToSerilog(AppLogLevel level) => level switch
    {
        AppLogLevel.Debug => LogEventLevel.Debug,
        AppLogLevel.Warning => LogEventLevel.Warning,
        AppLogLevel.Error => LogEventLevel.Error,
        _ => LogEventLevel.Information,
    };
}

/// <summary>Applies the logging preferences immediately, including file rotation settings.</summary>
internal sealed class AppLogControls
{
    private readonly LoggingLevelSwitch _level;

    internal AppLogControls(string path, LoggingLevelSwitch level)
    {
        _level = level;
        Redactor = new AppLogRedactor();
        Sink = new AppRollingSink(path);
    }

    internal AppLogRedactor Redactor { get; }

    internal AppRollingSink Sink { get; }

    public void Apply(LoggingSettings settings, bool levelFixed)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!levelFixed)
            _level.MinimumLevel = AppLogging.ToSerilog(settings.Level);
        Redactor.MaskSensitiveData = settings.RedactSensitiveData;
        Sink.Configure(settings);
    }

}

/// <summary>A rolling file that can change size and retention without restarting the application.</summary>
internal sealed class AppRollingSink : ILogEventSink, IDisposable
{
    private readonly string _path;
    private readonly object _gate = new();
    private Logger _file;
    private int _sizeMegabytes = 10;
    private int _retained = 14;

    public AppRollingSink(string path)
    {
        _path = path;
        _file = Create();
    }

    public void Emit(LogEvent logEvent)
    {
        lock (_gate)
            _file.Write(logEvent);
    }

    public void Configure(LoggingSettings settings)
    {
        int size = Math.Clamp(settings.MaxFileSizeMegabytes, LoggingSettings.MinFileSizeMegabytes, LoggingSettings.MaxFileSizeLimitMegabytes);
        int retained = Math.Clamp(settings.RetainedFileCount, LoggingSettings.MinRetainedFileCount, LoggingSettings.MaxRetainedFileCount);
        lock (_gate)
        {
            if (_sizeMegabytes == size && _retained == retained)
                return;

            _sizeMegabytes = size;
            _retained = retained;
            Logger old = _file;
            _file = Create();
            old.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _file.Dispose();
    }

    private Logger Create() => new LoggerConfiguration()
        .MinimumLevel.Verbose()
        .WriteTo.File(_path,
            rollingInterval: RollingInterval.Day,
            rollOnFileSizeLimit: true,
            fileSizeLimitBytes: (long)_sizeMegabytes * 1024 * 1024,
            retainedFileCountLimit: _retained,
            shared: true,
            flushToDiskInterval: TimeSpan.FromSeconds(1),
            outputTemplate: AppLogging.OutputTemplate,
            formatProvider: CultureInfo.InvariantCulture)
        .CreateLogger();
}

/// <summary>Masks structured secret and sensitive properties in the UI log.</summary>
internal sealed partial class AppLogRedactor : ILogEventEnricher
{
    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwords", "passwd", "secret", "secrets", "token", "tokens", "pin", "key", "keys", "cookie", "cookies",
        "credential", "credentials", "passphrase", "otp",
    };

    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "hostname", "server", "account", "user", "username", "email", "address", "url", "uri", "path", "endpoint",
    };

    public bool MaskSensitiveData { get; set; } = true;

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (KeyValuePair<string, LogEventPropertyValue> property in logEvent.Properties.ToArray())
        {
            LogEventPropertyValue value = Redact(property.Key, property.Value);
            if (!ReferenceEquals(value, property.Value))
                logEvent.AddOrUpdateProperty(new LogEventProperty(property.Key, value));
        }
    }

    [GeneratedRegex(@"[A-Z]?[a-z0-9]+|[A-Z]+(?![a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    [GeneratedRegex(@"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UserInfo();

    private static bool Contains(string name, HashSet<string> words) =>
        Words().Matches(name).Any(match => words.Contains(match.Value));

    private LogEventPropertyValue Redact(string name, LogEventPropertyValue value)
    {
        if (name is "SourceContext" or "ProcessId")
            return value;

        if (Contains(name, SecretNames) || MaskSensitiveData && Contains(name, SensitiveNames))
            return new ScalarValue("***");

        switch (value)
        {
            case ScalarValue { Value: string text }:
                string cleaned = UserInfo().Replace(text, "${scheme}***@");
                return cleaned == text ? value : new ScalarValue(cleaned);
            case StructureValue structure:
                LogEventProperty[] members = [.. structure.Properties.Select(member =>
                    new LogEventProperty(member.Name, Redact(member.Name, member.Value)))];
                return members.Where((member, index) => !ReferenceEquals(member.Value, structure.Properties[index].Value)).Any()
                    ? new StructureValue(members, structure.TypeTag) : value;
            case SequenceValue sequence:
                LogEventPropertyValue[] elements = [.. sequence.Elements.Select(element => Redact(string.Empty, element))];
                return elements.Where((element, index) => !ReferenceEquals(element, sequence.Elements[index])).Any()
                    ? new SequenceValue(elements) : value;
            default:
                return value;
        }
    }
}

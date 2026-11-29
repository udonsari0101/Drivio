using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Drivio.Host;

/// <summary>
/// The engine process's log: one rolling file per day under <see cref="IAppPaths.LogsDirectory"/>
/// (<c>logs\drivio-host-&lt;date&gt;.log</c>), closed at the size limit of the settings and kept to the number of
/// files of the settings; level and masking follow the settings unless <c>--log-level</c> fixed the level.
/// </summary>
/// <remarks>
/// Values of properties that name a secret (password, token, key, PIN, cookie, credential, passphrase) are
/// always replaced; with "mask sensitive data" on (the default) host names, accounts, addresses and remote
/// paths are replaced as well, and user information in addresses is removed from every text value.
/// </remarks>
internal sealed class HostLogging : IDisposable
{
    private readonly LoggingLevelSwitch _level;
    private readonly RedactingEnricher _redaction;
    private readonly ReconfigurableFileSink _sink;
    private readonly Logger _logger;
    private readonly bool _levelFixed;

    private HostLogging(string pathTemplate, AppLogLevel? fixedLevel)
    {
        _levelFixed = fixedLevel is not null;
        _level = new LoggingLevelSwitch(ToSerilog(fixedLevel ?? AppLogLevel.Information));
        _redaction = new RedactingEnricher();
        _sink = new ReconfigurableFileSink(pathTemplate, new LoggingSettings());
        _logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(_level)
            .Enrich.With(_redaction)
            .Enrich.WithProperty("ProcessId", Environment.ProcessId)
            .WriteTo.Sink(_sink)
            .CreateLogger();
        Factory = new SerilogLoggerFactory(_logger, dispose: false);
        CurrentFile = pathTemplate;
    }

    /// <summary>The logger factory the process logs through.</summary>
    public ILoggerFactory Factory { get; }

    /// <summary>The path template of the log.</summary>
    public string CurrentFile { get; }

    /// <summary>Opens the log of the engine process.</summary>
    /// <param name="paths">The paths.</param>
    /// <param name="fixedLevel">The level given with <c>--log-level</c>; <see langword="null"/> to follow the settings.</param>
    /// <returns>The log.</returns>
    public static HostLogging Open(IAppPaths paths, AppLogLevel? fixedLevel)
    {
        PrivateFolders.Ensure(paths.LogsDirectory);
        return new HostLogging(paths.GetLogFile(ProcessRole.Host), fixedLevel);
    }

    /// <summary>Applies the logging section of the settings: level (unless fixed), masking, file size and count.</summary>
    /// <param name="settings">The section.</param>
    public void Apply(LoggingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!_levelFixed)
        {
            _level.MinimumLevel = ToSerilog(settings.Level);
        }

        _redaction.MaskSensitiveData = settings.RedactSensitiveData;
        _sink.Configure(settings);
    }

    /// <summary>Writes what is buffered.</summary>
    public void Flush() => _sink.Flush();

    public void Dispose()
    {
        Factory.Dispose();
        _logger.Dispose();
        _sink.Dispose();
    }

    private static LogEventLevel ToSerilog(AppLogLevel level) => level switch
    {
        AppLogLevel.Debug => LogEventLevel.Debug,
        AppLogLevel.Warning => LogEventLevel.Warning,
        AppLogLevel.Error => LogEventLevel.Error,
        _ => LogEventLevel.Information,
    };

    /// <summary>The rolling file, replaced when its size limit or file count changes.</summary>
    private sealed class ReconfigurableFileSink : ILogEventSink, IDisposable
    {
        private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";
        private readonly string _pathTemplate;
        private readonly object _gate = new();
        private Logger _file;
        private int _sizeMegabytes;
        private int _retained;

        public ReconfigurableFileSink(string pathTemplate, LoggingSettings settings)
        {
            _pathTemplate = pathTemplate;
            _sizeMegabytes = Clamp(settings.MaxFileSizeMegabytes, LoggingSettings.MinFileSizeMegabytes, LoggingSettings.MaxFileSizeLimitMegabytes);
            _retained = Clamp(settings.RetainedFileCount, LoggingSettings.MinRetainedFileCount, LoggingSettings.MaxRetainedFileCount);
            _file = Create();
        }

        public void Emit(LogEvent logEvent)
        {
            lock (_gate)
            {
                _file.Write(logEvent);
            }
        }

        public void Configure(LoggingSettings settings)
        {
            int size = Clamp(settings.MaxFileSizeMegabytes, LoggingSettings.MinFileSizeMegabytes, LoggingSettings.MaxFileSizeLimitMegabytes);
            int retained = Clamp(settings.RetainedFileCount, LoggingSettings.MinRetainedFileCount, LoggingSettings.MaxRetainedFileCount);
            lock (_gate)
            {
                if (size == _sizeMegabytes && retained == _retained)
                {
                    return;
                }

                _sizeMegabytes = size;
                _retained = retained;
                Logger previous = _file;
                _file = Create();
                previous.Dispose();
            }
        }

        public void Flush()
        {
            lock (_gate)
            {
                Logger previous = _file;
                _file = Create();
                previous.Dispose();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _file.Dispose();
            }
        }

        private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);

        private Logger Create() => new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.File(
                _pathTemplate,
                outputTemplate: Template,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: (long)_sizeMegabytes * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: _retained,
                shared: false,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture)
            .CreateLogger();
    }
}

/// <summary>Removes secret values from every log event, and sensitive values while masking is on.</summary>
internal sealed partial class RedactingEnricher : ILogEventEnricher
{
    /// <summary>What replaces a removed value.</summary>
    public const string Mask = "***";

    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwords", "passwd", "secret", "secrets", "token", "tokens", "pin", "key", "keys", "cookie", "cookies",
        "credential", "credentials", "passphrase", "otp",
    };

    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "hostname", "server", "account", "user", "username", "email", "address", "url", "uri", "path", "endpoint",
    };

    /// <summary>Whether host names, accounts, addresses and remote paths are removed. Default true.</summary>
    public bool MaskSensitiveData { get; set; } = true;

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (KeyValuePair<string, LogEventPropertyValue> property in logEvent.Properties.ToArray())
        {
            LogEventPropertyValue replaced = Redact(property.Key, property.Value);
            if (!ReferenceEquals(replaced, property.Value))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(property.Key, replaced));
            }
        }
    }

    /// <summary>Tells whether a property name names a secret: one of its words (<c>DrivePassword</c>: drive, password) is a secret word.</summary>
    /// <param name="name">The property name.</param>
    /// <returns>True for a secret.</returns>
    public static bool IsSecretName(string name) => Contains(name, SecretNames);

    /// <summary>Tells whether a property name names a sensitive value (host, account, address, path).</summary>
    /// <param name="name">The property name.</param>
    /// <returns>True for a sensitive value.</returns>
    public static bool IsSensitiveName(string name) => Contains(name, SensitiveNames);

    private static bool Contains(string name, HashSet<string> words)
    {
        foreach (Match word in Words().Matches(name))
        {
            if (words.Contains(word.Value))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"[A-Z]?[a-z0-9]+|[A-Z]+(?![a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    [GeneratedRegex(@"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UserInfo();

    private LogEventPropertyValue Redact(string name, LogEventPropertyValue value)
    {
        if (name is "SourceContext" or "ProcessId")
        {
            return value;
        }

        if (IsSecretName(name) || (MaskSensitiveData && IsSensitiveName(name)))
        {
            return new ScalarValue(Mask);
        }

        switch (value)
        {
            case ScalarValue { Value: string text }:
                string cleaned = UserInfo().Replace(text, "${scheme}" + Mask + "@");
                return cleaned.Length == text.Length && cleaned == text ? value : new ScalarValue(cleaned);
            case StructureValue structure:
                bool changed = false;
                var properties = new List<LogEventProperty>(structure.Properties.Count);
                foreach (LogEventProperty member in structure.Properties)
                {
                    LogEventPropertyValue redacted = Redact(member.Name, member.Value);
                    changed |= !ReferenceEquals(redacted, member.Value);
                    properties.Add(new LogEventProperty(member.Name, redacted));
                }

                return changed ? new StructureValue(properties, structure.TypeTag) : value;
            case SequenceValue sequence:
                bool anyChanged = false;
                var elements = new List<LogEventPropertyValue>(sequence.Elements.Count);
                foreach (LogEventPropertyValue element in sequence.Elements)
                {
                    LogEventPropertyValue redacted = Redact(string.Empty, element);
                    anyChanged |= !ReferenceEquals(redacted, element);
                    elements.Add(redacted);
                }

                return anyChanged ? new SequenceValue(elements) : value;
            default:
                return value;
        }
    }
}

/// <summary>Creates the folders the engine process owns with access for the current Windows user only.</summary>
internal static class PrivateFolders
{
    /// <summary>Creates a folder (and its parents) when it does not exist; a new folder grants full control to the current user and nobody else.</summary>
    /// <param name="path">The folder.</param>
    public static void Ensure(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        string? parent = Path.GetDirectoryName(path);
        if (parent is not null && !Directory.Exists(parent))
        {
            Ensure(parent);
        }

        SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.SetOwner(user);
        new DirectoryInfo(path).Create(security);
    }
}

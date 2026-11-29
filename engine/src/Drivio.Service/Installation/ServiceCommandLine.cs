using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;

namespace Drivio.Service.Installation;

/// <summary>What the executable is asked to do.</summary>
public enum ServiceCommandMode
{
    /// <summary>Run as the Windows service (no switch; what the service control manager starts).</summary>
    Run = 0,

    /// <summary>Run in a console window, for diagnosis (<c>--console</c>).</summary>
    Console = 1,

    /// <summary>Register the service with Windows (<c>--install</c>). Needs administrator rights.</summary>
    Install = 2,

    /// <summary>Remove the service from Windows (<c>--uninstall</c>). Needs administrator rights.</summary>
    Uninstall = 3,

    /// <summary>Start the installed service (<c>--start</c>). Needs administrator rights.</summary>
    Start = 4,

    /// <summary>Stop the installed service (<c>--stop</c>). Needs administrator rights.</summary>
    Stop = 5,

    /// <summary>Tell whether the service is installed and running (<c>--status</c>).</summary>
    Status = 6,

    /// <summary>Print the usage (<c>--help</c>, <c>-h</c>, <c>/?</c>).</summary>
    Help = 7,
}

/// <summary>The parsed command line of the service executable.</summary>
/// <remarks>
/// <code>
/// Drivio.Service                         run as the Windows service (started by Windows)
/// Drivio.Service --console [options]     run in a console window
///     --data-root &lt;folder&gt;              the machine-wide data folder (default %ProgramData%\Drivio)
///     --pipe &lt;name&gt;                     the service pipe (default Drivio.Service)
///     --no-boot                           do not connect the drives marked "connect at boot"
///     --log-level &lt;debug|information|warning|error&gt;
/// Drivio.Service --install [--start]     register the service (automatic start, Local System)
/// Drivio.Service --uninstall [--purge]   stop and remove the service; --purge also deletes its data
/// Drivio.Service --start | --stop | --status
/// </code>
/// Switches start with <c>--</c> or <c>/</c> and ignore case.
/// </remarks>
public sealed record ServiceCommandLine
{
    /// <summary>What to do.</summary>
    public ServiceCommandMode Mode { get; init; }

    /// <summary>The data root given with <c>--data-root</c>; <see langword="null"/> for the default.</summary>
    public string? DataRoot { get; init; }

    /// <summary>The pipe name given with <c>--pipe</c>; <see langword="null"/> for the default.</summary>
    public string? PipeName { get; init; }

    /// <summary>False with <c>--no-boot</c>.</summary>
    public bool ConnectAtBoot { get; init; } = true;

    /// <summary>The level given with <c>--log-level</c>; <see langword="null"/> for information.</summary>
    public LogLevel? LogLevel { get; init; }

    /// <summary>With <c>--install</c>: start the service afterwards (<c>--start</c>).</summary>
    public bool StartAfterInstall { get; init; }

    /// <summary>With <c>--uninstall</c>: delete the service's data folder too (<c>--purge</c>).</summary>
    public bool Purge { get; init; }

    /// <summary>What was wrong with the command line. Never <see langword="null"/>; empty when it was valid.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>True when the command line is valid.</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>The usage text.</summary>
    public static string Usage { get; } = string.Join(Environment.NewLine,
    [
        "Drivio background service",
        string.Empty,
        "  Drivio.Service                          run as the Windows service (started by Windows)",
        "  Drivio.Service --console [options]      run in this console window",
        "      --data-root <folder>                 machine-wide data folder (default %ProgramData%\\Drivio)",
        "      --pipe <name>                        service pipe name (default " + InstanceNames.ServicePipe + ")",
        "      --no-boot                            do not connect the drives marked \"connect at boot\"",
        "      --log-level <level>                  debug, information, warning or error",
        "  Drivio.Service --install [--start]      register the service (needs administrator rights)",
        "  Drivio.Service --uninstall [--purge]    stop and remove the service; --purge also deletes its data",
        "  Drivio.Service --start | --stop         start or stop the installed service",
        "  Drivio.Service --status                 tell whether the service is installed and running",
    ]);

    /// <summary>Parses a command line. Pure: nothing is executed.</summary>
    /// <param name="args">The arguments; must not be <see langword="null"/>.</param>
    /// <returns>The command line; <see cref="Errors"/> says what was wrong.</returns>
    public static ServiceCommandLine Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var errors = new List<string>();
        ServiceCommandMode? mode = null;
        string? dataRoot = null;
        string? pipe = null;
        bool boot = true;
        bool start = false;
        bool purge = false;
        LogLevel? level = null;

        void SetMode(ServiceCommandMode wanted, string text)
        {
            if (mode is { } existing && existing != wanted)
            {
                errors.Add($"'{text}' cannot be combined with another mode.");
                return;
            }

            mode = wanted;
        }

        for (int index = 0; index < args.Count; index++)
        {
            string raw = args[index] ?? string.Empty;
            string? name = SwitchName(raw);
            if (name is null)
            {
                errors.Add($"Unexpected argument '{raw}'.");
                continue;
            }

            string? Value()
            {
                if (index + 1 >= args.Count || SwitchName(args[index + 1] ?? string.Empty) is not null)
                {
                    errors.Add($"'{raw}' needs a value.");
                    return null;
                }

                return args[++index];
            }

            switch (name)
            {
                case "console":
                    SetMode(ServiceCommandMode.Console, raw);
                    break;
                case "install":
                    SetMode(ServiceCommandMode.Install, raw);
                    break;
                case "uninstall":
                    SetMode(ServiceCommandMode.Uninstall, raw);
                    break;
                case "start":
                    // "--install --start" starts after installing; alone it starts the installed service.
                    if (mode == ServiceCommandMode.Install || args.Any(arg => SwitchName(arg ?? string.Empty) == "install"))
                    {
                        start = true;
                    }
                    else
                    {
                        SetMode(ServiceCommandMode.Start, raw);
                    }

                    break;
                case "stop":
                    SetMode(ServiceCommandMode.Stop, raw);
                    break;
                case "status":
                    SetMode(ServiceCommandMode.Status, raw);
                    break;
                case "help" or "h" or "?":
                    SetMode(ServiceCommandMode.Help, raw);
                    break;
                case "purge":
                    purge = true;
                    break;
                case "no-boot":
                    boot = false;
                    break;
                case "data-root":
                    if (Value() is { } root)
                    {
                        if (!Path.IsPathFullyQualified(root))
                        {
                            errors.Add("--data-root needs an absolute folder.");
                        }
                        else
                        {
                            dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                        }
                    }

                    break;
                case "pipe":
                    if (Value() is { } pipeName)
                    {
                        if (!InstanceNames.IsValidPipeName(pipeName))
                        {
                            errors.Add("--pipe needs a valid pipe name.");
                        }
                        else
                        {
                            pipe = pipeName;
                        }
                    }

                    break;
                case "log-level":
                    if (Value() is { } levelText)
                    {
                        level = levelText.ToLowerInvariant() switch
                        {
                            "debug" => Microsoft.Extensions.Logging.LogLevel.Debug,
                            "information" or "info" => Microsoft.Extensions.Logging.LogLevel.Information,
                            "warning" => Microsoft.Extensions.Logging.LogLevel.Warning,
                            "error" => Microsoft.Extensions.Logging.LogLevel.Error,
                            _ => null,
                        };
                        if (level is null)
                        {
                            errors.Add($"Unknown log level '{levelText}'.");
                        }
                    }

                    break;
                default:
                    errors.Add($"Unknown switch '{raw}'.");
                    break;
            }
        }

        ServiceCommandMode resolved = mode ?? ServiceCommandMode.Run;
        if (resolved != ServiceCommandMode.Console && (dataRoot is not null || pipe is not null || !boot || level is not null))
        {
            errors.Add("--data-root, --pipe, --no-boot and --log-level belong to --console.");
        }

        if (purge && resolved != ServiceCommandMode.Uninstall)
        {
            errors.Add("--purge belongs to --uninstall.");
        }

        return new ServiceCommandLine
        {
            Mode = resolved,
            DataRoot = dataRoot,
            PipeName = pipe,
            ConnectAtBoot = boot,
            LogLevel = level,
            StartAfterInstall = start,
            Purge = purge,
            Errors = errors,
        };
    }

    /// <summary>Formats the command line back, for the log.</summary>
    /// <returns>The switches.</returns>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Mode}{(ConnectAtBoot ? string.Empty : " --no-boot")}");

    private static string? SwitchName(string argument)
    {
        if (argument.StartsWith("--", StringComparison.Ordinal))
        {
            return argument[2..].ToLowerInvariant();
        }

        if (argument.Length > 1 && (argument[0] == '/' || argument[0] == '-'))
        {
            return argument[1..].ToLowerInvariant();
        }

        return null;
    }
}

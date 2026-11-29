using System.Globalization;
using Drivio.Core.Hosting;

namespace Drivio.App.Hosting;

/// <summary>Which engine the user interface talks to.</summary>
internal enum EngineSourceKind
{
    /// <summary>The per-user background engine, reached through the control pipe (started when absent). The normal case.</summary>
    Host = 0,

    /// <summary>An engine hosted inside this process (<c>--engine inproc</c>, development).</summary>
    InProcess = 1,

    /// <summary>The in-memory fake engine of the test kit (development and tests only; <see cref="StartupPlan.FakeEngineVariable"/>).</summary>
    Fake = 2,
}

/// <summary>
/// What a start of the user interface does, decided from the command line and the environment before any
/// window exists. Pure and immutable.
/// </summary>
internal sealed record StartupPlan
{
    /// <summary>The environment variable that selects the fake engine of the test kit: set it to <c>1</c>.</summary>
    public const string FakeEngineVariable = "DRIVIO_FAKE_ENGINE";

    /// <summary>The prefix of the private instance name a self-test run takes when none was given.</summary>
    public const string SelfTestInstancePrefix = "selftest-";

    /// <summary>The parsed command line the plan was made from.</summary>
    public required AppCommandLine CommandLine { get; init; }

    /// <summary>Whether the main window is shown at start. False for <c>--background</c>: only the notification-area icon appears.</summary>
    public bool ShowWindow { get; init; }

    /// <summary>Whether the window starts on the saving screen only (<c>--saving</c>).</summary>
    public bool SavingScreenOnly { get; init; }

    /// <summary>Which engine to use.</summary>
    public EngineSourceKind Engine { get; init; }

    /// <summary>The culture to use for this run regardless of the settings (<c>--lang</c>); <see langword="null"/> to follow the engine's presentation.</summary>
    public string? Culture { get; init; }

    /// <summary>True for <c>--automation</c> and self-test runs: no animations, no first-run hints.</summary>
    public bool NoAnimations { get; init; }

    /// <summary>Whether the app uses independent portable state and skips installed integrations.</summary>
    public bool IsPortable { get; init; }

    /// <summary>The self-test to run; <see langword="null"/> for an ordinary run.</summary>
    public SelfTestOptions? SelfTest { get; init; }

    /// <summary>The instance name in force; a self-test run without <c>--instance</c> gets a private one so that it never meets the user's running application.</summary>
    public string? Instance { get; init; }

    /// <summary>The command to carry out once the application is up; <see cref="AppCommand.None"/> for none.</summary>
    public AppCommand InitialCommand { get; init; } = AppCommand.None;

    /// <summary>The log level in force: the command line's, otherwise information.</summary>
    public Drivio.Core.Settings.AppLogLevel LogLevel { get; init; } = Drivio.Core.Settings.AppLogLevel.Information;

    /// <summary>True when the run is a self-test.</summary>
    public bool IsSelfTest => SelfTest is not null;

    /// <summary>Makes the plan.</summary>
    /// <param name="commandLine">The parsed command line; must be valid.</param>
    /// <param name="getEnvironmentVariable">Reads an environment variable; returns <see langword="null"/> when it is not set.</param>
    /// <param name="fakeEngineAvailable">Whether the assembly of the fake engine lies next to the executable.</param>
    /// <param name="processId">The id of this process, for the private instance name of a self-test.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="ArgumentException">The command line has errors.</exception>
    public static StartupPlan Create(
        AppCommandLine commandLine, Func<string, string?> getEnvironmentVariable, bool fakeEngineAvailable, int processId)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        if (!commandLine.IsValid)
        {
            throw new ArgumentException("A start plan needs a valid command line.", nameof(commandLine));
        }

        bool fakeRequested = string.Equals(getEnvironmentVariable(FakeEngineVariable)?.Trim(), "1", StringComparison.Ordinal);
        bool selfTest = commandLine.SelfTest is not null;
        string? explicitInstance = commandLine.Common.Instance;
        bool portable = AppPathLayout.IsPortableMode(getEnvironmentVariable(AppPathLayout.PortableModeEnvironmentVariable));
        if (portable)
        {
            CommonStartOptions common = PortableStartup.Resolve(
                commandLine.Common, getEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable), AppContext.BaseDirectory);
            commandLine = commandLine with { Common = common };
        }

        EngineSourceKind engine;
        if (fakeRequested && fakeEngineAvailable)
        {
            engine = EngineSourceKind.Fake;
        }
        else if (commandLine.Engine == EngineLocation.InProcess || selfTest)
        {
            // A self-test never attaches to the user's background engine: it drives the window through every
            // screen and must not touch real drives.
            engine = EngineSourceKind.InProcess;
        }
        else
        {
            engine = EngineSourceKind.Host;
        }

        string? instance = commandLine.Common.Instance;
        if (selfTest && explicitInstance is null)
        {
            instance = SelfTestInstancePrefix + processId.ToString(CultureInfo.InvariantCulture);
        }

        return new StartupPlan
        {
            CommandLine = commandLine,
            ShowWindow = selfTest || commandLine.SavingScreen || !commandLine.Background,
            SavingScreenOnly = commandLine.SavingScreen,
            Engine = engine,
            Culture = commandLine.Culture,
            NoAnimations = commandLine.Automation || selfTest,
            IsPortable = portable,
            SelfTest = commandLine.SelfTest,
            Instance = instance,
            InitialCommand = commandLine.Command,
            LogLevel = commandLine.Common.LogLevel ?? Drivio.Core.Settings.AppLogLevel.Information,
        };
    }

    /// <summary>The activation request a second launch with this plan hands to the running instance.</summary>
    /// <param name="arguments">The arguments as written.</param>
    /// <param name="processId">The id of the second launch.</param>
    /// <returns>The request.</returns>
    public ActivationRequest ToActivationRequest(IReadOnlyList<string> arguments, int processId) => new()
    {
        ProcessId = processId,
        Command = CommandLine.Command,
        Background = CommandLine.Background,
        Arguments = arguments,
        WorkingDirectory = Environment.CurrentDirectory,
    };
}

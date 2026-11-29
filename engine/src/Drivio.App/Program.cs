using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Localization;
using Drivio.App.Shell.SelfTest;
using Drivio.Core.Hosting;
using Drivio.Localization;
using Serilog.Core;
using Serilog.Extensions.Logging;

namespace Drivio.App;

/// <summary>Entry point of the user-interface process.</summary>
internal static class Program
{
    /// <summary>
    /// Reads the command line, answers <c>--help</c>, <c>--version</c> and malformed command lines on the
    /// caller's console, hands the request of a second launch to the running instance, and otherwise runs the
    /// application: logging, crash handling, the localiser, then the window, the tray and the engine.
    /// </summary>
    /// <param name="args">The arguments.</param>
    /// <returns>An exit code of <see cref="ExitCodes"/>.</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        AppCommandLine commandLine = CommandLineParser.ParseApp(args);
        var consoleTexts = new Localizer(new LocalizerOptions { Language = commandLine.Culture });
        if (!commandLine.IsValid)
        {
            ConsoleOutput.Write(ConsoleOutput.BuildErrors(commandLine, consoleTexts), error: true);
            return ExitCodes.InvalidCommandLine;
        }

        if (commandLine.ShowHelp)
        {
            ConsoleOutput.Write([ConsoleOutput.BuildHelp(consoleTexts)]);
            return ExitCodes.Success;
        }

        if (commandLine.ShowVersion)
        {
            ConsoleOutput.Write([AppEnvironment.ProductName + " " + AppEnvironment.GetProductVersion()]);
            return ExitCodes.Success;
        }

        StartupPlan plan = StartupPlan.Create(
            commandLine, Environment.GetEnvironmentVariable, FakeEngineLoader.IsAvailable(AppContext.BaseDirectory), Environment.ProcessId);
        if (plan.IsSelfTest && plan.Engine != EngineSourceKind.Fake
            && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SelfTestRunner.VisualScaleVariable)))
        {
            ConsoleOutput.Write([SelfTestRunner.VisualScaleVariable + " requires the fake-engine self-test."], error: true);
            return ExitCodes.InvalidCommandLine;
        }

        AppEnvironment environment = AppEnvironment.Detect(plan.CommandLine, plan.Instance, plan.IsPortable);

        using Logger logger = AppLogging.CreateLogger(environment.Paths, plan.LogLevel,
            out LoggingLevelSwitch levelSwitch, out AppLogControls logControls);
        Serilog.Log.Logger = logger;
        using var loggerFactory = new SerilogLoggerFactory(logger, dispose: false);
        Microsoft.Extensions.Logging.ILogger log = loggerFactory.CreateLogger("Drivio.App");
        WindowsAppIdentity.Initialize(log);
        log.LogInformation(
            "Drivio {Version} starts: engine {Engine}, window {Window}, instance {Instance}, self-test {SelfTest}.",
            environment.ProductVersion, plan.Engine, plan.ShowWindow ? "shown" : "hidden", plan.Instance ?? "(default)", plan.IsSelfTest);

        var crash = new CrashHandler(loggerFactory.CreateLogger<CrashHandler>(), environment.Paths, TimeProvider.System) { IsSelfTest = plan.IsSelfTest };
        crash.InstallProcessHandlers();

        string windowsLanguage = CultureInfo.CurrentUICulture.Name;
        var localizer = new Localizer(
            new LocalizerOptions { Language = plan.Culture, WindowsLanguage = windowsLanguage },
            loggerFactory.CreateLogger<Localizer>());
        crash.Notifier = new MessageBoxCrashNotifier(localizer);

        ISingleInstance instance = new WindowsSingleInstanceProvider(loggerFactory).Acquire(environment.GetSingleInstanceScope());
        try
        {
            if (!instance.IsPrimary)
            {
                return ForwardToPrimary(instance, plan, args, localizer, log);
            }

            // The dispatcher of this thread exists before anything binds to the texts.
            _ = Dispatcher.CurrentDispatcher;
            LocalizationSource.Current = new LocalizationSource(localizer);
            var context = new AppStartupContext
            {
                Plan = plan,
                Environment = environment,
                LoggerFactory = loggerFactory,
                LevelSwitch = levelSwitch,
                LogControls = logControls,
                Localizer = localizer,
                SingleInstance = instance,
                Crash = crash,
                WindowsLanguage = windowsLanguage,
            };

            var app = new App(context);
            app.InitializeComponent();
            int exitCode = app.Run();
            log.LogInformation("Drivio exits with code {ExitCode}.", exitCode);
            return exitCode;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Before the window exists only a plain message box can tell the user (UIS-062).
            log.LogCritical(exception, "The application could not start.");
            if (!plan.IsSelfTest)
            {
                MessageBox.Show(
                    localizer.Format(UiStringKeys.Dialog.StartupFailedText, exception.Message),
                    AppEnvironment.ProductName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            return ExitCodes.Failure;
        }
        finally
        {
            instance.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Serilog.Log.CloseAndFlush();
        }
    }

    private static int ForwardToPrimary(ISingleInstance instance, StartupPlan plan, string[] args, ILocalizer localizer, Microsoft.Extensions.Logging.ILogger log)
    {
        ActivationResponse? response = instance
            .ForwardAsync(plan.ToActivationRequest(args, Environment.ProcessId), ISingleInstance.DefaultForwardTimeout, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        if (response is null)
        {
            log.LogWarning("The running instance did not answer.");
            return ExitCodes.InstanceNotResponding;
        }

        log.LogInformation("Handed over to the running instance: {Outcome}.", response.Outcome);
        string? messageKey = response.MessageKey ?? HostingStringKeys.ActivationMessage(response.Outcome);
        if (messageKey is not null)
        {
            ConsoleOutput.Write([localizer.Format(messageKey, plan.InitialCommand.Drive?.Text ?? string.Empty)], error: true);
        }

        return response.ExitCode;
    }
}

/// <summary>What the application object starts with.</summary>
internal sealed record AppStartupContext
{
    /// <summary>The start plan.</summary>
    public required StartupPlan Plan { get; init; }

    /// <summary>The process environment.</summary>
    public required AppEnvironment Environment { get; init; }

    /// <summary>The logging of the process.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>The log level, changeable while running.</summary>
    public required LoggingLevelSwitch LevelSwitch { get; init; }

    /// <summary>The UI log's live masking and rotation settings.</summary>
    public required AppLogControls LogControls { get; init; }

    /// <summary>The texts.</summary>
    public required ILocalizer Localizer { get; init; }

    /// <summary>The single-instance object (primary).</summary>
    public required ISingleInstance SingleInstance { get; init; }

    /// <summary>The crash handler.</summary>
    public required CrashHandler Crash { get; init; }

    /// <summary>The culture name of the Windows display language at start (before the interface language is applied).</summary>
    public string? WindowsLanguage { get; init; }
}

/// <summary>Tells the user about errors with plain message boxes (before and after the window exists).</summary>
/// <param name="localizer">The texts.</param>
internal sealed class MessageBoxCrashNotifier(ILocalizer localizer) : ICrashNotifier
{
    /// <inheritdoc />
    public void ShowRecoverable(Exception exception) => MessageBox.Show(
        localizer[UiStringKeys.Dialog.UnexpectedText], AppEnvironment.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);

    /// <inheritdoc />
    public void ShowFatal(Exception exception) => MessageBox.Show(
        localizer[UiStringKeys.Dialog.UnexpectedFatalText], AppEnvironment.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
}

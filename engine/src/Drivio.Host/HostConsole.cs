using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Ipc;
using Drivio.Localization;

namespace Drivio.Host;

/// <summary>
/// The console of the caller, for the few texts the engine executable writes: help, version, command-line
/// errors and the outcome of a maintenance command (with <c>--verbose</c> also its progress). The executable
/// has no console of its own; it attaches to the caller's console when there is one and writes nothing
/// otherwise.
/// </summary>
/// <remarks>
/// Texts come from <c>Drivio.Localization</c> in the Windows display language (the engine process has no
/// <c>--lang</c>): the switch descriptions (<see cref="CommandLineSwitch.DescriptionKey"/>) and the command-line
/// errors (<see cref="CommandLineError.MessageKey"/>), and the further console lines (<see cref="Keys"/>, the
/// package's <see cref="UiStringKeys.Host"/> surface). A key that a language package in force does not have is
/// written in English.
/// </remarks>
internal sealed class HostConsole
{
    private const int AttachParentProcess = -1;
    private readonly TextWriter? _override;
    private readonly Lazy<ILocalizer> _localizer;
    private bool _attached;
    private bool _available;

    /// <summary>Creates a console that writes to the caller's console, in the Windows display language.</summary>
    public HostConsole()
    {
        // Created at the first text: a run of the engine writes nothing and needs no texts.
        _localizer = new Lazy<ILocalizer>(() => new Localizer(), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Creates a console that writes to a writer (tests).</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="localizer">The texts; <see langword="null"/> for the fallback language, so that the output does not depend on the machine.</param>
    public HostConsole(TextWriter writer, ILocalizer? localizer = null)
    {
        _override = writer;
        ILocalizer texts = localizer ?? new Localizer(new LocalizerOptions { Language = LanguageSettings.FallbackLanguage });
        _localizer = new Lazy<ILocalizer>(texts);
    }

    /// <summary>The product version of the executable.</summary>
    public static string ProductVersion =>
        typeof(HostConsole).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(HostConsole).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    /// <summary>Writes one line.</summary>
    /// <param name="line">The text.</param>
    public void WriteLine(string line)
    {
        TextWriter? writer = Writer();
        if (writer is null)
        {
            return;
        }

        writer.WriteLine(line);
        writer.Flush();
    }

    /// <summary>The text of a key in the console's language with its values; the English text when the language package has no such key.</summary>
    /// <param name="key">The string key.</param>
    /// <param name="english">The English text with <c>{0}</c>-style places, for a key the package does not have.</param>
    /// <param name="arguments">The values.</param>
    /// <returns>The text.</returns>
    public string Text(string key, string english, params object?[] arguments) =>
        _localizer.Value.TryGetText(key, out _)
            ? _localizer.Value.Format(key, arguments)
            : string.Format(CultureInfo.InvariantCulture, english, arguments);

    /// <summary>Writes the switches the engine executable understands.</summary>
    public void WriteHelp()
    {
        WriteLine(Text(Keys.HelpTitle, "Drivio engine {0}", ProductVersion));
        WriteLine(Text(Keys.HelpSummary, "The background process that owns the drives. It is started by the Drivio application."));
        WriteLine(string.Empty);
        foreach (CommandLineSwitch definition in CommandLineSwitches.For(CommandLineTargets.Host, includeDeveloperSwitches: false))
        {
            string spelling = definition.Spelling + (definition.ValueName is null ? string.Empty : " <" + definition.ValueName + ">");
            string description;
            if (definition.Name == CommandLineSwitches.UnregisterShell.Name)
            {
                // --unregister-shell also removes the start-up entry, which the switch's own description does not name.
                description = Text(Keys.UnregisterShellHelp, "Remove the File Explorer integration and the start-up entry for this Windows user, then exit.");
            }
            else
            {
                description = _localizer.Value.TryGetText(definition.DescriptionKey, out string? text) ? text : Describe(definition);
            }

            WriteLine("  " + spelling.PadRight(28) + description);
        }
    }

    /// <summary>Writes the product and protocol versions.</summary>
    public void WriteVersion() =>
        WriteLine(Text(Keys.Version, "Drivio engine {0} (protocol {1})", ProductVersion, IpcProtocol.Version.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Writes the problems of a command line.</summary>
    /// <param name="errors">The problems.</param>
    public void WriteErrors(IEnumerable<CommandLineError> errors)
    {
        foreach (CommandLineError error in errors)
        {
            WriteLine(Text(error.MessageKey, Describe(error.Kind), error.Argument));
        }

        WriteLine(Text(Keys.HelpHint, "Run with --help for the switches."));
    }

    private static string Describe(CommandLineErrorKind kind) => kind switch
    {
        CommandLineErrorKind.UnknownSwitch => "Unknown switch: {0}",
        CommandLineErrorKind.NotApplicable => "This switch belongs to the Drivio application: {0}",
        CommandLineErrorKind.MissingValue => "This switch needs a value: {0}",
        CommandLineErrorKind.UnexpectedValue => "This switch takes no value: {0}",
        CommandLineErrorKind.InvalidValue => "This value is not accepted: {0}",
        CommandLineErrorKind.DuplicateSwitch => "This switch was given twice: {0}",
        CommandLineErrorKind.MultipleCommands => "Only one command can be given: {0}",
        _ => "Unexpected argument: {0}",
    };

    private static string Describe(CommandLineSwitch definition) => definition.Name switch
    {
        "help" => "Show this list.",
        "version" => "Show the version.",
        "log-level" => "Log detail for this run: debug, information, warning or error.",
        "parent-pid" => "The process that started the engine (for the log).",
        "no-autoconnect" => "Do not connect the drives marked to connect at program start.",
        "uninstall-cleanup" => "Remove this Windows user's configuration, secrets, cache, logs and start-up entry.",
        "register-shell" => "Register the file-manager integration for this Windows user.",
        "verbose" => "Write what a command does to this console.",
        _ => string.Empty,
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);

    private TextWriter? Writer()
    {
        if (_override is not null)
        {
            return _override;
        }

        if (!_attached)
        {
            _attached = true;
            _available = AttachConsole(AttachParentProcess);
        }

        return _available ? Console.Out : null;
    }

    /// <summary>
    /// The keys of the console lines that are not command-line switches or errors: the console surface of the
    /// language package (<see cref="UiStringKeys.Host"/>). The English text next to each use is written only when
    /// the language package in force does not have the key.
    /// </summary>
    internal static class Keys
    {
        /// <summary>First line of the help: the product and its version. Argument: the version.</summary>
        public const string HelpTitle = UiStringKeys.Host.HelpTitle;

        /// <summary>Second line of the help: what the engine executable is.</summary>
        public const string HelpSummary = UiStringKeys.Host.HelpSummary;

        /// <summary>The line after command-line errors that points to <c>--help</c>.</summary>
        public const string HelpHint = UiStringKeys.Host.HelpHint;

        /// <summary>The answer to <c>--version</c>. Arguments: the product version, the protocol version.</summary>
        public const string Version = UiStringKeys.Host.Version;

        /// <summary>With <c>--verbose</c>: where the File Explorer extension is. Argument: its path.</summary>
        public const string ShellExtensionPath = UiStringKeys.Host.ShellExtensionPath;

        /// <summary>The File Explorer extension is not installed. Argument: the path looked at.</summary>
        public const string ShellMissing = UiStringKeys.Host.ShellMissing;

        /// <summary>The file is not the File Explorer extension. Argument: its path.</summary>
        public const string ShellNotAnExtension = UiStringKeys.Host.ShellNotAnExtension;

        /// <summary>The registration failed. Argument: the error code (HRESULT, hexadecimal).</summary>
        public const string ShellRegisterFailed = UiStringKeys.Host.ShellRegisterFailed;

        /// <summary>Removing the registration failed. Argument: the error code (HRESULT, hexadecimal).</summary>
        public const string ShellUnregisterFailed = UiStringKeys.Host.ShellUnregisterFailed;

        /// <summary>The integration is registered for the current Windows user.</summary>
        public const string ShellRegistered = UiStringKeys.Host.ShellRegistered;

        /// <summary>The registration was removed for the current Windows user.</summary>
        public const string ShellUnregistered = UiStringKeys.Host.ShellUnregistered;

        /// <summary>The optional Windows 11 command was registered for this user.</summary>
        public const string ShellModernRegistered = UiStringKeys.Host.ShellModernRegistered;

        /// <summary>The Windows 11 command was unavailable; classic menu works. Argument: HRESULT.</summary>
        public const string ShellModernFallback = UiStringKeys.Host.ShellModernFallback;

        /// <summary>The optional Windows 11 command was removed for this user.</summary>
        public const string ShellModernUnregistered = UiStringKeys.Host.ShellModernUnregistered;

        /// <summary>Removing the optional Windows 11 command failed. Argument: HRESULT.</summary>
        public const string ShellModernUnregisterFailed = UiStringKeys.Host.ShellModernUnregisterFailed;

        /// <summary>
        /// The help line of <c>--unregister-shell</c>, which also removes the start-up entry (the switch's own
        /// description, <c>cli.switch.unregister.shell</c>, names the integration only).
        /// </summary>
        public const string UnregisterShellHelp = UiStringKeys.Host.UnregisterShellHelp;

        /// <summary><c>--unregister-shell</c> removed the start-up entry of the current user.</summary>
        public const string AutostartRemoved = UiStringKeys.Host.AutostartRemoved;

        /// <summary><c>--unregister-shell</c> found no start-up entry to remove.</summary>
        public const string AutostartNone = UiStringKeys.Host.AutostartNone;

        /// <summary><c>--unregister-shell</c> could not remove the start-up entry. Argument: the reason (system message).</summary>
        public const string AutostartFailed = UiStringKeys.Host.AutostartFailed;
    }
}

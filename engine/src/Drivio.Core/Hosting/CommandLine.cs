using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Drivio.Core.Settings;

namespace Drivio.Core.Hosting;

/// <summary>The executables a command-line switch applies to.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<CommandLineTargets>))]
public enum CommandLineTargets
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>The user-interface executable.</summary>
    App = 1 << 0,

    /// <summary>The background engine executable.</summary>
    Host = 1 << 1,

    /// <summary>Both executables.</summary>
    Both = App | Host,
}

/// <summary>Whether a switch takes a value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SwitchValueKind>))]
public enum SwitchValueKind
{
    /// <summary>The switch stands alone.</summary>
    None = 0,

    /// <summary>The switch must be followed by a value (or carry one after <c>=</c>).</summary>
    Required = 1,

    /// <summary>The switch may be followed by a value; a following token that looks like a switch is not taken as its value.</summary>
    Optional = 2,
}

/// <summary>One command-line switch, as data: its spellings, whether it takes a value, and where it applies.</summary>
/// <remarks>
/// Spelling rules shared by all switches (see <see cref="CommandLineParser"/>): the canonical form is two
/// hyphens followed by <see cref="Name"/>; a single hyphen or a slash is accepted in place of the two
/// hyphens; names are compared ignoring case; a value follows as the next argument or after <c>=</c> (after
/// <c>:</c> as well when the switch was written with a slash).
/// </remarks>
public sealed record CommandLineSwitch
{
    /// <summary>The name without prefix, lower case, words separated by hyphens (for example <c>data-root</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Further accepted names, without prefix. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>Whether the switch takes a value.</summary>
    public SwitchValueKind Value { get; init; }

    /// <summary>The placeholder for the value in help output (for example <c>culture</c>); <see langword="null"/> for a switch without value.</summary>
    public string? ValueName { get; init; }

    /// <summary>The accepted values, lower case, when the value is one of a fixed set; empty for free values. Compared ignoring case.</summary>
    public IReadOnlyList<string> AllowedValues { get; init; } = [];

    /// <summary>The executables that understand the switch.</summary>
    public CommandLineTargets Targets { get; init; } = CommandLineTargets.Both;

    /// <summary>True for a switch that asks for an action (at most one such switch per command line).</summary>
    public bool IsCommand { get; init; }

    /// <summary>True for a switch meant for development and tests; left out of the ordinary help output.</summary>
    public bool IsDeveloperSwitch { get; init; }

    /// <summary>The canonical spelling: two hyphens followed by <see cref="Name"/>.</summary>
    [JsonIgnore]
    public string Spelling => "--" + Name;

    /// <summary>The string key of the help text: <c>cli.switch.</c> followed by the name with hyphens replaced by dots.</summary>
    [JsonIgnore]
    public string DescriptionKey => HostingStringKeys.CommandLine.SwitchPrefix + Name.Replace('-', '.');

    /// <summary>Tells whether a name written on a command line (without prefix) means this switch.</summary>
    /// <param name="name">The name as written; <see langword="null"/> gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when it equals <see cref="Name"/> or an alias, ignoring case.</returns>
    public bool Matches(string? name)
    {
        if (name is null)
        {
            return false;
        }

        if (string.Equals(name, Name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string alias in Aliases)
        {
            if (string.Equals(name, alias, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// The complete switch table of both executables. The parser, the help output and the documentation are all
/// produced from this one list.
/// </summary>
/// <remarks>
/// <para>The product registers no address scheme and no file type; nothing reaches it through a link or a
/// double-clicked file. The command switches (<see cref="CommandLineSwitch.IsCommand"/>) are the only way
/// to ask a running instance for an action from outside, and they travel to it through the single-instance
/// contract (<see cref="ISingleInstance"/>).</para>
/// <para>There is no user-facing command line for controlling drives. The switches that act on a drive
/// (<c>--edit</c>, <c>--connect</c>, <c>--disconnect</c>, <c>--disconnect-all</c>, <c>--open</c>) are
/// developer switches (<see cref="CommandLineSwitch.IsDeveloperSwitch"/>): they exist for tests and for
/// the product's own shortcuts, are left out of the help output and of the documentation, and may change
/// without notice.</para>
/// </remarks>
public static class CommandLineSwitches
{
    // ---- both executables

    /// <summary><c>--help</c>: print the switch list and exit.</summary>
    public static CommandLineSwitch Help { get; } = new() { Name = "help", Aliases = ["?", "h"] };

    /// <summary><c>--version</c>: print the product version and exit.</summary>
    public static CommandLineSwitch Version { get; } = new() { Name = "version" };

    /// <summary><c>--data-root &lt;path&gt;</c>: use this absolute folder instead of the per-user data root. Development and tests.</summary>
    public static CommandLineSwitch DataRoot { get; } = new()
    {
        Name = "data-root", Value = SwitchValueKind.Required, ValueName = "path", IsDeveloperSwitch = true,
    };

    /// <summary>
    /// <c>--instance &lt;name&gt;</c>: run as a named instance that shares nothing with the default one: its own
    /// single-instance scope and its own pipe names. Letters, digits, hyphen and underscore, at most
    /// <see cref="InstanceNames.MaxInstanceLength"/> characters. Development and tests.
    /// </summary>
    public static CommandLineSwitch Instance { get; } = new()
    {
        Name = "instance", Value = SwitchValueKind.Required, ValueName = "name", IsDeveloperSwitch = true,
    };

    /// <summary><c>--pipe &lt;name&gt;</c>: the control pipe to serve (engine) or to connect to (user interface), instead of the name the naming rule gives. Development and tests.</summary>
    public static CommandLineSwitch Pipe { get; } = new()
    {
        Name = "pipe", Value = SwitchValueKind.Required, ValueName = "name", IsDeveloperSwitch = true,
    };

    /// <summary><c>--log-level &lt;level&gt;</c>: log detail for this run, overriding the setting: <c>debug</c>, <c>information</c>, <c>warning</c> or <c>error</c>.</summary>
    public static CommandLineSwitch LogLevel { get; } = new()
    {
        Name = "log-level", Value = SwitchValueKind.Required, ValueName = "level",
        AllowedValues = ["debug", "information", "warning", "error"],
    };

    // ---- user interface

    /// <summary><c>--background</c>: start without showing the main window; only the notification-area icon appears. Used by the start-up entry.</summary>
    public static CommandLineSwitch Background { get; } = new()
    {
        Name = "background", Aliases = ["autostart"], Targets = CommandLineTargets.App,
    };

    /// <summary><c>--engine &lt;host|inproc&gt;</c>: where the engine runs: in the background process (<c>host</c>, the default) or inside the user-interface process (<c>inproc</c>, for development).</summary>
    public static CommandLineSwitch Engine { get; } = new()
    {
        Name = "engine", Value = SwitchValueKind.Required, ValueName = "location",
        AllowedValues = ["host", "inproc"], Targets = CommandLineTargets.App, IsDeveloperSwitch = true,
    };

    /// <summary><c>--automation</c>: run for user-interface automation: animations off, no first-run hints. (Stable automation ids are always assigned; the switch only removes what makes scripted runs flaky.)</summary>
    public static CommandLineSwitch Automation { get; } = new()
    {
        Name = "automation", Targets = CommandLineTargets.App, IsDeveloperSwitch = true,
    };

    /// <summary><c>--lang &lt;culture&gt;</c>: use this interface language for this run (for example <c>ko</c>), whatever the setting says.</summary>
    public static CommandLineSwitch Language { get; } = new()
    {
        Name = "lang", Aliases = ["culture"], Value = SwitchValueKind.Required, ValueName = "culture",
        Targets = CommandLineTargets.App,
    };

    /// <summary><c>--saving</c>: show only the "saving pending uploads" screen of an exit that is already in progress, then exit with it.</summary>
    public static CommandLineSwitch Saving { get; } = new() { Name = "saving", Targets = CommandLineTargets.App };

    /// <summary><c>--selftest</c>: drive the real window through its screens, write screenshots and a result file, and exit with the result.</summary>
    public static CommandLineSwitch SelfTest { get; } = new()
    {
        Name = "selftest", Targets = CommandLineTargets.App, IsDeveloperSwitch = true,
    };

    /// <summary><c>--selftest-output &lt;folder&gt;</c>: where the self-test writes its files (default: a new folder below the logs folder).</summary>
    public static CommandLineSwitch SelfTestOutput { get; } = new()
    {
        Name = "selftest-output", Value = SwitchValueKind.Required, ValueName = "folder",
        Targets = CommandLineTargets.App, IsDeveloperSwitch = true,
    };

    /// <summary><c>--selftest-only &lt;sections&gt;</c>: run only the named self-test sections, separated by commas.</summary>
    public static CommandLineSwitch SelfTestOnly { get; } = new()
    {
        Name = "selftest-only", Value = SwitchValueKind.Required, ValueName = "sections",
        Targets = CommandLineTargets.App, IsDeveloperSwitch = true,
    };

    /// <summary><c>--show</c>: bring the main window to the front. What a launch without any command does.</summary>
    public static CommandLineSwitch Show { get; } = new() { Name = "show", Targets = CommandLineTargets.App, IsCommand = true };

    /// <summary><c>--add [storage-key]</c>: open the add-drive form, preselecting the storage kind when one is given.</summary>
    public static CommandLineSwitch Add { get; } = new()
    {
        Name = "add", Value = SwitchValueKind.Optional, ValueName = "storage-key",
        Targets = CommandLineTargets.App, IsCommand = true,
    };

    /// <summary><c>--edit &lt;drive&gt;</c>: open the properties of a drive. Development and tests.</summary>
    public static CommandLineSwitch Edit { get; } = DriveCommand("edit");

    /// <summary><c>--connect &lt;drive&gt;</c>: connect a drive. Development and tests.</summary>
    public static CommandLineSwitch Connect { get; } = DriveCommand("connect");

    /// <summary><c>--disconnect &lt;drive&gt;</c>: disconnect a drive. Development and tests.</summary>
    public static CommandLineSwitch Disconnect { get; } = DriveCommand("disconnect");

    /// <summary><c>--disconnect-all</c>: disconnect every connected drive. Development and tests.</summary>
    public static CommandLineSwitch DisconnectAll { get; } = new()
    {
        Name = "disconnect-all", Targets = CommandLineTargets.App, IsCommand = true, IsDeveloperSwitch = true,
    };

    /// <summary><c>--open &lt;drive&gt;</c>: open a connected drive in the file manager. Development and tests.</summary>
    public static CommandLineSwitch Open { get; } = DriveCommand("open");

    /// <summary><c>--settings</c>: open the settings.</summary>
    public static CommandLineSwitch Settings { get; } = new() { Name = "settings", Targets = CommandLineTargets.App, IsCommand = true };

    /// <summary><c>--lock</c>: lock the application (when a PIN is set).</summary>
    public static CommandLineSwitch Lock { get; } = new() { Name = "lock", Targets = CommandLineTargets.App, IsCommand = true };

    /// <summary><c>--check-update</c>: look for a newer release and show the result.</summary>
    public static CommandLineSwitch CheckUpdate { get; } = new() { Name = "check-update", Targets = CommandLineTargets.App, IsCommand = true };

    /// <summary><c>--exit</c>: exit the application as the notification-area menu does (with its confirmation when drives are in use).</summary>
    public static CommandLineSwitch Exit { get; } = new() { Name = "exit", Targets = CommandLineTargets.App, IsCommand = true };

    // ---- background engine

    /// <summary><c>--parent-pid &lt;id&gt;</c>: the process that started the engine, for the log. The engine does not exit with it: drives outlive the user interface.</summary>
    public static CommandLineSwitch ParentProcessId { get; } = new()
    {
        Name = "parent-pid", Value = SwitchValueKind.Required, ValueName = "id", Targets = CommandLineTargets.Host,
    };

    /// <summary><c>--no-autoconnect</c>: start without connecting the drives that have "connect at program start".</summary>
    public static CommandLineSwitch NoAutoConnect { get; } = new() { Name = "no-autoconnect", Targets = CommandLineTargets.Host };

    /// <summary><c>--uninstall-cleanup</c>: remove the current Windows user's configuration, secrets, cache, logs and start-up entry, then exit. Refused while an engine of that user is running.</summary>
    public static CommandLineSwitch UninstallCleanup { get; } = new()
    {
        Name = "uninstall-cleanup", Targets = CommandLineTargets.Host, IsCommand = true,
    };

    /// <summary><c>--all-users</c>: with uninstall cleanup, include verified other-user profiles. Requires LocalSystem; intended for the opt-in MSI action.</summary>
    public static CommandLineSwitch AllUsers { get; } = new()
    {
        Name = "all-users", Targets = CommandLineTargets.Host, IsDeveloperSwitch = true,
    };

    /// <summary><c>--verbose</c>: with a command of the engine executable, write what is done to the console of the caller.</summary>
    public static CommandLineSwitch Verbose { get; } = new() { Name = "verbose", Aliases = ["v"], Targets = CommandLineTargets.Host };

    /// <summary><c>--register-shell</c>: register the file-manager integration for the current Windows user, then exit.</summary>
    public static CommandLineSwitch RegisterShell { get; } = new()
    {
        Name = "register-shell", Targets = CommandLineTargets.Host, IsCommand = true,
    };

    /// <summary><c>--unregister-shell</c>: remove the registration of the file-manager integration for the current Windows user, then exit.</summary>
    public static CommandLineSwitch UnregisterShell { get; } = new()
    {
        Name = "unregister-shell", Targets = CommandLineTargets.Host, IsCommand = true,
    };

    /// <summary>Every switch, in help order: the ordinary switches first, the developer switches last. The list is immutable.</summary>
    public static IReadOnlyList<CommandLineSwitch> All { get; } = Array.AsReadOnly(new[]
    {
        Background, Show, Add, Settings, Lock, CheckUpdate, Exit,
        Language, Saving, NoAutoConnect, ParentProcessId, UninstallCleanup, AllUsers, RegisterShell, UnregisterShell, Verbose,
        LogLevel, Help, Version,
        Edit, Connect, Disconnect, DisconnectAll, Open,
        Engine, Automation, SelfTest, SelfTestOutput, SelfTestOnly, DataRoot, Instance, Pipe,
    });

    /// <summary>Finds a switch by a name written on a command line.</summary>
    /// <param name="name">The name without prefix; compared ignoring case.</param>
    /// <returns>The switch, or <see langword="null"/> when no switch has that name or alias.</returns>
    public static CommandLineSwitch? Find(string? name)
    {
        foreach (CommandLineSwitch candidate in All)
        {
            if (candidate.Matches(name))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The switches an executable understands, in help order.</summary>
    /// <param name="target">The executable.</param>
    /// <param name="includeDeveloperSwitches">Whether switches for development and tests are included.</param>
    /// <returns>The switches.</returns>
    public static IReadOnlyList<CommandLineSwitch> For(CommandLineTargets target, bool includeDeveloperSwitches = true)
    {
        var result = new List<CommandLineSwitch>();
        foreach (CommandLineSwitch candidate in All)
        {
            if ((candidate.Targets & target) != 0 && (includeDeveloperSwitches || !candidate.IsDeveloperSwitch))
            {
                result.Add(candidate);
            }
        }

        return result;
    }

    private static CommandLineSwitch DriveCommand(string name) => new()
    {
        Name = name, Value = SwitchValueKind.Required, ValueName = "drive",
        Targets = CommandLineTargets.App, IsCommand = true, IsDeveloperSwitch = true,
    };
}

/// <summary>What is wrong with a command line.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CommandLineErrorKind>))]
public enum CommandLineErrorKind
{
    /// <summary>A switch that is in no table.</summary>
    UnknownSwitch = 0,

    /// <summary>A switch of the other executable.</summary>
    NotApplicable = 1,

    /// <summary>A switch that needs a value was the last argument or carried an empty value.</summary>
    MissingValue = 2,

    /// <summary>A switch without value carried one (<c>--background=1</c>).</summary>
    UnexpectedValue = 3,

    /// <summary>The value is not one of the accepted values, not a number where one is needed, or malformed.</summary>
    InvalidValue = 4,

    /// <summary>The same switch was given more than once; the first occurrence counts.</summary>
    DuplicateSwitch = 5,

    /// <summary>More than one command switch was given; the first one counts.</summary>
    MultipleCommands = 6,

    /// <summary>An argument that is neither a switch nor the value of one.</summary>
    UnexpectedArgument = 7,
}

/// <summary>One problem found while parsing a command line.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="Argument">The argument at fault, as written.</param>
public sealed record CommandLineError(CommandLineErrorKind Kind, string Argument)
{
    /// <summary>The string key of the message, which takes <see cref="Argument"/> as its one value: <c>cli.error.</c> followed by the dot-separated lower-case words of the kind.</summary>
    [JsonIgnore]
    public string MessageKey => HostingStringKeys.Error(Kind);
}

/// <summary>Where the engine runs, as asked for on the command line of the user interface.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EngineLocation>))]
public enum EngineLocation
{
    /// <summary>In the background engine process, reached through the control channel. The default.</summary>
    Host = 0,

    /// <summary>Inside the user-interface process. For development: drives disappear when the window process ends.</summary>
    InProcess = 1,
}

/// <summary>The start options both executables share.</summary>
public sealed record CommonStartOptions
{
    /// <summary>The options of a start without any of these switches.</summary>
    public static CommonStartOptions Default { get; } = new();

    /// <summary>The data root given with <c>--data-root</c>; <see langword="null"/> for the default.</summary>
    public string? DataRoot { get; init; }

    /// <summary>The instance name given with <c>--instance</c>, normalised by <see cref="InstanceNames.NormalizeInstance"/>; <see langword="null"/> for the default instance.</summary>
    public string? Instance { get; init; }

    /// <summary>The pipe name given with <c>--pipe</c>; <see langword="null"/> to use the naming rule.</summary>
    public string? PipeName { get; init; }

    /// <summary>The log level given with <c>--log-level</c>; <see langword="null"/> to follow the setting.</summary>
    public AppLogLevel? LogLevel { get; init; }
}

/// <summary>The actions a command line can ask the user interface for. The same list as the notification-area menu.</summary>
/// <remarks>The numeric values are stable: commands travel between the processes of a second launch and the running instance.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<AppCommandKind>))]
public enum AppCommandKind
{
    /// <summary>No command: a plain launch. A second launch then shows the main window of the running instance.</summary>
    None = 0,

    /// <summary>Bring the main window to the front.</summary>
    Show = 1,

    /// <summary>Open the add-drive form (<see cref="AppCommand.StorageKey"/> preselects a storage kind).</summary>
    AddDrive = 2,

    /// <summary>Open the properties of <see cref="AppCommand.Drive"/>.</summary>
    EditDrive = 3,

    /// <summary>Connect <see cref="AppCommand.Drive"/>.</summary>
    ConnectDrive = 4,

    /// <summary>Disconnect <see cref="AppCommand.Drive"/>.</summary>
    DisconnectDrive = 5,

    /// <summary>Disconnect every connected drive.</summary>
    DisconnectAll = 6,

    /// <summary>Open <see cref="AppCommand.Drive"/> in the file manager.</summary>
    OpenDrive = 7,

    /// <summary>Open the settings.</summary>
    OpenSettings = 8,

    /// <summary>Lock the application.</summary>
    Lock = 9,

    /// <summary>Check for a newer release.</summary>
    CheckForUpdate = 10,

    /// <summary>Exit the application.</summary>
    Exit = 11,
}

/// <summary>
/// How a command line names a drive: by id, by letter or by name. Resolved against the drive list by the
/// instance that carries the command out.
/// </summary>
public sealed record DriveReference
{
    /// <summary>The text as written, trimmed. Never empty.</summary>
    public required string Text { get; init; }

    /// <summary>The drive id, when <see cref="Text"/> is a GUID in any of the usual spellings; otherwise <see langword="null"/>.</summary>
    public Guid? Id { get; init; }

    /// <summary>The drive letter (upper case), when <see cref="Text"/> is one letter optionally followed by a colon and a backslash; otherwise <see langword="null"/>.</summary>
    public char? Letter { get; init; }

    /// <summary>
    /// Reads a drive reference. Pure.
    /// </summary>
    /// <param name="text">The text as written.</param>
    /// <returns>
    /// <see langword="null"/> for <see langword="null"/> or blank text. Otherwise a reference: with
    /// <see cref="Id"/> for a GUID, with <see cref="Letter"/> for <c>R</c>, <c>R:</c> or <c>R:\</c>, and with
    /// neither for anything else, which is then taken as the drive's name (compared ignoring case; when
    /// several drives match a name, or a one-letter name collides with a letter, the id is the only
    /// unambiguous reference and the command is refused).
    /// </returns>
    public static DriveReference? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string trimmed = text.Trim();
        if (Guid.TryParse(trimmed, out Guid id))
        {
            return new DriveReference { Text = trimmed, Id = id };
        }

        bool letterForm = trimmed.Length == 1
            || (trimmed.Length == 2 && trimmed[1] == ':')
            || (trimmed.Length == 3 && trimmed[1] == ':' && trimmed[2] == '\\');
        if (letterForm && char.IsAsciiLetter(trimmed[0]))
        {
            return new DriveReference { Text = trimmed, Letter = char.ToUpperInvariant(trimmed[0]) };
        }

        return new DriveReference { Text = trimmed };
    }
}

/// <summary>One action asked for on a command line.</summary>
public sealed record AppCommand
{
    /// <summary>The absence of a command.</summary>
    public static AppCommand None { get; } = new();

    /// <summary>The action. Default <see cref="AppCommandKind.None"/>.</summary>
    public AppCommandKind Kind { get; init; }

    /// <summary>The drive the action is about, for the kinds that name one; otherwise <see langword="null"/>.</summary>
    public DriveReference? Drive { get; init; }

    /// <summary>The catalogue key of the storage kind to preselect, for <see cref="AppCommandKind.AddDrive"/>; otherwise <see langword="null"/>.</summary>
    public string? StorageKey { get; init; }
}

/// <summary>The options of a scripted self-test run of the user interface.</summary>
public sealed record SelfTestOptions
{
    /// <summary>The folder for screenshots and the result file; <see langword="null"/> for a new folder below the logs folder.</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>The sections to run, lower case; empty for all. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Sections { get; init; } = [];
}

/// <summary>The parsed command line of the user-interface executable.</summary>
/// <remarks>Produced by <see cref="CommandLineParser.ParseApp"/>; <see cref="ToArguments"/> writes it back in canonical spelling.</remarks>
public sealed record AppCommandLine
{
    /// <summary>The command line without any argument.</summary>
    public static AppCommandLine Default { get; } = new();

    /// <summary><c>--background</c>: do not show the main window at start.</summary>
    public bool Background { get; init; }

    /// <summary><c>--engine</c>: where the engine runs. Default <see cref="EngineLocation.Host"/>.</summary>
    public EngineLocation Engine { get; init; } = EngineLocation.Host;

    /// <summary><c>--automation</c>: run for user-interface automation.</summary>
    public bool Automation { get; init; }

    /// <summary><c>--lang</c>: the culture name to use for this run; <see langword="null"/> to follow the settings.</summary>
    public string? Culture { get; init; }

    /// <summary><c>--saving</c>: show only the saving screen.</summary>
    public bool SavingScreen { get; init; }

    /// <summary><c>--selftest</c> and its companions; <see langword="null"/> for an ordinary run.</summary>
    public SelfTestOptions? SelfTest { get; init; }

    /// <summary>The command switch given; <see cref="AppCommand.None"/> when there is none.</summary>
    public AppCommand Command { get; init; } = AppCommand.None;

    /// <summary>The options shared with the engine executable.</summary>
    public CommonStartOptions Common { get; init; } = CommonStartOptions.Default;

    /// <summary><c>--help</c> was given.</summary>
    public bool ShowHelp { get; init; }

    /// <summary><c>--version</c> was given.</summary>
    public bool ShowVersion { get; init; }

    /// <summary>The problems found, in argument order. Never <see langword="null"/>. A process started with errors reports them and exits with <see cref="ExitCodes.InvalidCommandLine"/>.</summary>
    public IReadOnlyList<CommandLineError> Errors { get; init; } = [];

    /// <summary>True when <see cref="Errors"/> is empty.</summary>
    [JsonIgnore]
    public bool IsValid => Errors.Count == 0;

    /// <summary>Writes the options back as arguments in canonical spelling (errors are not reproduced). Pure.</summary>
    /// <returns>The arguments, one element per argument, unquoted; <see cref="CommandLineFormatter.Join"/> turns them into one command-line text.</returns>
    public IReadOnlyList<string> ToArguments()
    {
        var arguments = new List<string>();
        AddFlag(arguments, CommandLineSwitches.Background, Background);
        if (Engine == EngineLocation.InProcess)
        {
            AddValue(arguments, CommandLineSwitches.Engine, "inproc");
        }

        AddFlag(arguments, CommandLineSwitches.Automation, Automation);
        AddValue(arguments, CommandLineSwitches.Language, Culture);
        AddFlag(arguments, CommandLineSwitches.Saving, SavingScreen);
        if (SelfTest is not null)
        {
            AddFlag(arguments, CommandLineSwitches.SelfTest, true);
            AddValue(arguments, CommandLineSwitches.SelfTestOutput, SelfTest.OutputDirectory);
            AddValue(arguments, CommandLineSwitches.SelfTestOnly, SelfTest.Sections.Count == 0 ? null : string.Join(',', SelfTest.Sections));
        }

        switch (Command.Kind)
        {
            case AppCommandKind.Show:
                AddFlag(arguments, CommandLineSwitches.Show, true);
                break;
            case AppCommandKind.AddDrive:
                AddFlag(arguments, CommandLineSwitches.Add, true);
                if (!string.IsNullOrEmpty(Command.StorageKey))
                {
                    arguments.Add(Command.StorageKey);
                }

                break;
            case AppCommandKind.EditDrive:
                AddValue(arguments, CommandLineSwitches.Edit, Command.Drive?.Text);
                break;
            case AppCommandKind.ConnectDrive:
                AddValue(arguments, CommandLineSwitches.Connect, Command.Drive?.Text);
                break;
            case AppCommandKind.DisconnectDrive:
                AddValue(arguments, CommandLineSwitches.Disconnect, Command.Drive?.Text);
                break;
            case AppCommandKind.DisconnectAll:
                AddFlag(arguments, CommandLineSwitches.DisconnectAll, true);
                break;
            case AppCommandKind.OpenDrive:
                AddValue(arguments, CommandLineSwitches.Open, Command.Drive?.Text);
                break;
            case AppCommandKind.OpenSettings:
                AddFlag(arguments, CommandLineSwitches.Settings, true);
                break;
            case AppCommandKind.Lock:
                AddFlag(arguments, CommandLineSwitches.Lock, true);
                break;
            case AppCommandKind.CheckForUpdate:
                AddFlag(arguments, CommandLineSwitches.CheckUpdate, true);
                break;
            case AppCommandKind.Exit:
                AddFlag(arguments, CommandLineSwitches.Exit, true);
                break;
        }

        AddCommon(arguments, Common);
        AddFlag(arguments, CommandLineSwitches.Help, ShowHelp);
        AddFlag(arguments, CommandLineSwitches.Version, ShowVersion);
        return arguments;
    }

    internal static void AddFlag(List<string> arguments, CommandLineSwitch definition, bool present)
    {
        if (present)
        {
            arguments.Add(definition.Spelling);
        }
    }

    internal static void AddValue(List<string> arguments, CommandLineSwitch definition, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            arguments.Add(definition.Spelling);
            arguments.Add(value);
        }
    }

    internal static void AddCommon(List<string> arguments, CommonStartOptions common)
    {
        AddValue(arguments, CommandLineSwitches.DataRoot, common.DataRoot);
        AddValue(arguments, CommandLineSwitches.Instance, common.Instance);
        AddValue(arguments, CommandLineSwitches.Pipe, common.PipeName);
        AddValue(arguments, CommandLineSwitches.LogLevel, common.LogLevel?.ToString().ToLowerInvariant());
    }
}

/// <summary>What the engine executable was started for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HostCommandKind>))]
public enum HostCommandKind
{
    /// <summary>Run the engine and serve the control channel until asked to shut down. The default.</summary>
    Run = 0,

    /// <summary>Remove the current Windows user's data and start-up entry, then exit.</summary>
    UninstallCleanup = 1,

    /// <summary>Register the file-manager integration for the current Windows user, then exit.</summary>
    RegisterShellIntegration = 2,

    /// <summary>Remove that registration, then exit.</summary>
    UnregisterShellIntegration = 3,
}

/// <summary>The parsed command line of the background engine executable.</summary>
/// <remarks>Produced by <see cref="CommandLineParser.ParseHost"/>; <see cref="ToArguments"/> writes it back in canonical spelling.</remarks>
public sealed record HostCommandLine
{
    /// <summary>The command line without any argument: run the engine.</summary>
    public static HostCommandLine Default { get; } = new();

    /// <summary>What to do. Default <see cref="HostCommandKind.Run"/>.</summary>
    public HostCommandKind Command { get; init; }

    /// <summary><c>--all-users</c>: an explicit, LocalSystem-only opt-in to clean verified other-user profiles during uninstall.</summary>
    public bool CleanupAllUsers { get; init; }

    /// <summary><c>--no-autoconnect</c>: do not connect drives at start.</summary>
    public bool NoAutoConnect { get; init; }

    /// <summary><c>--parent-pid</c>: the process that started the engine; <see langword="null"/> when not given.</summary>
    public int? ParentProcessId { get; init; }

    /// <summary><c>--verbose</c>: write progress of a command to the caller's console.</summary>
    public bool Verbose { get; init; }

    /// <summary>The options shared with the user-interface executable.</summary>
    public CommonStartOptions Common { get; init; } = CommonStartOptions.Default;

    /// <summary><c>--help</c> was given.</summary>
    public bool ShowHelp { get; init; }

    /// <summary><c>--version</c> was given.</summary>
    public bool ShowVersion { get; init; }

    /// <summary>The problems found, in argument order. Never <see langword="null"/>.</summary>
    public IReadOnlyList<CommandLineError> Errors { get; init; } = [];

    /// <summary>True when <see cref="Errors"/> is empty.</summary>
    [JsonIgnore]
    public bool IsValid => Errors.Count == 0;

    /// <summary>Writes the options back as arguments in canonical spelling (errors are not reproduced). Pure.</summary>
    /// <returns>The arguments, one element per argument, unquoted.</returns>
    public IReadOnlyList<string> ToArguments()
    {
        var arguments = new List<string>();
        switch (Command)
        {
            case HostCommandKind.UninstallCleanup:
                AppCommandLine.AddFlag(arguments, CommandLineSwitches.UninstallCleanup, true);
                AppCommandLine.AddFlag(arguments, CommandLineSwitches.AllUsers, CleanupAllUsers);
                break;
            case HostCommandKind.RegisterShellIntegration:
                AppCommandLine.AddFlag(arguments, CommandLineSwitches.RegisterShell, true);
                break;
            case HostCommandKind.UnregisterShellIntegration:
                AppCommandLine.AddFlag(arguments, CommandLineSwitches.UnregisterShell, true);
                break;
        }

        AppCommandLine.AddFlag(arguments, CommandLineSwitches.NoAutoConnect, NoAutoConnect);
        AppCommandLine.AddValue(
            arguments, CommandLineSwitches.ParentProcessId, ParentProcessId?.ToString(CultureInfo.InvariantCulture));
        AppCommandLine.AddFlag(arguments, CommandLineSwitches.Verbose, Verbose);
        AppCommandLine.AddCommon(arguments, Common);
        AppCommandLine.AddFlag(arguments, CommandLineSwitches.Help, ShowHelp);
        AppCommandLine.AddFlag(arguments, CommandLineSwitches.Version, ShowVersion);
        return arguments;
    }

    /// <summary>The command line with which the user interface starts the engine for the same instance and data root as itself.</summary>
    /// <param name="app">The user interface's own command line; must not be <see langword="null"/>.</param>
    /// <param name="parentProcessId">The user interface's process id.</param>
    /// <returns>A run command that carries over <see cref="AppCommandLine.Common"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is <see langword="null"/>.</exception>
    public static HostCommandLine ForApp(AppCommandLine app, int parentProcessId)
    {
        ArgumentNullException.ThrowIfNull(app);
        return new HostCommandLine { Common = app.Common, ParentProcessId = parentProcessId };
    }
}

/// <summary>
/// Turns argument lists into <see cref="AppCommandLine"/> and <see cref="HostCommandLine"/>. Pure: no
/// environment access, no I/O, no exceptions for malformed input - problems are returned as
/// <see cref="CommandLineError"/>s and parsing continues with the next argument.
/// </summary>
/// <remarks>
/// <para><b>Grammar.</b> Every argument is a switch or the value of the switch before it. A switch is
/// written <c>--name</c>; <c>-name</c> and <c>/name</c> are accepted as well. Names are compared ignoring
/// case. A value is the next argument, or follows the name after <c>=</c> (after <c>:</c> too when the
/// switch was written with a slash). A switch with a required value always consumes the next argument,
/// whatever it looks like; a switch with an optional value consumes it only when it does not begin with a
/// hyphen or a slash. There are no positional arguments.</para>
/// <para><b>Repetition.</b> A switch given twice is an error; its first occurrence counts. Of several
/// command switches the first counts.</para>
/// </remarks>
public static class CommandLineParser
{
    /// <summary>Parses the arguments of the user-interface executable.</summary>
    /// <param name="arguments">The arguments without the executable's own path; <see langword="null"/> counts as empty.</param>
    /// <returns>The parsed command line; never <see langword="null"/>.</returns>
    public static AppCommandLine ParseApp(IReadOnlyList<string>? arguments)
    {
        ParsedArguments parsed = Scan(arguments, CommandLineTargets.App);
        var errors = parsed.Errors;

        EngineLocation engine = EngineLocation.Host;
        if (parsed.TryGetValue(CommandLineSwitches.Engine, out string? engineText))
        {
            engine = string.Equals(engineText, "inproc", StringComparison.OrdinalIgnoreCase)
                ? EngineLocation.InProcess
                : EngineLocation.Host;
        }

        SelfTestOptions? selfTest = null;
        bool hasSelfTestDetail = parsed.Has(CommandLineSwitches.SelfTestOutput) || parsed.Has(CommandLineSwitches.SelfTestOnly);
        if (parsed.Has(CommandLineSwitches.SelfTest) || hasSelfTestDetail)
        {
            parsed.TryGetValue(CommandLineSwitches.SelfTestOutput, out string? output);
            parsed.TryGetValue(CommandLineSwitches.SelfTestOnly, out string? only);
            selfTest = new SelfTestOptions { OutputDirectory = output, Sections = SplitList(only) };
        }

        string? culture = null;
        if (parsed.TryGetValue(CommandLineSwitches.Language, out string? cultureText))
        {
            if (IsCultureName(cultureText))
            {
                culture = cultureText;
            }
            else
            {
                errors.Add(new CommandLineError(CommandLineErrorKind.InvalidValue, cultureText ?? string.Empty));
            }
        }

        return new AppCommandLine
        {
            Background = parsed.Has(CommandLineSwitches.Background),
            Engine = engine,
            Automation = parsed.Has(CommandLineSwitches.Automation),
            Culture = culture,
            SavingScreen = parsed.Has(CommandLineSwitches.Saving),
            SelfTest = selfTest,
            Command = BuildAppCommand(parsed),
            Common = BuildCommon(parsed, errors),
            ShowHelp = parsed.Has(CommandLineSwitches.Help),
            ShowVersion = parsed.Has(CommandLineSwitches.Version),
            Errors = errors.AsReadOnly(),
        };
    }

    /// <summary>Parses the arguments of the background engine executable.</summary>
    /// <param name="arguments">The arguments without the executable's own path; <see langword="null"/> counts as empty.</param>
    /// <returns>The parsed command line; never <see langword="null"/>.</returns>
    public static HostCommandLine ParseHost(IReadOnlyList<string>? arguments)
    {
        ParsedArguments parsed = Scan(arguments, CommandLineTargets.Host);
        var errors = parsed.Errors;

        HostCommandKind command = HostCommandKind.Run;
        if (parsed.Command == CommandLineSwitches.UninstallCleanup)
        {
            command = HostCommandKind.UninstallCleanup;
        }
        else if (parsed.Command == CommandLineSwitches.RegisterShell)
        {
            command = HostCommandKind.RegisterShellIntegration;
        }
        else if (parsed.Command == CommandLineSwitches.UnregisterShell)
        {
            command = HostCommandKind.UnregisterShellIntegration;
        }

        if (parsed.Has(CommandLineSwitches.AllUsers) && command != HostCommandKind.UninstallCleanup)
        {
            errors.Add(new CommandLineError(CommandLineErrorKind.UnexpectedArgument, "--all-users"));
        }

        int? parentProcessId = null;
        if (parsed.TryGetValue(CommandLineSwitches.ParentProcessId, out string? parentText))
        {
            if (int.TryParse(parentText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedId) && parsedId > 0)
            {
                parentProcessId = parsedId;
            }
            else
            {
                errors.Add(new CommandLineError(CommandLineErrorKind.InvalidValue, parentText ?? string.Empty));
            }
        }

        return new HostCommandLine
        {
            Command = command,
            CleanupAllUsers = parsed.Has(CommandLineSwitches.AllUsers),
            NoAutoConnect = parsed.Has(CommandLineSwitches.NoAutoConnect),
            ParentProcessId = parentProcessId,
            Verbose = parsed.Has(CommandLineSwitches.Verbose),
            Common = BuildCommon(parsed, errors),
            ShowHelp = parsed.Has(CommandLineSwitches.Help),
            ShowVersion = parsed.Has(CommandLineSwitches.Version),
            Errors = errors.AsReadOnly(),
        };
    }

    private static AppCommand BuildAppCommand(ParsedArguments parsed)
    {
        CommandLineSwitch? command = parsed.Command;
        if (command is null)
        {
            return AppCommand.None;
        }

        parsed.TryGetValue(command, out string? value);
        if (command == CommandLineSwitches.Add)
        {
            return new AppCommand { Kind = AppCommandKind.AddDrive, StorageKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim() };
        }

        AppCommandKind kind =
            command == CommandLineSwitches.Show ? AppCommandKind.Show
            : command == CommandLineSwitches.Edit ? AppCommandKind.EditDrive
            : command == CommandLineSwitches.Connect ? AppCommandKind.ConnectDrive
            : command == CommandLineSwitches.Disconnect ? AppCommandKind.DisconnectDrive
            : command == CommandLineSwitches.DisconnectAll ? AppCommandKind.DisconnectAll
            : command == CommandLineSwitches.Open ? AppCommandKind.OpenDrive
            : command == CommandLineSwitches.Settings ? AppCommandKind.OpenSettings
            : command == CommandLineSwitches.Lock ? AppCommandKind.Lock
            : command == CommandLineSwitches.CheckUpdate ? AppCommandKind.CheckForUpdate
            : command == CommandLineSwitches.Exit ? AppCommandKind.Exit
            : AppCommandKind.None;

        if (command.Value != SwitchValueKind.Required)
        {
            return new AppCommand { Kind = kind };
        }

        // A missing value was already reported by the scan and never reaches this point.
        DriveReference? drive = DriveReference.Parse(value);
        return drive is null ? AppCommand.None : new AppCommand { Kind = kind, Drive = drive };
    }

    private static CommonStartOptions BuildCommon(ParsedArguments parsed, List<CommandLineError> errors)
    {
        parsed.TryGetValue(CommandLineSwitches.DataRoot, out string? dataRoot);
        if (dataRoot is not null && !Path.IsPathFullyQualified(dataRoot))
        {
            errors.Add(new CommandLineError(CommandLineErrorKind.InvalidValue, dataRoot));
            dataRoot = null;
        }

        string? instance = null;
        if (parsed.TryGetValue(CommandLineSwitches.Instance, out string? instanceText))
        {
            instance = InstanceNames.NormalizeInstance(instanceText);
            if (instance is null)
            {
                errors.Add(new CommandLineError(CommandLineErrorKind.InvalidValue, instanceText ?? string.Empty));
            }
        }

        parsed.TryGetValue(CommandLineSwitches.Pipe, out string? pipe);
        if (pipe is not null && !InstanceNames.IsValidPipeName(pipe))
        {
            errors.Add(new CommandLineError(CommandLineErrorKind.InvalidValue, pipe));
            pipe = null;
        }

        AppLogLevel? logLevel = null;
        if (parsed.TryGetValue(CommandLineSwitches.LogLevel, out string? levelText)
            && Enum.TryParse(levelText, ignoreCase: true, out AppLogLevel level)
            && Enum.IsDefined(level))
        {
            logLevel = level;
        }

        return new CommonStartOptions { DataRoot = dataRoot, Instance = instance, PipeName = pipe, LogLevel = logLevel };
    }

    private static ParsedArguments Scan(IReadOnlyList<string>? arguments, CommandLineTargets target)
    {
        var parsed = new ParsedArguments();
        if (arguments is null)
        {
            return parsed;
        }

        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index] ?? string.Empty;
            if (!TrySplitSwitch(argument, out string name, out string? inlineValue))
            {
                parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.UnexpectedArgument, argument));
                continue;
            }

            CommandLineSwitch? definition = CommandLineSwitches.Find(name);
            if (definition is null)
            {
                parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.UnknownSwitch, argument));
                continue;
            }

            string? value = inlineValue;
            if (definition.Value == SwitchValueKind.None)
            {
                if (inlineValue is not null)
                {
                    parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.UnexpectedValue, argument));
                    continue;
                }
            }
            else if (value is null && index + 1 < arguments.Count)
            {
                string next = arguments[index + 1] ?? string.Empty;
                if (definition.Value == SwitchValueKind.Required || !LooksLikeSwitch(next))
                {
                    value = next;
                    index++;
                }
            }

            if ((definition.Targets & target) == 0)
            {
                parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.NotApplicable, argument));
                continue;
            }

            if (definition.Value == SwitchValueKind.Required && string.IsNullOrWhiteSpace(value))
            {
                parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.MissingValue, argument));
                continue;
            }

            if (value is not null && definition.AllowedValues.Count > 0 && !IsAllowed(definition, value))
            {
                parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.InvalidValue, value));
                continue;
            }

            if (parsed.Has(definition))
            {
                parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.DuplicateSwitch, argument));
                continue;
            }

            if (definition.IsCommand)
            {
                if (parsed.Command is not null)
                {
                    parsed.Errors.Add(new CommandLineError(CommandLineErrorKind.MultipleCommands, argument));
                    continue;
                }

                parsed.Command = definition;
            }

            parsed.Values[definition] = value;
        }

        return parsed;
    }

    private static bool TrySplitSwitch(string argument, out string name, out string? value)
    {
        name = string.Empty;
        value = null;

        int prefixLength;
        bool slash = false;
        if (argument.StartsWith("--", StringComparison.Ordinal))
        {
            prefixLength = 2;
        }
        else if (argument.Length > 1 && argument[0] == '-')
        {
            prefixLength = 1;
        }
        else if (argument.Length > 1 && argument[0] == '/')
        {
            prefixLength = 1;
            slash = true;
        }
        else
        {
            return false;
        }

        if (argument.Length <= prefixLength || !(char.IsAsciiLetter(argument[prefixLength]) || argument[prefixLength] == '?'))
        {
            return false;
        }

        string body = argument[prefixLength..];
        int separator = slash ? body.IndexOfAny(['=', ':']) : body.IndexOf('=');
        if (separator < 0)
        {
            name = body;
        }
        else
        {
            name = body[..separator];
            value = body[(separator + 1)..];
        }

        return true;
    }

    private static bool LooksLikeSwitch(string argument) =>
        argument.Length > 1 && argument[0] is '-' or '/';

    private static bool IsAllowed(CommandLineSwitch definition, string value)
    {
        foreach (string allowed in definition.AllowedValues)
        {
            if (string.Equals(allowed, value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCultureName(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > LanguageSettings.MaxLanguageLength)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return char.IsAsciiLetter(text[0]);
    }

    private static IReadOnlyList<string> SplitList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var items = new List<string>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            items.Add(part.ToLowerInvariant());
        }

        return items.AsReadOnly();
    }

    private sealed class ParsedArguments
    {
        public Dictionary<CommandLineSwitch, string?> Values { get; } = new(ReferenceEqualityComparer.Instance);

        public List<CommandLineError> Errors { get; } = [];

        public CommandLineSwitch? Command { get; set; }

        public bool Has(CommandLineSwitch definition) => Values.ContainsKey(definition);

        public bool TryGetValue(CommandLineSwitch definition, out string? value) =>
            Values.TryGetValue(definition, out value) && value is not null;
    }
}

/// <summary>Builds command-line text from arguments, following the quoting rules of the Windows C runtime. Pure.</summary>
public static class CommandLineFormatter
{
    /// <summary>Quotes one argument when it needs quoting.</summary>
    /// <param name="argument">The argument; must not be <see langword="null"/>.</param>
    /// <returns>
    /// The argument unchanged when it is not empty and contains no space, tab or double quote; otherwise
    /// enclosed in double quotes, with embedded quotes escaped by a backslash and backslashes that precede a
    /// quote (or the closing quote) doubled.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="argument"/> is <see langword="null"/>.</exception>
    public static string Quote(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(' ', '\t', '"') < 0)
        {
            return argument;
        }

        var builder = new StringBuilder(argument.Length + 2);
        builder.Append('"');
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
            }
            else
            {
                builder.Append('\\', backslashes);
            }

            backslashes = 0;
            builder.Append(c);
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>Joins arguments into one command-line text.</summary>
    /// <param name="arguments">The arguments; must not be <see langword="null"/>.</param>
    /// <returns>The quoted arguments separated by single spaces; empty for no arguments.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public static string Join(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var builder = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(Quote(argument));
        }

        return builder.ToString();
    }
}

/// <summary>The exit codes of both executables.</summary>
public static class ExitCodes
{
    /// <summary>Success. Also the code of a second launch that handed its request to the running instance.</summary>
    public const int Success = 0;

    /// <summary>A failure without a more specific code.</summary>
    public const int Failure = 1;

    /// <summary>The command line had errors; nothing was done.</summary>
    public const int InvalidCommandLine = 2;

    /// <summary>The engine could not be started or reached.</summary>
    public const int EngineUnavailable = 3;

    /// <summary>The running instance did not answer a second launch in time.</summary>
    public const int InstanceNotResponding = 4;

    /// <summary>The command reached the running instance and was refused or failed there (unknown drive, application locked, operation failed).</summary>
    public const int CommandFailed = 5;

    /// <summary>The self-test ran and found failures.</summary>
    public const int SelfTestFailed = 6;

    /// <summary>The engine executable was started while an engine of the same user, session and instance is already running.</summary>
    public const int AlreadyRunning = 7;

    /// <summary>A clean-up or registration command could not be completed.</summary>
    public const int MaintenanceFailed = 8;

    /// <summary>The process ended because of an unhandled error; a crash dump may have been written.</summary>
    public const int Crashed = 70;
}

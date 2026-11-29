namespace Drivio.Core.Hosting;

/// <summary>
/// Every string key the hosting contracts produce: the help text of each command-line switch, the messages
/// for a command line that cannot be read, and the answers a second launch gets from the running instance.
/// All of them are texts for a console; none is shown in a window.
/// </summary>
/// <remarks>
/// Keys are dot-separated lower-case words of letters and digits. The key of a switch is derived from its
/// name (<see cref="CommandLineSwitch.DescriptionKey"/>); <see cref="All"/> lists the keys of every switch
/// of <see cref="CommandLineSwitches.All"/> together with the constants declared here.
/// </remarks>
public static class HostingStringKeys
{
    /// <summary>Every key introduced by the hosting contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The message key of a command-line problem.</summary>
    /// <param name="kind">What is wrong.</param>
    /// <returns>A key of <see cref="CommandLine"/>; the key of <see cref="CommandLineErrorKind.UnexpectedArgument"/> for undefined values.</returns>
    public static string Error(CommandLineErrorKind kind) => kind switch
    {
        CommandLineErrorKind.UnknownSwitch => CommandLine.UnknownSwitch,
        CommandLineErrorKind.NotApplicable => CommandLine.NotApplicable,
        CommandLineErrorKind.MissingValue => CommandLine.MissingValue,
        CommandLineErrorKind.UnexpectedValue => CommandLine.UnexpectedValue,
        CommandLineErrorKind.InvalidValue => CommandLine.InvalidValue,
        CommandLineErrorKind.DuplicateSwitch => CommandLine.DuplicateSwitch,
        CommandLineErrorKind.MultipleCommands => CommandLine.MultipleCommands,
        _ => CommandLine.UnexpectedArgument,
    };

    /// <summary>The message key for an activation the running instance did not accept.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <returns>A key of <see cref="Activation"/>; <see langword="null"/> for <see cref="ActivationOutcome.Accepted"/> and, for <see cref="ActivationOutcome.Refused"/>, the general key - the running instance normally names a more specific one in <see cref="ActivationResponse.MessageKey"/>.</returns>
    public static string? ActivationMessage(ActivationOutcome outcome) => outcome switch
    {
        ActivationOutcome.Refused => Activation.Refused,
        ActivationOutcome.VersionMismatch => Activation.VersionMismatch,
        ActivationOutcome.ShuttingDown => Activation.ShuttingDown,
        _ => null,
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (CommandLineSwitch definition in CommandLineSwitches.All)
        {
            keys.Add(definition.DescriptionKey);
        }

        foreach (string key in CommandLine.All.Concat(Activation.All))
        {
            keys.Add(key);
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Messages for a command line that cannot be read, written to the console of the caller. Each takes one value: the argument at fault.</summary>
    public static class CommandLine
    {
        /// <summary>Prefix of the help-text key of a switch; the switch name follows with its hyphens replaced by full stops.</summary>
        public const string SwitchPrefix = "cli.switch.";

        /// <summary>Console message: the switch is not known. Argument: the argument as written.</summary>
        public const string UnknownSwitch = "cli.error.unknown.switch";

        /// <summary>Console message: the switch belongs to the other executable. Argument: the argument as written.</summary>
        public const string NotApplicable = "cli.error.not.applicable";

        /// <summary>Console message: the switch needs a value. Argument: the argument as written.</summary>
        public const string MissingValue = "cli.error.missing.value";

        /// <summary>Console message: the switch takes no value. Argument: the argument as written.</summary>
        public const string UnexpectedValue = "cli.error.unexpected.value";

        /// <summary>Console message: the value of the switch is not acceptable. Argument: the argument as written.</summary>
        public const string InvalidValue = "cli.error.invalid.value";

        /// <summary>Console message: the switch was given more than once. Argument: the argument as written.</summary>
        public const string DuplicateSwitch = "cli.error.duplicate.switch";

        /// <summary>Console message: more than one command was given. Argument: the argument as written.</summary>
        public const string MultipleCommands = "cli.error.multiple.commands";

        /// <summary>Console message: the argument is neither a switch nor the value of one. Argument: the argument as written.</summary>
        public const string UnexpectedArgument = "cli.error.unexpected.argument";

        internal static IReadOnlyList<string> All { get; } =
        [
            UnknownSwitch, NotApplicable, MissingValue, UnexpectedValue, InvalidValue, DuplicateSwitch, MultipleCommands,
            UnexpectedArgument,
        ];
    }

    /// <summary>What a second launch writes to its console when the running instance did not carry its command out (<see cref="ActivationResponse.MessageKey"/>).</summary>
    public static class Activation
    {
        /// <summary>Console message: the running application refused the command.</summary>
        public const string Refused = "activation.refused";

        /// <summary>Console message: the command was refused because the application is locked.</summary>
        public const string RefusedLocked = "activation.refused.locked";

        /// <summary>Console message: no drive matches the given name, letter or id. Argument: the text given.</summary>
        public const string RefusedDriveNotFound = "activation.refused.drive.not.found";

        /// <summary>Console message: more than one drive matches the given name. Argument: the text given.</summary>
        public const string RefusedDriveAmbiguous = "activation.refused.drive.ambiguous";

        /// <summary>Console message: the command is not possible right now (the drive is busy, the application is exiting).</summary>
        public const string RefusedNotPossible = "activation.refused.not.possible";

        /// <summary>Console message: the running application is of another version; close it and start again.</summary>
        public const string VersionMismatch = "activation.version.mismatch";

        /// <summary>Console message: the running application is closing; try again in a moment.</summary>
        public const string ShuttingDown = "activation.shutting.down";

        internal static IReadOnlyList<string> All { get; } =
        [
            Refused, RefusedLocked, RefusedDriveNotFound, RefusedDriveAmbiguous, RefusedNotPossible, VersionMismatch,
            ShuttingDown,
        ];
    }
}

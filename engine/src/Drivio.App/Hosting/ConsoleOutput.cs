using System.IO;
using System.Text;
using Drivio.App.Interop;
using Drivio.Core.Hosting;
using Drivio.Localization;

namespace Drivio.App.Hosting;

/// <summary>
/// What the window application writes to the console of the program that started it: the help, the version,
/// command-line errors and the answer of the running instance to a second launch. A window application has no
/// console of its own; it attaches to the caller's when there is one, and writes nothing otherwise.
/// </summary>
internal static class ConsoleOutput
{
    private const int AttachParentProcess = -1;

    /// <summary>The help text of the user-interface executable (ordinary switches only).</summary>
    /// <param name="localizer">The texts.</param>
    /// <returns>The text.</returns>
    public static string BuildHelp(ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var text = new StringBuilder();
        text.Append(AppEnvironment.ProductName).Append(' ').AppendLine(AppEnvironment.GetProductVersion()).AppendLine();
        foreach (CommandLineSwitch definition in CommandLineSwitches.For(CommandLineTargets.App, includeDeveloperSwitches: false))
        {
            string spelling = definition.Spelling + (definition.ValueName is { } value
                ? definition.Value == SwitchValueKind.Optional ? $" [{value}]" : $" <{value}>"
                : string.Empty);
            text.Append("  ").Append(spelling.PadRight(28)).AppendLine(localizer[definition.DescriptionKey]);
        }

        return text.ToString();
    }

    /// <summary>The lines that describe command-line errors.</summary>
    /// <param name="commandLine">The parsed command line.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>One line per error.</returns>
    public static IReadOnlyList<string> BuildErrors(AppCommandLine commandLine, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(localizer);
        return [.. commandLine.Errors.Select(error => localizer.Format(error.MessageKey, error.Argument))];
    }

    /// <summary>Writes lines to the caller's console, when there is one.</summary>
    /// <param name="lines">The lines.</param>
    /// <param name="error">True to write to the error stream.</param>
    public static void Write(IEnumerable<string> lines, bool error = false)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (!NativeMethods.AttachConsole(AttachParentProcess))
        {
            return;
        }

        TextWriter writer = error ? Console.Error : Console.Out;
        writer.WriteLine();
        foreach (string line in lines)
        {
            writer.WriteLine(line);
        }

        writer.Flush();
    }
}

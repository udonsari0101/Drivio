using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;

namespace Drivio.Localization;

/// <summary>
/// Texts for the values and records the contracts hand to the user interface: sizes, speeds, percentages,
/// lengths of time, failures, notifications and notices.
/// </summary>
public static class LocalizerExtensions
{
    /// <summary>A size in the language in force: <c>512 bytes</c>, <c>1.5 KB</c>, <c>12.3 MB</c>, <c>123 GB</c> (binary units, three significant digits, cut rather than rounded).</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="bytes">The size in bytes; a negative size is shown with a minus sign.</param>
    /// <returns>The text.</returns>
    public static string FormatSize(this ILocalizer localizer, long bytes)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return TextValues.FormatSize(key => localizer[key], localizer.Culture, bytes);
    }

    /// <summary>A speed in the language in force: a size per second (<c>1.5 MB/s</c>).</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="bytesPerSecond">Bytes per second.</param>
    /// <returns>The text.</returns>
    public static string FormatSpeed(this ILocalizer localizer, long bytesPerSecond)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return TextValues.FormatSpeed(key => localizer[key], localizer.Culture, bytesPerSecond);
    }

    /// <summary>A percentage in whole per cent, cut towards zero (<c>99 %</c> for 99.9).</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="percent">The percentage (50 for half); a value that is not a number reads as 0.</param>
    /// <returns>The text.</returns>
    public static string FormatPercent(this ILocalizer localizer, double percent)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return TextValues.FormatPercent(key => localizer[key], localizer.Culture, percent);
    }

    /// <summary>A length of time in at most two units (<c>5 min 3 s</c>, <c>2 h</c>, <c>1 d 4 h</c>); below one second the text for "a moment".</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="duration">The length; cut to whole seconds; a negative length reads as zero.</param>
    /// <returns>The text.</returns>
    public static string FormatDuration(this ILocalizer localizer, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return TextValues.FormatDuration(key => localizer[key], localizer.Culture, duration);
    }

    /// <summary>The entries of a list in one line, separated as the language separates them (<see cref="UiStringKeys.Common.ListSeparator"/>).</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="entries">The entries, already in the language in force.</param>
    /// <returns>The line; empty for no entries.</returns>
    public static string JoinList(this ILocalizer localizer, IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(entries);
        return string.Join(localizer[UiStringKeys.Common.ListSeparator], entries);
    }

    /// <summary>The text of a failure the engine reports: the text of its message key with its arguments.</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="error">The failure.</param>
    /// <returns>The text. The English diagnostic <see cref="EngineError.Message"/> is not part of it.</returns>
    public static string GetText(this ILocalizer localizer, EngineError error)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(error);
        return localizer.Format(error.MessageKey, error.Arguments);
    }

    /// <summary>
    /// The text of a notification of a mounted drive, with every value it names: the item's path, the
    /// program, the text of the status, the operation's name, sizes as sizes, and the further arguments
    /// (<see cref="FileSystemStringKeys.GetNotificationArguments"/>).
    /// </summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="notification">The notification.</param>
    /// <returns>The text.</returns>
    public static string GetText(this ILocalizer localizer, EngineNotification notification)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(notification);

        var values = new Dictionary<string, string>(notification.Arguments, StringComparer.Ordinal);
        if (notification.Path is { } path)
        {
            values[FileSystemStringKeys.Arguments.Path] = path;
        }

        if (notification.ProcessName is { } process)
        {
            values[FileSystemStringKeys.Arguments.Process] = process;
        }

        if (notification.Status is { } status)
        {
            values[FileSystemStringKeys.Arguments.Status] = localizer[status.GetMessageKey()];
        }

        if (values.TryGetValue(FileSystemStringKeys.Arguments.Operation, out string? operation))
        {
            values[FileSystemStringKeys.Arguments.Operation] = localizer[GetOperationKey(operation)];
        }

        return localizer.Format(notification.MessageKey, values);
    }

    /// <summary>The title of a notification of a mounted drive (<see cref="FileSystemStringKeys.NotificationTitle"/>).</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="notification">The notification.</param>
    /// <returns>The title; for a kind this version does not know, the default title of its severity.</returns>
    public static string GetTitle(this ILocalizer localizer, EngineNotification notification)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(notification);
        return TitleOrDefault(localizer, FileSystemStringKeys.NotificationTitle(notification.Kind), notification.Severity);
    }

    /// <summary>
    /// The text of a notice of the engine: the text of the forwarded notification for a notice about a
    /// mounted drive, otherwise the text of <see cref="EngineNotice.MessageKey"/> filled from
    /// <see cref="EngineNotice.Arguments"/> (and <see cref="EngineNotice.Path"/> as <c>path</c>).
    /// </summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="notice">The notice.</param>
    /// <returns>The text.</returns>
    public static string GetText(this ILocalizer localizer, EngineNotice notice)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(notice);

        if (notice.Volume is { } notification)
        {
            return localizer.GetText(notification);
        }

        IReadOnlyDictionary<string, string> values = notice.Arguments;
        if (notice.Path is { } path && !values.ContainsKey(FileSystemStringKeys.Arguments.Path))
        {
            values = new Dictionary<string, string>(values, StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Path] = path };
        }

        return localizer.Format(notice.MessageKey, values);
    }

    /// <summary>The title of a notice of the engine: the notification's title for a notice about a mounted drive, otherwise the key of the kind with <c>.title</c> appended.</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="notice">The notice.</param>
    /// <returns>The title; for a kind this version does not know, the default title of its severity.</returns>
    public static string GetTitle(this ILocalizer localizer, EngineNotice notice)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(notice);

        if (notice.Volume is { } notification)
        {
            return localizer.GetTitle(notification);
        }

        return TitleOrDefault(localizer, EngineNotice.GetMessageKey(notice.Kind) + FileSystemStringKeys.TitleSuffix, notice.Severity);
    }

    /// <summary>The key of the name of an operation as notifications pass it in their <c>operation</c> value.</summary>
    /// <param name="operation">The value: <c>copy</c>, <c>move</c>, <c>delete</c>, <c>lock</c>, <c>unlock</c>, <c>check.out</c>, <c>check.in</c> or <c>undo.check.out</c>.</param>
    /// <returns>A key of <see cref="UiStringKeys.Operation"/>; <see cref="UiStringKeys.Operation.Unknown"/> for any other value.</returns>
    public static string GetOperationKey(string? operation) => operation switch
    {
        "copy" => UiStringKeys.Operation.Copy,
        "move" => UiStringKeys.Operation.Move,
        "delete" => UiStringKeys.Operation.Delete,
        "lock" => UiStringKeys.Operation.Lock,
        "unlock" => UiStringKeys.Operation.Unlock,
        "check.out" => UiStringKeys.Operation.CheckOut,
        "check.in" => UiStringKeys.Operation.CheckIn,
        "undo.check.out" => UiStringKeys.Operation.UndoCheckOut,
        _ => UiStringKeys.Operation.Unknown,
    };

    private static string TitleOrDefault(ILocalizer localizer, string titleKey, NotificationSeverity severity)
    {
        if (localizer.TryGetText(titleKey, out string? title))
        {
            return title;
        }

        return localizer[severity switch
        {
            NotificationSeverity.Error => UiStringKeys.Dialog.ErrorTitle,
            NotificationSeverity.Warning => UiStringKeys.Dialog.WarningTitle,
            _ => UiStringKeys.Dialog.InformationTitle,
        }];
    }
}

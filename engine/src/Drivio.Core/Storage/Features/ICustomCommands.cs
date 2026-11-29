namespace Drivio.Core.Storage;

/// <summary>What a provider command does when invoked, which decides how the shell or the application presents it.</summary>
public enum ProviderCommandKind
{
    /// <summary>Runs an action on the service; the result may carry a message.</summary>
    Action = 0,

    /// <summary>Produces a file to save locally (for example a native document exported to an office format); the result carries <see cref="ProviderCommandResult.Download"/>.</summary>
    Download = 1,

    /// <summary>Puts <see cref="ProviderCommand.Link"/> on the clipboard; nothing is invoked on the provider.</summary>
    CopyLink = 2,

    /// <summary>Opens <see cref="ProviderCommand.Link"/> in the browser; nothing is invoked on the provider.</summary>
    OpenLink = 3,

    /// <summary>A group that only holds <see cref="ProviderCommand.Children"/> (sub-menu).</summary>
    Group = 4,

    /// <summary>A separator line between commands.</summary>
    Separator = 5,
}

/// <summary>The selections a command applies to. Flags combine.</summary>
[Flags]
public enum CommandTargets
{
    /// <summary>Never offered.</summary>
    None = 0,

    /// <summary>Exactly one file.</summary>
    SingleFile = 1 << 0,

    /// <summary>Exactly one folder.</summary>
    SingleFolder = 1 << 1,

    /// <summary>Two or more files.</summary>
    MultipleFiles = 1 << 2,

    /// <summary>Two or more folders.</summary>
    MultipleFolders = 1 << 3,

    /// <summary>A mix of files and folders.</summary>
    Mixed = 1 << 4,

    /// <summary>The root folder of the drive (also the background of the root).</summary>
    RootFolder = 1 << 5,

    /// <summary>Exactly one native document (<see cref="ItemKind.NativeDocument"/>).</summary>
    NativeDocument = 1 << 6,

    /// <summary>
    /// Exactly one internet shortcut (a <c>.url</c> file). An additive, more-specific target emitted alongside
    /// <see cref="SingleFile"/> - like <see cref="NativeDocument"/> - so a <c>.url</c> still receives every
    /// generic single-file command through its <see cref="SingleFile"/> bit, plus any <c>.url</c>-scoped entry.
    /// Deliberately not part of <see cref="AnyItems"/>.
    /// </summary>
    UrlFile = 1 << 7,

    /// <summary>Any single file or folder.</summary>
    SingleItem = SingleFile | SingleFolder,

    /// <summary>Any selection of files and folders.</summary>
    AnyItems = SingleFile | SingleFolder | MultipleFiles | MultipleFolders | Mixed,
}

/// <summary>Where the host should run a command.</summary>
public enum CommandExecution
{
    /// <summary>Short: run while showing a wait cursor.</summary>
    Inline = 0,

    /// <summary>Longer: run with a visible progress indication the user can cancel.</summary>
    WithProgress = 1,

    /// <summary>Long: run in the background and notify on completion.</summary>
    Background = 2,
}

/// <summary>The question a command asks before it runs.</summary>
public enum CommandPromptStyle
{
    /// <summary>OK and Cancel.</summary>
    OkCancel = 0,

    /// <summary>Yes and No.</summary>
    YesNo = 1,

    /// <summary>Yes, No and Cancel.</summary>
    YesNoCancel = 2,

    /// <summary>A text input with OK and Cancel.</summary>
    Text = 3,

    /// <summary>A text input and a check box, with OK and Cancel.</summary>
    TextWithCheckBox = 4,
}

/// <summary>The icon shown with a command prompt.</summary>
public enum CommandPromptIcon
{
    /// <summary>No icon.</summary>
    None = 0,

    /// <summary>Information.</summary>
    Information = 1,

    /// <summary>Warning.</summary>
    Warning = 2,

    /// <summary>Question.</summary>
    Question = 3,

    /// <summary>Error.</summary>
    Error = 4,
}

/// <summary>The button the user chose in a command prompt.</summary>
public enum CommandPromptButton
{
    /// <summary>OK.</summary>
    Ok = 0,

    /// <summary>Cancel: the command is not invoked.</summary>
    Cancel = 1,

    /// <summary>Yes.</summary>
    Yes = 2,

    /// <summary>No: the command is invoked and decides what "no" means.</summary>
    No = 3,
}

/// <summary>A confirmation or input a command needs before it runs. Shown by the host; the answer is passed back in <see cref="ProviderCommandInvocation.Answer"/>.</summary>
public sealed record ProviderCommandPrompt
{
    /// <summary>Which buttons and inputs the prompt has.</summary>
    public CommandPromptStyle Style { get; init; }

    /// <summary>String key of the prompt title.</summary>
    public required string TitleKey { get; init; }

    /// <summary>String key of the prompt text.</summary>
    public required string MessageKey { get; init; }

    /// <summary>The icon.</summary>
    public CommandPromptIcon Icon { get; init; }

    /// <summary>The button that is preselected.</summary>
    public CommandPromptButton DefaultButton { get; init; }

    /// <summary>For the text styles: number of lines of the input box (1 = single line).</summary>
    public int InputLines { get; init; } = 1;

    /// <summary>For the text styles: whether an empty input is refused.</summary>
    public bool InputRequired { get; init; }

    /// <summary>For the text styles: longest accepted input in characters.</summary>
    public int MaxInputLength { get; init; } = 1000;

    /// <summary>For the text styles: the text the input starts with; <c>null</c> for empty.</summary>
    public string? InitialText { get; init; }

    /// <summary>For <see cref="CommandPromptStyle.TextWithCheckBox"/>: string key of the check-box caption.</summary>
    public string? CheckBoxLabelKey { get; init; }

    /// <summary>For <see cref="CommandPromptStyle.TextWithCheckBox"/>: whether the box starts checked.</summary>
    public bool CheckBoxDefault { get; init; }
}

/// <summary>What the user answered in a command prompt.</summary>
/// <param name="Button">The chosen button; never <see cref="CommandPromptButton.Cancel"/> (a cancelled prompt does not invoke).</param>
/// <param name="Text">The text input; <c>null</c> for styles without one.</param>
/// <param name="IsChecked">The state of the check box; <c>false</c> for styles without one.</param>
public sealed record CommandPromptAnswer(CommandPromptButton Button, string? Text = null, bool IsChecked = false);

/// <summary>One service-specific command a provider offers for a selection.</summary>
public sealed record ProviderCommand
{
    /// <summary>Identifier of the command, stable for the provider family; passed back in <see cref="ProviderCommandInvocation.CommandKey"/>. Empty for separators.</summary>
    public required string Key { get; init; }

    /// <summary>What the command does.</summary>
    public ProviderCommandKind Kind { get; init; }

    /// <summary>String key of the caption. <c>null</c> for separators and when <see cref="Title"/> is given.</summary>
    public string? TitleKey { get; init; }

    /// <summary>A caption supplied by the service itself (already in the service's language), used when there is no <see cref="TitleKey"/>.</summary>
    public string? Title { get; init; }

    /// <summary>The selections the command is offered for.</summary>
    public CommandTargets Targets { get; init; } = CommandTargets.SingleItem;

    /// <summary>Opaque argument that travels with the command (for example an export format); passed back on invocation.</summary>
    public string? Parameter { get; init; }

    /// <summary>How long the command is expected to take.</summary>
    public CommandExecution Execution { get; init; }

    /// <summary>A question to ask first; <c>null</c> to run at once.</summary>
    public ProviderCommandPrompt? Prompt { get; init; }

    /// <summary>For <see cref="ProviderCommandKind.CopyLink"/> and <see cref="ProviderCommandKind.OpenLink"/>: the address.</summary>
    public Uri? Link { get; init; }

    /// <summary>For <see cref="ProviderCommandKind.Group"/>: the commands of the sub-menu; empty otherwise.</summary>
    public IReadOnlyList<ProviderCommand> Children { get; init; } = [];
}

/// <summary>The request to run a command.</summary>
public sealed record ProviderCommandInvocation
{
    /// <summary><see cref="ProviderCommand.Key"/> of the command.</summary>
    public required string CommandKey { get; init; }

    /// <summary><see cref="ProviderCommand.Parameter"/> of the command, unchanged.</summary>
    public string? Parameter { get; init; }

    /// <summary>The selected items the command applies to; the drive's root handle for a root-folder command.</summary>
    public required IReadOnlyList<ItemId> Items { get; init; }

    /// <summary>The answer to <see cref="ProviderCommand.Prompt"/>; <c>null</c> when the command has no prompt.</summary>
    public CommandPromptAnswer? Answer { get; init; }
}

/// <summary>A file produced by a <see cref="ProviderCommandKind.Download"/> command. The caller owns and disposes <see cref="Content"/>.</summary>
public sealed class CommandDownload : IAsyncDisposable
{
    /// <summary>Wraps the produced content.</summary>
    /// <param name="content">Forward-only stream of the file.</param>
    /// <param name="suggestedName">File name to propose in the save dialog, with extension, already free of path separators.</param>
    /// <param name="mimeType">MIME type when known.</param>
    /// <param name="length">Size in bytes when known.</param>
    public CommandDownload(Stream content, string suggestedName, string? mimeType = null, long? length = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrEmpty(suggestedName);
        Content = content;
        SuggestedName = suggestedName;
        MimeType = mimeType;
        Length = length;
    }

    /// <summary>The file content.</summary>
    public Stream Content { get; }

    /// <summary>File name to propose, with extension.</summary>
    public string SuggestedName { get; }

    /// <summary>MIME type; <c>null</c> when unknown.</summary>
    public string? MimeType { get; }

    /// <summary>Size in bytes; <c>null</c> when unknown.</summary>
    public long? Length { get; }

    /// <summary>Disposes <see cref="Content"/>.</summary>
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>What a command produced.</summary>
public sealed record ProviderCommandResult
{
    /// <summary>A result without message, link or download.</summary>
    public static ProviderCommandResult Done { get; } = new();

    /// <summary>String key of a message to show; <c>null</c> for none.</summary>
    public string? MessageKey { get; init; }

    /// <summary>A message supplied by the service itself to show as is; <c>null</c> for none.</summary>
    public string? Message { get; init; }

    /// <summary>An address the command produced (to copy or open); <c>null</c> for none.</summary>
    public Uri? Link { get; init; }

    /// <summary>For <see cref="ProviderCommandKind.Download"/>: the produced file; the caller disposes it.</summary>
    public CommandDownload? Download { get; init; }

    /// <summary>Folders whose listing changed through the command and should be refreshed; empty when nothing changed.</summary>
    public IReadOnlyList<ItemId> ChangedFolders { get; init; } = [];
}

/// <summary>
/// Service-specific commands a provider adds to the context menu of its items and to the application - for
/// example exporting a cloud-native document to an office or PDF file, or copying a service link. Feature of
/// providers with <see cref="ProviderCapabilities.CustomCommands"/>; obtained through
/// <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// The generic commands of the product (trash, version history, copy link, view on the web, quick copy / move
/// / delete, refresh) are not listed here: the engine builds them from the other features. Captions are
/// string keys unless the service itself supplies the text.
/// </remarks>
public interface ICustomCommands : IStorageFeature
{
    /// <summary>
    /// Returns the commands that apply to a selection, in display order. May cost a round trip for commands
    /// that depend on the items' state; callers invoke it when a menu is about to be shown, not eagerly.
    /// </summary>
    /// <param name="items">The selected items; the root handle alone for the background of the root.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The commands; empty when none applies. Never <c>null</c>.</returns>
    Task<IReadOnlyList<ProviderCommand>> GetCommandsAsync(IReadOnlyList<ItemId> items, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a command of kind <see cref="ProviderCommandKind.Action"/> or <see cref="ProviderCommandKind.Download"/>.
    /// </summary>
    /// <param name="invocation">Command, selection and prompt answer.</param>
    /// <param name="progress">Receives progress for long commands; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> for an unknown command key or a selection the command does
    /// not apply to, <see cref="StorageErrorKind.NotFound"/> when a selected item is gone, or any kind the
    /// underlying service operation produces.
    /// </exception>
    Task<ProviderCommandResult> InvokeAsync(ProviderCommandInvocation invocation, IProgress<BulkProgress>? progress, CancellationToken cancellationToken);
}

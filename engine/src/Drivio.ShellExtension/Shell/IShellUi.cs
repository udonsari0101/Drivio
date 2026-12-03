using Drivio.Core.Engine;
using Drivio.Core.Storage;

namespace Drivio.ShellExtension.Shell;

/// <summary>What the user chose for a plain drop inside a drive when the setting says "ask" (EXP-007).</summary>
internal enum DropChoice
{
    /// <summary>The quick operation inside the storage.</summary>
    Quick = 0,

    /// <summary>Explorer's own copy or move.</summary>
    System = 1,

    /// <summary>Nothing at all: the drop is cancelled.</summary>
    Cancel = 2,
}

/// <summary>The progress of one running operation as the user sees it.</summary>
internal interface IOperationUi : IDisposable
{
    /// <summary>True once the user asked to stop.</summary>
    bool IsCancelled { get; }

    /// <summary>Shows a progress report.</summary>
    /// <param name="progress">The report.</param>
    void Report(ItemOperationProgress progress);
}

/// <summary>
/// Everything the extension shows or does in front of the user. The Windows implementation draws the
/// standard dialogs; with "no user interface" (<c>CMIC_MASK_FLAG_NO_UI</c>) a silent implementation answers
/// with the defaults; tests record the calls.
/// </summary>
internal interface IShellUi
{
    /// <summary>Asks a yes / no question.</summary>
    bool Confirm(nint owner, string text);

    /// <summary>Shows an error.</summary>
    void ShowError(nint owner, string text);

    /// <summary>Shows an information.</summary>
    void ShowInformation(nint owner, string text);

    /// <summary>Asks who handles a plain drop: the quick operation, Explorer, or nobody.</summary>
    DropChoice AskDropChoice(nint owner, string quickCaption);

    /// <summary>Performs the selection through Windows, including its standard progress and conflict UI.</summary>
    int TransferWithExplorer(nint owner, ItemOperationKind kind, IReadOnlyList<string> sources, string destinationFolder);

    /// <summary>Asks the question of a storage command; <see langword="null"/> when the user cancelled.</summary>
    CommandPromptAnswer? AskPrompt(nint owner, ProviderCommandPrompt prompt);

    /// <summary>Asks where to save a file; <see langword="null"/> when the user cancelled.</summary>
    string? ChooseSaveFile(nint owner, string suggestedName);

    /// <summary>Asks for a local folder; <see langword="null"/> when the user cancelled.</summary>
    string? ChooseFolder(nint owner);

    /// <summary>Shows the progress of an operation until the returned object is disposed.</summary>
    IOperationUi BeginOperation(nint owner, ItemOperationKind kind, string? source, string? destination);

    /// <summary>Puts a text on the clipboard.</summary>
    bool CopyText(nint owner, string text);

    /// <summary>Opens an address in the default browser.</summary>
    void OpenUrl(nint owner, Uri url);

    /// <summary>Opens the version-history window of a file (EXP-010).</summary>
    void ShowRevisions(nint owner, string pipeName, string path);

    /// <summary>Opens the trash window of a drive.</summary>
    void ShowTrash(nint owner, string pipeName, string path);

    /// <summary>Tells Explorer that a folder's content changed.</summary>
    void FolderChanged(string folder);
}

/// <summary>The answers of "no user interface": every question is answered with its default, nothing is drawn.</summary>
internal sealed class SilentShellUi : IShellUi
{
    /// <summary>The errors that would have been shown, for diagnostics.</summary>
    public List<string> Errors { get; } = [];

    /// <summary>The informations that would have been shown.</summary>
    public List<string> Informations { get; } = [];

    /// <inheritdoc />
    public bool Confirm(nint owner, string text) => true;

    /// <inheritdoc />
    public void ShowError(nint owner, string text) => Errors.Add(text);

    /// <inheritdoc />
    public void ShowInformation(nint owner, string text) => Informations.Add(text);

    /// <inheritdoc />
    public DropChoice AskDropChoice(nint owner, string quickCaption) => DropChoice.Quick;

    /// <inheritdoc />
    public int TransferWithExplorer(nint owner, ItemOperationKind kind, IReadOnlyList<string> sources, string destinationFolder) => Interop.Win32.S_FALSE;

    /// <inheritdoc />
    public CommandPromptAnswer? AskPrompt(nint owner, ProviderCommandPrompt prompt)
    {
        if (prompt.Style is CommandPromptStyle.Text or CommandPromptStyle.TextWithCheckBox)
        {
            string text = prompt.InitialText ?? string.Empty;
            return prompt.InputRequired && text.Length == 0
                ? null
                : new CommandPromptAnswer(CommandPromptButton.Ok, text, prompt.CheckBoxDefault);
        }

        CommandPromptButton button = prompt.DefaultButton == CommandPromptButton.Cancel ? CommandPromptButton.Cancel : prompt.DefaultButton;
        if (prompt.Style is CommandPromptStyle.OkCancel && button is not (CommandPromptButton.Ok or CommandPromptButton.Cancel))
        {
            button = CommandPromptButton.Ok;
        }
        else if (prompt.Style is CommandPromptStyle.YesNo or CommandPromptStyle.YesNoCancel && button is CommandPromptButton.Ok)
        {
            button = CommandPromptButton.Yes;
        }

        return button == CommandPromptButton.Cancel ? null : new CommandPromptAnswer(button);
    }

    /// <inheritdoc />
    public string? ChooseSaveFile(nint owner, string suggestedName) => null;

    /// <inheritdoc />
    public string? ChooseFolder(nint owner) => null;

    /// <inheritdoc />
    public IOperationUi BeginOperation(nint owner, ItemOperationKind kind, string? source, string? destination) => new NoProgress();

    /// <inheritdoc />
    public bool CopyText(nint owner, string text) => false;

    /// <inheritdoc />
    public void OpenUrl(nint owner, Uri url)
    {
    }

    /// <inheritdoc />
    public void ShowRevisions(nint owner, string pipeName, string path)
    {
    }

    /// <inheritdoc />
    public void ShowTrash(nint owner, string pipeName, string path)
    {
    }

    /// <inheritdoc />
    public void FolderChanged(string folder) => ShellNotifications.FolderChanged(folder);

    private sealed class NoProgress : IOperationUi
    {
        public bool IsCancelled => false;

        public void Report(ItemOperationProgress progress)
        {
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>Change notifications to Explorer.</summary>
internal static class ShellNotifications
{
    /// <summary>Tells Explorer that a folder's content changed, without waiting.</summary>
    /// <param name="folder">The folder.</param>
    public static void FolderChanged(string folder)
    {
        if (!string.IsNullOrEmpty(folder))
        {
            Interop.Win32.SHChangeNotify(Interop.Win32.SHCNE_UPDATEDIR, Interop.Win32.SHCNF_PATHW | Interop.Win32.SHCNF_FLUSHNOWAIT, folder, 0);
        }
    }
}

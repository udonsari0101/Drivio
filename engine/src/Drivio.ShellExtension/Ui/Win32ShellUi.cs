using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Shell;
using Drivio.Windows;

namespace Drivio.ShellExtension.Ui;

/// <summary>The extension's user interface on Windows: message boxes, the task dialog, the common file dialogs, the shell progress dialog and its own list windows.</summary>
internal sealed unsafe class Win32ShellUi : IShellUi
{
    private const string Caption = "Drivio";
    private static int _commonControls;

    /// <summary>The one instance.</summary>
    public static Win32ShellUi Instance { get; } = new();

    /// <inheritdoc />
    public bool Confirm(nint owner, string text) =>
        Win32.MessageBox(owner, text, Caption, Win32.MB_YESNO | Win32.MB_ICONWARNING | Win32.MB_DEFBUTTON2 | Win32.MB_SETFOREGROUND) == Win32.IDYES;

    /// <inheritdoc />
    public void ShowError(nint owner, string text) =>
        Win32.MessageBox(owner, text, Caption, Win32.MB_OK | Win32.MB_ICONERROR | Win32.MB_SETFOREGROUND);

    /// <inheritdoc />
    public void ShowInformation(nint owner, string text) =>
        Win32.MessageBox(owner, text, Caption, Win32.MB_OK | Win32.MB_ICONINFORMATION | Win32.MB_SETFOREGROUND);

    /// <inheritdoc />
    public DropChoice AskDropChoice(nint owner, string quickCaption) => DropChoiceDialog.Ask(owner, quickCaption);

    /// <inheritdoc />
    public int TransferWithExplorer(nint owner, ItemOperationKind kind, IReadOnlyList<string> sources, string destinationFolder) =>
        ExplorerFileOperation.Transfer(owner, kind, sources, destinationFolder);

    /// <inheritdoc />
    public CommandPromptAnswer? AskPrompt(nint owner, ProviderCommandPrompt prompt)
    {
        string title = Texts.Find(prompt.TitleKey) ?? Caption;
        string message = Texts.Find(prompt.MessageKey) ?? prompt.MessageKey;
        if (prompt.Style is CommandPromptStyle.Text or CommandPromptStyle.TextWithCheckBox)
        {
            return new InputDialog(prompt, title, message).Ask(owner);
        }

        uint buttons = prompt.Style switch
        {
            CommandPromptStyle.YesNo => Win32.MB_YESNO,
            CommandPromptStyle.YesNoCancel => Win32.MB_YESNOCANCEL,
            _ => Win32.MB_OKCANCEL,
        };
        uint icon = prompt.Icon switch
        {
            CommandPromptIcon.Information => Win32.MB_ICONINFORMATION,
            CommandPromptIcon.Warning => Win32.MB_ICONWARNING,
            CommandPromptIcon.Question => Win32.MB_ICONQUESTION,
            CommandPromptIcon.Error => Win32.MB_ICONERROR,
            _ => 0,
        };
        uint defaultButton = (prompt.Style, prompt.DefaultButton) switch
        {
            (CommandPromptStyle.OkCancel, CommandPromptButton.Cancel) => Win32.MB_DEFBUTTON2,
            (CommandPromptStyle.YesNo or CommandPromptStyle.YesNoCancel, CommandPromptButton.No) => Win32.MB_DEFBUTTON2,
            (CommandPromptStyle.YesNoCancel, CommandPromptButton.Cancel) => Win32.MB_DEFBUTTON3,
            _ => 0,
        };

        return Win32.MessageBox(owner, message, title, buttons | icon | defaultButton | Win32.MB_SETFOREGROUND) switch
        {
            Win32.IDOK => new CommandPromptAnswer(CommandPromptButton.Ok),
            Win32.IDYES => new CommandPromptAnswer(CommandPromptButton.Yes),
            Win32.IDNO => new CommandPromptAnswer(CommandPromptButton.No),
            _ => null,
        };
    }

    /// <inheritdoc />
    public string? ChooseSaveFile(nint owner, string suggestedName) => FileDialogs.ChooseSaveFile(owner, suggestedName, null);

    /// <inheritdoc />
    public string? ChooseFolder(nint owner) => FileDialogs.ChooseFolder(owner, Texts.Get("ui.explorer.choose.folder", "Choose the folder to copy the items to"));

    /// <inheritdoc />
    public IOperationUi BeginOperation(nint owner, ItemOperationKind kind, string? source, string? destination) =>
        OperationProgressDialog.Open(owner, kind, source, destination);

    /// <inheritdoc />
    public bool CopyText(nint owner, string text) => Desktop.CopyText(owner, text);

    /// <inheritdoc />
    public void OpenUrl(nint owner, Uri url) => Desktop.OpenUrl(owner, url);

    /// <inheritdoc />
    public void ShowRevisions(nint owner, string pipeName, string path) =>
        StaThread.Start(() =>
        {
            EnsureCommonControls();
            var model = new RevisionsModel(pipeName, path);
            model.Prepare();
            new ListWindow(model, owner, this).ShowModal(0);
        });

    /// <inheritdoc />
    public void ShowTrash(nint owner, string pipeName, string path) =>
        StaThread.Start(() =>
        {
            EnsureCommonControls();
            new ListWindow(new TrashModel(pipeName, path), owner, this).ShowModal(0);
        });

    /// <inheritdoc />
    public void FolderChanged(string folder) => ShellNotifications.FolderChanged(folder);

    private static void EnsureCommonControls()
    {
        if (Interlocked.Exchange(ref _commonControls, 1) != 0)
        {
            return;
        }

        const long ListViewClasses = 0x1;
        long init = 8 | (ListViewClasses << 32);
        Win32.InitCommonControlsEx(&init);
    }
}

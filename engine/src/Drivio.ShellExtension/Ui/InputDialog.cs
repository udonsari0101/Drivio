using Drivio.Core.Storage;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Shell;

namespace Drivio.ShellExtension.Ui;

/// <summary>
/// The text question of a storage command (prompt styles "text" and "text with check box", EXP-009): a text,
/// an input of one or more lines with the command's length limit, an optional check box, OK and Cancel. OK
/// stays without effect while an input that is required is empty.
/// </summary>
internal sealed class InputDialog(ProviderCommandPrompt prompt, string title, string message) : Win32Dialog
{
    private const ushort MessageId = 100;
    private const ushort InputId = 101;
    private const ushort CheckId = 102;
    private const uint EM_SETLIMITTEXT = 0xC5;
    private const uint BST_CHECKED = 1;

    /// <summary>The text entered, after OK.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>The state of the check box, after OK.</summary>
    public bool IsChecked { get; private set; }

    /// <summary>Shows the dialog.</summary>
    /// <param name="owner">The owner window.</param>
    /// <returns>The answer, or <see langword="null"/> when the user cancelled.</returns>
    public CommandPromptAnswer? Ask(nint owner) =>
        ShowModal(owner) == Win32.IDOK ? new CommandPromptAnswer(CommandPromptButton.Ok, Text, IsChecked) : null;

    /// <inheritdoc />
    protected override DialogTemplate CreateTemplate()
    {
        int lines = Math.Clamp(prompt.InputLines, 1, 12);
        short inputHeight = (short)(lines == 1 ? 14 : 10 * lines + 4);
        bool check = prompt.Style == CommandPromptStyle.TextWithCheckBox;
        short y = 50;
        var template = new DialogTemplate(title, 260, (short)(y + inputHeight + (check ? 18 : 0) + 34));
        template.Add(DialogTemplate.StaticClass, MessageId, message, 8, 8, 244, 38, DialogTemplate.SS_LEFT | DialogTemplate.SS_NOPREFIX);
        uint inputStyle = DialogTemplate.WS_TABSTOP | DialogTemplate.WS_BORDER
            | (lines > 1 ? DialogTemplate.ES_MULTILINE | DialogTemplate.ES_AUTOVSCROLL | DialogTemplate.ES_WANTRETURN | DialogTemplate.WS_VSCROLL : DialogTemplate.ES_AUTOHSCROLL);
        template.Add(DialogTemplate.EditClass, InputId, prompt.InitialText ?? string.Empty, 8, y, 244, inputHeight, inputStyle);
        y += (short)(inputHeight + 6);
        if (check)
        {
            string label = Texts.Find(prompt.CheckBoxLabelKey) ?? prompt.CheckBoxLabelKey ?? string.Empty;
            template.Add(DialogTemplate.ButtonClass, CheckId, label, 8, y, 244, 12, DialogTemplate.BS_AUTOCHECKBOX | DialogTemplate.WS_TABSTOP);
            y += 18;
        }

        template.Add(DialogTemplate.ButtonClass, (ushort)Win32.IDOK, Texts.Get("ui.common.ok", "OK"), 146, y, 50, 14, DialogTemplate.BS_DEFPUSHBUTTON | DialogTemplate.WS_TABSTOP);
        template.Add(DialogTemplate.ButtonClass, (ushort)Win32.IDCANCEL, Texts.Get("ui.common.cancel", "Cancel"), 202, y, 50, 14, DialogTemplate.BS_PUSHBUTTON | DialogTemplate.WS_TABSTOP);
        return template;
    }

    /// <inheritdoc />
    protected override void OnInit()
    {
        int limit = Math.Clamp(prompt.MaxInputLength, 1, Drivio.Core.FileSystem.EngineLimits.ShellTextInputMaxLength);
        Win32.SendMessage(Win32.GetDlgItem(Handle, InputId), EM_SETLIMITTEXT, limit, 0);
        if (prompt.Style == CommandPromptStyle.TextWithCheckBox && prompt.CheckBoxDefault)
        {
            Win32.CheckDlgButton(Handle, CheckId, BST_CHECKED);
        }
    }

    /// <inheritdoc />
    protected override bool OnCommand(int id, int code)
    {
        if (id != Win32.IDOK)
        {
            return false;
        }

        string text = GetText(InputId);
        if (prompt.InputRequired && string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        Text = text.Length > prompt.MaxInputLength ? text[..prompt.MaxInputLength] : text;
        IsChecked = prompt.Style == CommandPromptStyle.TextWithCheckBox && Win32.IsDlgButtonChecked(Handle, CheckId);
        Close(Win32.IDOK);
        return true;
    }
}

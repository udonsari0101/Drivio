using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Shell;

namespace Drivio.ShellExtension.Ui;

/// <summary>The Explorer prompt for one name collision in a quick copy or move.</summary>
internal sealed class ConflictDialog(string source, string destinationFolder, bool hasMoreConflicts) : Win32Dialog
{
    private const ushort SkipId = 100;
    private const ushort RenameId = 101;
    private const ushort OverwriteId = 102;
    private const ushort ApplyId = 103;
    private const uint PathEllipsis = 0x8000;
    private bool _apply;

    public ItemConflictDecision Ask(nint owner)
    {
        BulkConflictPolicy? policy = (int)ShowModal(owner) switch
        {
            SkipId => BulkConflictPolicy.Skip,
            RenameId => BulkConflictPolicy.Rename,
            OverwriteId => BulkConflictPolicy.Overwrite,
            _ => null,
        };
        return new ItemConflictDecision(policy, _apply);
    }

    protected override DialogTemplate CreateTemplate()
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        var template = new DialogTemplate(Texts.Get("ui.items.quick.conflict.title", "Name already in use"),
            320, (short)(hasMoreConflicts ? 122 : 102));
        const uint label = DialogTemplate.SS_NOPREFIX;
        template.Add(DialogTemplate.StaticClass, 110, Texts.Get("ui.items.quick.conflict.text", "\"{0}\" already exists in the target folder.", name), 8, 8, 304, 24, label);
        template.Add(DialogTemplate.StaticClass, 111, Texts.Get("ui.items.quick.conflict.source", "Source"), 8, 36, 52, 12, label);
        template.Add(DialogTemplate.StaticClass, 112, source, 62, 36, 250, 12, label | PathEllipsis);
        template.Add(DialogTemplate.StaticClass, 113, Texts.Get("ui.items.quick.conflict.destination", "Destination"), 8, 54, 52, 12, label);
        template.Add(DialogTemplate.StaticClass, 114, Path.Combine(destinationFolder, name), 62, 54, 250, 12, label | PathEllipsis);
        short row = (short)(hasMoreConflicts ? 98 : 78);
        const uint button = DialogTemplate.WS_TABSTOP | DialogTemplate.BS_PUSHBUTTON;
        template.Add(DialogTemplate.ButtonClass, SkipId, Texts.Get("settings.quickops.conflict.skip", "Skip"), 8, row, 64, 16, button | DialogTemplate.BS_DEFPUSHBUTTON);
        template.Add(DialogTemplate.ButtonClass, RenameId, Texts.Get("ui.uploads.conflict.keep.both", "Keep both"), 78, row, 68, 16, button);
        template.Add(DialogTemplate.ButtonClass, OverwriteId, Texts.Get("settings.quickops.conflict.overwrite", "Overwrite target"), 152, row, 86, 16, button);
        template.Add(DialogTemplate.ButtonClass, (ushort)Win32.IDCANCEL, Texts.Get("ui.common.cancel", "Cancel"), 244, row, 68, 16, button);
        if (hasMoreConflicts)
        {
            template.Add(DialogTemplate.ButtonClass, ApplyId, Texts.Get("ui.items.quick.conflict.apply.to.all", "Apply to remaining conflicts"), 8, 76, 304, 14, DialogTemplate.BS_AUTOCHECKBOX | DialogTemplate.WS_TABSTOP);
        }
        return template;
    }

    protected override bool OnCommand(int id, int code)
    {
        if (id is not (SkipId or RenameId or OverwriteId))
            return false;

        _apply = hasMoreConflicts && Win32.IsDlgButtonChecked(Handle, ApplyId);
        Close(id);
        return true;
    }
}

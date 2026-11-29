using System.ComponentModel;
using Avalonia.Platform.Storage;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class MainWindow
{
    internal bool CanLockWorkspace =>
        !_closing && _operation is null && _engine?.Lock.Status.State == AppLockState.Unlocked;

    internal Task LockWorkspaceAsync()
    {
        if (!CanLockWorkspace || _engine is not { } engine)
            return Task.CompletedTask;

        return RunAsync(async token =>
        {
            AppLockResult result = await engine.Lock.LockAsync(null, token);
            if (result.Outcome == AppLockOutcome.NotEnabled)
                SetMessage(U("Set a PIN before locking Drivio.", "잠그려면 먼저 PIN을 설정하십시오."), error: true);
        }, U("Locking Drivio…", "Drivio를 잠그는 중…"));
    }

    private void RenderWorkspaceCommands()
    {
        string lockLabel = T("ui.nav.lock", U("Lock", "잠금"));
        Ui.SetButton(WorkspaceLock, lockLabel);
        Ui.SetLabel(WorkspaceLock, lockLabel);
        WorkspaceLock.IsVisible = LockStatus is { IsEnabled: true, IsLocked: false };
        WorkspaceLock.IsEnabled = CanLockWorkspace;

        Ui.SetLabel(WorkspaceHelp, T("ui.common.help", U("Help", "도움말")));
        WorkspaceHelp.IsVisible = WorkspaceHelpAddress(AppContext.BaseDirectory) is not null;
    }

    private Uri? WorkspaceHelpAddress(string baseDirectory)
    {
        string localization = _text.Culture.TwoLetterISOLanguageName == "ko" ? "ko" : "en";
        string folder = Path.Combine(baseDirectory, "help");
        string file = Path.Combine(folder, localization, "index.html");
        if (!File.Exists(file))
            file = Path.Combine(folder, "en", "index.html");
        if (!File.Exists(file))
            return null;

        string section = IsLocked ? "lock" : _page switch
        {
            Page.Drives when _editor is not null => "drive",
            Page.Activity => "activity",
            Page.Settings => "settings",
            Page.Tools => "tools",
            _ => "drives",
        };
        return new UriBuilder(new Uri(file)) { Fragment = section }.Uri;
    }

    private async Task OpenWorkspaceHelpAsync()
    {
        if (_closing || _options.Smoke)
            return;
        if (!IsLocked && _page == Page.Drives && _editor?.GuideStorageKey is { } storageKey)
        {
            await OpenStorageGuideAsync(storageKey);
            return;
        }
        if (WorkspaceHelpAddress(AppContext.BaseDirectory) is not { } address)
            return;

        try
        {
            if (await Launcher.LaunchUriAsync(address))
                return;
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException
                                         or NotSupportedException or UnauthorizedAccessException)
        {
            // Show the same status when the desktop cannot hand the local page to a browser.
        }
        SetMessage(U("Could not open the local help page.", "로컬 도움말 페이지를 열지 못했습니다."), error: true);
    }

    internal async Task OpenStorageGuideAsync(string storageKey)
    {
        if (_closing || _options.Smoke || IsLocked) return;
        try
        {
            string file = StorageGuide.Write(storageKey, _text, hasRegistrationEditor: false);
            if (await Launcher.LaunchFileInfoAsync(new FileInfo(file))) return;
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException
                                         or NotSupportedException or UnauthorizedAccessException)
        {
        }
        SetMessage(U("Could not open the local help page.", "로컬 도움말 페이지를 열지 못했습니다."), error: true);
    }
}

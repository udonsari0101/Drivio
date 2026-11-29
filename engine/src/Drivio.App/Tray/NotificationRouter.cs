using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Drives;
using Drivio.Localization;

namespace Drivio.App.Tray;

/// <summary>Where a notice is shown.</summary>
public enum NoticeRoute
{
    /// <summary>Not shown (a request the client acts on, or a repetition of a condition already shown).</summary>
    Silent = 0,

    /// <summary>Only recorded in the list of recent notices.</summary>
    List = 1,

    /// <summary>A notification of the notification-area icon with a click action.</summary>
    Tray = 2,

    /// <summary>A dialog in the main window: the user has to decide something.</summary>
    Dialog = 3,
}

/// <summary>What happens when the user clicks a tray notification or the action button of a notice dialog.</summary>
public enum NoticeAction
{
    /// <summary>Show the main window.</summary>
    ShowWindow = 0,

    /// <summary>Show the main window at the pending uploads (retry, save a copy, discard).</summary>
    OpenPendingUploads = 1,

    /// <summary>Show the cache settings.</summary>
    OpenCacheSettings = 2,

    /// <summary>Open the folder of the item in the file manager.</summary>
    OpenFolder = 3,

    /// <summary>Open the drive's properties (process access).</summary>
    EditDrive = 4,

    /// <summary>Sign in to the drive's storage again.</summary>
    SignIn = 5,

    /// <summary>Connect the drive again.</summary>
    Reconnect = 6,

    /// <summary>Show the remedy for the file-system driver.</summary>
    FixDriver = 7,
}

/// <summary>Icon of a notification.</summary>
public enum NoticeIcon
{
    /// <summary>Information.</summary>
    Information = 0,

    /// <summary>Warning.</summary>
    Warning = 1,

    /// <summary>Error.</summary>
    Error = 2,
}

/// <summary>How one notice is presented: route, texts, icon and the action of a click or of the dialog's action button.</summary>
internal sealed record NoticePlan
{
    /// <summary>The notice.</summary>
    public required EngineNotice Notice { get; init; }

    /// <summary>Where it is shown.</summary>
    public required NoticeRoute Route { get; init; }

    /// <summary>The title (localised).</summary>
    public required string Title { get; init; }

    /// <summary>The text (localised); without file and program names while the application is locked.</summary>
    public required string Text { get; init; }

    /// <summary>The icon.</summary>
    public NoticeIcon Icon { get; init; }

    /// <summary>What a click (tray) or the action button (dialog) does.</summary>
    public NoticeAction Action { get; init; }

    /// <summary>The string key of the dialog's action button; <see langword="null"/> when the dialog only has "close".</summary>
    public string? ActionButtonKey { get; init; }
}

/// <summary>
/// Decides how the engine's notices are presented (TRY-004, TRY-005): the route the engine proposes, one
/// presentation per lasting condition until the user dismissed it, no file or program names while the
/// application is locked, and the click action from the notice's actions. Keeps the recent notices for the
/// screens that list them. Used on the user-interface thread.
/// </summary>
internal sealed class NotificationRouter
{
    /// <summary>The number of notices kept in <see cref="Recent"/>.</summary>
    public const int RecentCapacity = INotificationSource.HistoryLength;

    private readonly HashSet<string> _shownRepeatKeys = new(StringComparer.Ordinal);
    private readonly LinkedList<EngineNotice> _recent = new();
    private long _lastSequence;

    /// <summary>The recent notices, newest first.</summary>
    public IReadOnlyList<EngineNotice> Recent => [.. _recent];

    /// <summary>Decides how a notice is presented and records it.</summary>
    /// <param name="notice">The notice.</param>
    /// <param name="isLocked">Whether the application is locked.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The plan.</returns>
    public NoticePlan Route(EngineNotice notice, bool isLocked, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(localizer);

        bool repeated = notice.Sequence != 0 && notice.Sequence <= _lastSequence;
        _lastSequence = Math.Max(_lastSequence, notice.Sequence);
        if (!repeated)
        {
            _recent.AddFirst(notice);
            while (_recent.Count > RecentCapacity)
            {
                _recent.RemoveLast();
            }
        }

        NoticeRoute route = notice.Presentation switch
        {
            NoticePresentation.Tray => NoticeRoute.Tray,
            NoticePresentation.Dialog => NoticeRoute.Dialog,
            NoticePresentation.List => NoticeRoute.List,
            _ => NoticeRoute.Silent,
        };

        if (repeated)
        {
            route = NoticeRoute.Silent;
        }
        else if (route is NoticeRoute.Tray or NoticeRoute.Dialog && notice.RepeatKey is { } repeatKey && !_shownRepeatKeys.Add(repeatKey))
        {
            // The same lasting condition is shown once until the user dismissed it.
            route = NoticeRoute.List;
        }

        bool namesItems = notice.Path is not null || notice.Volume?.Path is not null || notice.Volume?.ProcessName is not null;
        if (isLocked && route == NoticeRoute.Dialog)
        {
            // The lock screen covers the window; the decision waits, the notice goes to the tray.
            route = NoticeRoute.Tray;
        }

        string title = localizer.GetTitle(notice);
        string text = isLocked && namesItems ? title : localizer.GetText(notice);
        (NoticeAction action, string? buttonKey) = ChooseAction(notice);
        return new NoticePlan
        {
            Notice = notice,
            Route = route,
            Title = title,
            Text = text,
            Icon = notice.Severity switch
            {
                NotificationSeverity.Error => NoticeIcon.Error,
                NotificationSeverity.Warning => NoticeIcon.Warning,
                _ => NoticeIcon.Information,
            },
            Action = action,
            ActionButtonKey = buttonKey,
        };
    }

    /// <summary>Forgets that a lasting condition was shown, so that it is shown again when it recurs (the user dismissed it).</summary>
    /// <param name="repeatKey">The notice's repeat key.</param>
    public void Acknowledge(string repeatKey)
    {
        ArgumentNullException.ThrowIfNull(repeatKey);
        _shownRepeatKeys.Remove(repeatKey);
    }

    /// <summary>Chooses the action of a notice from its action flags.</summary>
    /// <param name="notice">The notice.</param>
    /// <returns>The action and the string key of the dialog's action button (<see langword="null"/> for none).</returns>
    public static (NoticeAction Action, string? ButtonKey) ChooseAction(EngineNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        NotificationActions actions = notice.Actions;
        if ((actions & (NotificationActions.RetryUpload | NotificationActions.SaveCopy | NotificationActions.DiscardUpload)) != 0)
        {
            return (NoticeAction.OpenPendingUploads, Drivio.Core.Settings.SettingsStringKeys.Tools.PendingUploads);
        }

        if (actions.HasFlag(NotificationActions.SignIn) && notice.DriveId is not null)
        {
            return (NoticeAction.SignIn, DriveStringKeys.Commands.SignIn);
        }

        if (actions.HasFlag(NotificationActions.Reconnect) && notice.DriveId is not null)
        {
            return (NoticeAction.Reconnect, DriveStringKeys.Commands.RetryNow);
        }

        if (actions.HasFlag(NotificationActions.OpenCacheSettings))
        {
            return (NoticeAction.OpenCacheSettings, UiStringKeys.TitleBar.Settings);
        }

        if (actions.HasFlag(NotificationActions.OpenFolder) && notice.DriveId is not null)
        {
            return (NoticeAction.OpenFolder, DriveStringKeys.Commands.Open);
        }

        if (actions.HasFlag(NotificationActions.ReviewProcessAccess) && notice.DriveId is not null)
        {
            return (NoticeAction.EditDrive, DriveStringKeys.Commands.Edit);
        }

        if (actions.HasFlag(NotificationActions.FixDriver))
        {
            return (NoticeAction.FixDriver, UiStringKeys.Driver.ActionDownload);
        }

        return notice.Kind switch
        {
            EngineNoticeKind.DriveConnectFailed when notice.DriveId is not null => (NoticeAction.Reconnect, DriveStringKeys.Commands.RetryNow),
            EngineNoticeKind.DriveSignInRequired when notice.DriveId is not null => (NoticeAction.SignIn, DriveStringKeys.Commands.SignIn),
            _ => (NoticeAction.ShowWindow, null),
        };
    }
}

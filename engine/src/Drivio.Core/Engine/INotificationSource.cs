using System.Collections.Frozen;
using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;

namespace Drivio.Core.Engine;

/// <summary>What a notice of the engine is about.</summary>
/// <remarks>The numeric values are stable; new kinds are appended within their group.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<EngineNoticeKind>))]
public enum EngineNoticeKind
{
    // ---- forwarded

    /// <summary>
    /// Something a drive's file system or the cache reported; <see cref="EngineNotice.Volume"/> carries it
    /// with its own kind: cache disk nearly full or full, upload failed / kept / discarded / conflicting /
    /// recovered, download failed, content blocked, quota exceeded, rate limited, file too large, connection
    /// lost and restored, sign-in required, file locked by somebody else, a lock or check-out that could not
    /// be taken or released, process access denied, listing queue overloaded, quick-operation summary and
    /// per-item failure, label changed, unexpected dismount, driver problem, drive in use on disconnect.
    /// </summary>
    Volume = 1,

    /// <summary>A failure that belongs to no request of the client that sees it: <see cref="EngineNotice.Error"/> carries it.</summary>
    Error = 2,

    // ---- drive state

    /// <summary>A drive was connected. Arguments: <c>drive.name</c>, <c>mount.point</c>.</summary>
    DriveConnected = 10,

    /// <summary>A drive was disconnected on request. Arguments: <c>drive.name</c>.</summary>
    DriveDisconnected = 11,

    /// <summary>A connect failed for a reason that needs the user; <see cref="EngineNotice.Error"/> carries it. Arguments: <c>drive.name</c>.</summary>
    DriveConnectFailed = 12,

    /// <summary>A drive lost its connection or failed to connect for a reason that may pass; the engine keeps trying. Arguments: <c>drive.name</c>.</summary>
    DriveReconnecting = 13,

    /// <summary>The storage of a drive wants a new sign-in and nobody was there to give it. Arguments: <c>drive.name</c>.</summary>
    DriveSignInRequired = 14,

    /// <summary>A drive was connected with a stored option replaced by the nearest possible one. Arguments: <c>drive.name</c>, <c>option.count</c>; the options are in the drive's status.</summary>
    DriveOptionsNotHonoured = 15,

    /// <summary>A connected shared-items view depends on a provider listing API that may omit items. Arguments: <c>drive.name</c>.</summary>
    SharedItemsMayBeIncomplete = 16,

    // ---- network

    /// <summary>The machine lost all network connectivity; mounted drives stay mounted and wait.</summary>
    ConnectivityLost = 20,

    /// <summary>Network connectivity is back; waiting drives reconnect.</summary>
    ConnectivityRestored = 21,

    // ---- requests to the user interface (not shown as text)

    /// <summary>
    /// The content of a folder changed in a way the client should reflect in its own views of the drive.
    /// <see cref="EngineNotice.DriveId"/> and <see cref="EngineNotice.Path"/> name the folder (path inside
    /// the drive); a <see langword="null"/> path means the whole drive.
    /// </summary>
    RefreshFolder = 30,

    /// <summary>
    /// The file-manager windows that show a drive should be refreshed. Sent only when the engine cannot do
    /// it itself (it does not run in the user's session). <see cref="EngineNotice.Path"/> is the Windows
    /// path of the folder, or <see langword="null"/> for every window on the drive.
    /// </summary>
    RefreshFileManager = 31,

    /// <summary>The file-manager windows that show a drive should be closed because the drive is going away. Sent only when the engine cannot do it itself. Arguments: <c>root.path</c>.</summary>
    CloseFileManagerWindows = 32,

    // ---- control channel

    /// <summary>A client was turned away because the engine already serves its maximum number of clients. Arguments: <c>limit</c>.</summary>
    ClientLimitReached = 40,

    /// <summary>A client with an incompatible protocol version tried to attach. Arguments: <c>client.version</c>, <c>engine.version</c>.</summary>
    ProtocolVersionMismatch = 41,

    /// <summary>The engine has to be started again for a change to take effect (an update of the product replaced its files).</summary>
    EngineRestartRequired = 42,

    // ---- settings

    /// <summary>A side effect of a settings change failed (the start-up entry could not be written, the cache folder could not be moved); the setting itself is stored. Arguments: <c>setting</c>.</summary>
    SettingsSideEffectFailed = 50,

    /// <summary>The configured language file can no longer be used; the built-in texts are in force. Arguments: <c>file</c>.</summary>
    LanguageFileProblem = 51,

    // ---- updates

    /// <summary>An automatic update check found a newer release. Arguments: <c>latest.version</c>, <c>download.page</c>.</summary>
    UpdateAvailable = 60,

    // ---- application lock

    /// <summary>The application locked itself after the idle time. Arguments: <c>disconnected.drives</c> (a number).</summary>
    AppLockedOnIdle = 70,

    // ---- configuration

    /// <summary>A configuration was imported (by any client). Arguments: <c>imported</c>, <c>skipped</c>, <c>failed</c>.</summary>
    ConfigurationImported = 80,

    /// <summary>The stored drives or settings could not be read at start and the last good copy (or the defaults) was used instead. Arguments: <c>document</c>.</summary>
    ConfigurationRecovered = 81,

    /// <summary>A present administrator policy was ignored because it was malformed or not secured against standard-user writes.</summary>
    MachinePolicyIgnored = 82,
}

/// <summary>How a client presents a notice.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<NoticePresentation>))]
public enum NoticePresentation
{
    /// <summary>Not shown: the client acts on it (refresh requests) or only records it.</summary>
    Silent = 0,

    /// <summary>An entry in the client's own lists (activity, pending uploads); no pop-up.</summary>
    List = 1,

    /// <summary>A notification of the notification-area icon, with the click action of <see cref="EngineNotice.Actions"/>.</summary>
    Tray = 2,

    /// <summary>A dialog in the main window: the user has to decide something.</summary>
    Dialog = 3,
}

/// <summary>
/// One notice from the engine to its clients: something happened that no request of theirs asked for.
/// Immutable and serialisable.
/// </summary>
/// <remarks>
/// A notice carries no display text. A client looks up <see cref="MessageKey"/> in its resources (the title
/// under the same key with <c>.title</c> appended), and fills the placeholders from <see cref="Arguments"/>
/// and the typed members. Argument keys are dot-separated lower-case words; values are invariant text
/// (numbers without grouping, times in ISO 8601).
/// </remarks>
public sealed record EngineNotice
{
    /// <summary>The position of the notice in the engine's stream, starting at 1 with every engine instance and growing by one per notice.</summary>
    public required long Sequence { get; init; }

    /// <summary>What it is about.</summary>
    public required EngineNoticeKind Kind { get; init; }

    /// <summary>When it was raised (UTC).</summary>
    public required DateTimeOffset TimestampUtc { get; init; }

    /// <summary>How serious it is.</summary>
    public NotificationSeverity Severity { get; init; }

    /// <summary>How to present it.</summary>
    public NoticePresentation Presentation { get; init; }

    /// <summary>The string key of the text; for <see cref="EngineNoticeKind.Volume"/> the forwarded notification's key, for <see cref="EngineNoticeKind.Error"/> the error's key, otherwise <see cref="GetMessageKey"/> of the kind.</summary>
    public required string MessageKey { get; init; }

    /// <summary>The values for the placeholders of the text. Never <see langword="null"/>; keys are ordinal.</summary>
    public IReadOnlyDictionary<string, string> Arguments { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>The drive concerned; <see langword="null"/> for notices about the application as a whole.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The path concerned (see the kind for its form); <see langword="null"/> when there is none.</summary>
    public string? Path { get; init; }

    /// <summary>The forwarded notification, for <see cref="EngineNoticeKind.Volume"/>; otherwise <see langword="null"/>.</summary>
    public EngineNotification? Volume { get; init; }

    /// <summary>The failure, for the kinds that carry one; otherwise <see langword="null"/>.</summary>
    public EngineError? Error { get; init; }

    /// <summary>What the user can do, as buttons or as the click action of a tray notification.</summary>
    public NotificationActions Actions { get; init; }

    /// <summary>
    /// The key under which repetitions of the same condition are one notice: a client that already showed a
    /// notice with this key and has not seen it withdrawn does not show it again. <see langword="null"/>
    /// for notices that are always shown.
    /// </summary>
    public string? RepeatKey { get; init; }

    /// <summary>The resource key of a kind: <c>notice.</c> followed by the dot-separated lower-case words of the kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The key; <c>notice.unknown</c> for undefined values. <see cref="EngineNoticeKind.Volume"/> and <see cref="EngineNoticeKind.Error"/> have generic keys used only when nothing is attached.</returns>
    public static string GetMessageKey(EngineNoticeKind kind) => kind switch
    {
        EngineNoticeKind.Volume => "notice.volume",
        EngineNoticeKind.Error => "notice.error",
        EngineNoticeKind.DriveConnected => "notice.drive.connected",
        EngineNoticeKind.DriveDisconnected => "notice.drive.disconnected",
        EngineNoticeKind.DriveConnectFailed => "notice.drive.connect.failed",
        EngineNoticeKind.DriveReconnecting => "notice.drive.reconnecting",
        EngineNoticeKind.DriveSignInRequired => "notice.drive.sign.in.required",
        EngineNoticeKind.DriveOptionsNotHonoured => "notice.drive.options.not.honoured",
        EngineNoticeKind.SharedItemsMayBeIncomplete => "notice.shared.items.may.be.incomplete",
        EngineNoticeKind.ConnectivityLost => "notice.connectivity.lost",
        EngineNoticeKind.ConnectivityRestored => "notice.connectivity.restored",
        EngineNoticeKind.RefreshFolder => "notice.refresh.folder",
        EngineNoticeKind.RefreshFileManager => "notice.refresh.file.manager",
        EngineNoticeKind.CloseFileManagerWindows => "notice.close.file.manager.windows",
        EngineNoticeKind.ClientLimitReached => "notice.client.limit.reached",
        EngineNoticeKind.ProtocolVersionMismatch => "notice.protocol.version.mismatch",
        EngineNoticeKind.EngineRestartRequired => "notice.engine.restart.required",
        EngineNoticeKind.SettingsSideEffectFailed => "notice.settings.side.effect.failed",
        EngineNoticeKind.LanguageFileProblem => "notice.language.file.problem",
        EngineNoticeKind.UpdateAvailable => "notice.update.available",
        EngineNoticeKind.AppLockedOnIdle => "notice.app.locked.on.idle",
        EngineNoticeKind.ConfigurationImported => "notice.configuration.imported",
        EngineNoticeKind.ConfigurationRecovered => "notice.configuration.recovered",
        EngineNoticeKind.MachinePolicyIgnored => "notice.machine.policy.ignored",
        _ => EngineStringKeys.UnknownNotice,
    };

    /// <summary>How serious a kind is unless the sender decides otherwise.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>Error for failures that need the user, warning for conditions the user should know about, information for the rest.</returns>
    public static NotificationSeverity GetDefaultSeverity(EngineNoticeKind kind) => kind switch
    {
        EngineNoticeKind.Error
            or EngineNoticeKind.DriveConnectFailed
            or EngineNoticeKind.DriveSignInRequired
            or EngineNoticeKind.ProtocolVersionMismatch => NotificationSeverity.Error,
        EngineNoticeKind.DriveReconnecting
            or EngineNoticeKind.DriveOptionsNotHonoured
            or EngineNoticeKind.SharedItemsMayBeIncomplete
            or EngineNoticeKind.ConnectivityLost
            or EngineNoticeKind.ClientLimitReached
            or EngineNoticeKind.EngineRestartRequired
            or EngineNoticeKind.SettingsSideEffectFailed
            or EngineNoticeKind.LanguageFileProblem
            or EngineNoticeKind.ConfigurationRecovered
            or EngineNoticeKind.MachinePolicyIgnored => NotificationSeverity.Warning,
        _ => NotificationSeverity.Information,
    };

    /// <summary>How a kind is presented unless the sender decides otherwise.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>
    /// Silent for the requests to the user interface; a dialog for a failed connect, a protocol mismatch and
    /// a required restart; a list entry for "connected" and "disconnected"; a tray notification for the rest.
    /// A forwarded notification is a tray notification unless its own severity is information (list entry,
    /// with the two exceptions named there) or it asks for a decision (dialog) - see <see cref="FromVolume"/>.
    /// </returns>
    public static NoticePresentation GetDefaultPresentation(EngineNoticeKind kind) => kind switch
    {
        EngineNoticeKind.RefreshFolder
            or EngineNoticeKind.RefreshFileManager
            or EngineNoticeKind.CloseFileManagerWindows => NoticePresentation.Silent,
        EngineNoticeKind.DriveConnectFailed
            or EngineNoticeKind.ProtocolVersionMismatch
            or EngineNoticeKind.EngineRestartRequired => NoticePresentation.Dialog,
        EngineNoticeKind.DriveConnected
            or EngineNoticeKind.DriveDisconnected => NoticePresentation.List,
        _ => NoticePresentation.Tray,
    };

    /// <summary>Creates a notice of a kind with the kind's key, severity and presentation.</summary>
    /// <param name="kind">What it is about.</param>
    /// <param name="sequence">Its position in the engine's stream.</param>
    /// <param name="timestampUtc">When it is raised.</param>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>A notice to be completed with a <see langword="with"/> expression.</returns>
    public static EngineNotice Create(EngineNoticeKind kind, long sequence, DateTimeOffset timestampUtc, Guid? driveId = null) => new()
    {
        Sequence = sequence,
        Kind = kind,
        TimestampUtc = timestampUtc,
        Severity = GetDefaultSeverity(kind),
        Presentation = GetDefaultPresentation(kind),
        MessageKey = GetMessageKey(kind),
        DriveId = driveId,
    };

    /// <summary>Wraps a notification of a drive's file system.</summary>
    /// <param name="notification">The notification; must not be <see langword="null"/>.</param>
    /// <param name="sequence">The notice's position in the engine's stream.</param>
    /// <returns>
    /// A notice of kind <see cref="EngineNoticeKind.Volume"/> that takes key, arguments, severity, drive,
    /// path and actions from the notification. Presentation: a dialog for
    /// <see cref="EngineNotificationKind.UploadConflictNeedsDecision"/> and
    /// <see cref="EngineNotificationKind.DriveInUseOnDisconnect"/>; a tray notification for the summary of a
    /// quick operation and for "connection restored", although their severity is information; a list entry
    /// for every other notification of severity information; otherwise a tray notification.
    /// <see cref="RepeatKey"/> is set for the kinds that describe a lasting condition (cache disk, rate
    /// limit, connection, sign-in, listing queue, driver).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="notification"/> is <see langword="null"/>.</exception>
    public static EngineNotice FromVolume(EngineNotification notification, long sequence)
    {
        ArgumentNullException.ThrowIfNull(notification);

        NoticePresentation presentation = notification.Kind switch
        {
            EngineNotificationKind.UploadConflictNeedsDecision
                or EngineNotificationKind.DriveInUseOnDisconnect => NoticePresentation.Dialog,
            EngineNotificationKind.QuickOperationCompleted
                or EngineNotificationKind.ConnectionRestored => NoticePresentation.Tray,
            _ when notification.Severity == NotificationSeverity.Information => NoticePresentation.List,
            _ => NoticePresentation.Tray,
        };

        bool lasting = notification.Kind is EngineNotificationKind.CacheDiskNearlyFull
            or EngineNotificationKind.CacheDiskFull
            or EngineNotificationKind.StorageRateLimited
            or EngineNotificationKind.StorageQuotaExceeded
            or EngineNotificationKind.ConnectionLost
            or EngineNotificationKind.SignInRequired
            or EngineNotificationKind.ListingRefreshOverloaded
            or EngineNotificationKind.DriverProblem;

        return new EngineNotice
        {
            Sequence = sequence,
            Kind = EngineNoticeKind.Volume,
            TimestampUtc = notification.Timestamp,
            Severity = notification.Severity,
            Presentation = presentation,
            MessageKey = notification.MessageKey,
            Arguments = notification.Arguments,
            DriveId = notification.DriveId,
            Path = notification.Path,
            Volume = notification,
            Actions = notification.Actions,
            RepeatKey = lasting
                ? notification.MessageKey + (notification.DriveId is { } id ? ":" + id.ToString("D") : string.Empty)
                : null,
        };
    }

    /// <summary>Wraps a failure that belongs to no request.</summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <param name="sequence">The notice's position in the engine's stream.</param>
    /// <param name="timestampUtc">When it is raised.</param>
    /// <returns>A notice of kind <see cref="EngineNoticeKind.Error"/> with the error's key, arguments and drive; presented in the tray, or silently when the error is silent.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static EngineNotice FromError(EngineError error, long sequence, DateTimeOffset timestampUtc)
    {
        ArgumentNullException.ThrowIfNull(error);

        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < error.Arguments.Count; i++)
        {
            arguments[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = error.Arguments[i];
        }

        return new EngineNotice
        {
            Sequence = sequence,
            Kind = EngineNoticeKind.Error,
            TimestampUtc = timestampUtc,
            Severity = NotificationSeverity.Error,
            Presentation = error.IsSilent ? NoticePresentation.Silent : NoticePresentation.Tray,
            MessageKey = error.MessageKey,
            Arguments = arguments.ToFrozenDictionary(StringComparer.Ordinal),
            DriveId = error.DriveId,
            Error = error,
        };
    }
}

/// <summary>
/// The engine's notices to its clients: errors nobody asked about, state changes worth a notification,
/// requests to refresh a view, the cache disk running full, failed uploads, a required sign-in, a client
/// that was turned away.
/// </summary>
/// <remarks>
/// <para><b>Delivery.</b> Every attached client receives every notice through <see cref="NoticeRaised"/>, in
/// the order of <see cref="EngineNotice.Sequence"/>. The engine keeps the most recent
/// <see cref="HistoryLength"/> notices, so that a client that attaches late or was away can catch up
/// (<see cref="GetRecentAsync"/>). Notices with a <see cref="EngineNotice.RepeatKey"/> are raised once per
/// occurrence of their condition, not once per event.</para>
/// <para><b>Presentation.</b> The engine proposes (<see cref="EngineNotice.Presentation"/>); the client that
/// owns the notification-area icon shows. Notices are never shown by the engine itself. While the
/// application is locked, clients show notices without the names of files and programs.</para>
/// <para><b>Threading and errors.</b> Thread-safe. <see cref="NoticeRaised"/> is raised on an arbitrary
/// thread; handlers must not block for long and must not throw. See <see cref="IDrivioEngine"/> for the
/// exceptions common to all members.</para>
/// </remarks>
public interface INotificationSource
{
    /// <summary>The number of recent notices the engine keeps: 200.</summary>
    const int HistoryLength = 200;

    /// <summary>Raised for every notice.</summary>
    event EventHandler<EngineEventArgs<EngineNotice>>? NoticeRaised;

    /// <summary>Returns the notices the engine still keeps, oldest first.</summary>
    /// <param name="afterSequence">Only notices with a larger sequence number are returned; 0 for all that are kept.</param>
    /// <param name="maxCount">The largest number to return (the newest ones are kept when there are more); values below 1 count as <see cref="HistoryLength"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The notices; empty when there are none. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<EngineNotice>> GetRecentAsync(long afterSequence, int maxCount, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the engine that the user has seen or dismissed a lasting condition, so that it is not presented
    /// again by this or any other client until it occurs anew.
    /// </summary>
    /// <param name="repeatKey">The <see cref="EngineNotice.RepeatKey"/> of the notice; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success, also for a key the engine does not know.</returns>
    ValueTask<EngineResult> AcknowledgeAsync(string repeatKey, CancellationToken cancellationToken);
}

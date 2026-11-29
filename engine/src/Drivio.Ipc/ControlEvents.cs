using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Transfer;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc;

/// <summary>
/// The complete event table of the control channel: every event of the engine surface, the progress events
/// of long-running methods, and the events of the connection itself.
/// </summary>
/// <remarks>
/// <para><b>Delivery.</b> An event with a <see cref="IpcEvent.Topic"/> goes to every attached client that
/// subscribed to the topic (all topics until the client says otherwise,
/// <see cref="ControlMethods.SubscribeEvents"/>). <see cref="ActivityBatch"/> goes to the connection that
/// owns the activity subscription; <see cref="InteractionRequested"/> to the connection chosen as handler;
/// progress events to the sender of the request, with the request's id in the envelope.</para>
/// <para><b>Back-pressure.</b> The server keeps a bounded queue of frames per connection. When a client does
/// not read, state events are coalesced to the latest value per subject (drive, transfer, save status)
/// where the event's contract allows it, activity batches are dropped and counted, and a client whose queue
/// still overflows is disconnected with <see cref="ChannelClosing"/>. A reconnecting client re-reads state;
/// sequence numbers in <see cref="DriveChange"/> and <see cref="EngineNotice"/> tell it what it missed.</para>
/// </remarks>
public static class ControlEvents
{
    private static readonly List<IpcEvent> Registry = [];

    // ---- connection

    /// <summary><c>channel.closing</c>: the last event before the server closes this connection on its own initiative.</summary>
    public static IpcEvent<ChannelClosing> ChannelClosing { get; } = Define<ChannelClosing>("channel.closing", string.Empty);

    // ---- engine surface

    /// <summary><c>engine.status.changed</c>: the engine's status changed.</summary>
    public static IpcEvent<EngineStatus> EngineStatusChanged { get; } =
        Define<EngineStatus>("engine.status.changed", "IEngineLifetime.StatusChanged", IpcEventTopics.Engine);

    /// <summary><c>drives.changed</c>: the drive list or a drive's live state changed.</summary>
    public static IpcEvent<DriveChange> DriveChanged { get; } =
        Define<DriveChange>("drives.changed", "IDriveManager.DriveChanged", IpcEventTopics.Drives);

    /// <summary><c>settings.changed</c>: the settings changed. Not sent while the application is locked; when the lock opens the engine sends every client one event with the document then in force.</summary>
    public static IpcEvent<SettingsChanged> SettingsChanged { get; } =
        Define<SettingsChanged>("settings.changed", "ISettingsService.Changed", IpcEventTopics.Settings);

    /// <summary><c>settings.presentation.changed</c>: language, font or language file changed.</summary>
    public static IpcEvent<PresentationSettings> PresentationChanged { get; } =
        Define<PresentationSettings>("settings.presentation.changed", "IEngineSettingsService.PresentationChanged", IpcEventTopics.Settings);

    /// <summary><c>lock.changed</c>: the status of the application lock changed.</summary>
    public static IpcEvent<LockChanged> LockChanged { get; } =
        Define<LockChanged>("lock.changed", "IAppLock.Changed", IpcEventTopics.Lock);

    /// <summary><c>activity.batch</c>: one batch of an activity subscription of this connection.</summary>
    public static IpcEvent<ActivityBatch> ActivityBatch { get; } =
        Define<ActivityBatch>("activity.batch", "IActivityObserver.OnActivity");

    /// <summary><c>activity.save.changed</c>: the saving state changed.</summary>
    public static IpcEvent<SaveStatus> SaveStatusChanged { get; } =
        Define<SaveStatus>("activity.save.changed", "IActivityService.SaveStatusChanged", IpcEventTopics.Saving);

    /// <summary><c>notices.raised</c>: a notice of the engine.</summary>
    public static IpcEvent<EngineNotice> NoticeRaised { get; } =
        Define<EngineNotice>("notices.raised", "INotificationSource.NoticeRaised", IpcEventTopics.Notices);

    /// <summary>
    /// <c>interactions.requested</c>: the engine asks this connection, which registered as a handler, to
    /// carry an interaction out. The client answers with <see cref="ControlMethods.RespondToInteraction"/>;
    /// it stops when <see cref="InteractionChanged"/> reports a final state for the same id first.
    /// </summary>
    public static IpcEvent<InteractionRequest> InteractionRequested { get; } =
        Define<InteractionRequest>("interactions.requested", "IInteractionHandler");

    /// <summary><c>interactions.changed</c>: the state of an interaction changed.</summary>
    public static IpcEvent<InteractionStatus> InteractionChanged { get; } =
        Define<InteractionStatus>("interactions.changed", "IInteractionBroker.InteractionChanged", IpcEventTopics.Interactions);

    // ---- progress of running requests

    /// <summary><c>engine.shutdown.progress</c>: progress of <see cref="ControlMethods.Shutdown"/>.</summary>
    public static IpcEvent<ShutdownProgress> ShutdownProgress { get; } = DefineProgress<ShutdownProgress>("engine.shutdown.progress");

    /// <summary><c>drives.choices.progress</c>: the number of entries found so far by <see cref="ControlMethods.ListChoices"/>.</summary>
    public static IpcEvent<CountProgress> ChoicesProgress { get; } = DefineProgress<CountProgress>("drives.choices.progress");

    /// <summary><c>config.import.progress</c>: progress of <see cref="ControlMethods.ImportConfiguration"/>.</summary>
    public static IpcEvent<ImportProgress> ImportProgress { get; } = DefineProgress<ImportProgress>("config.import.progress");

    /// <summary><c>items.progress</c>: progress of the item operations (<see cref="ControlMethods.RunItemOperation"/> and its siblings).</summary>
    public static IpcEvent<ItemOperationProgress> ItemProgress { get; } = DefineProgress<ItemOperationProgress>("items.progress");

    /// <summary>Upload, download and cleanup progress for one drive speed test.</summary>
    public static IpcEvent<DriveSpeedTestProgress> DriveSpeedTestProgress { get; } = DefineProgress<DriveSpeedTestProgress>("items.speedtest.progress");

    /// <summary>Every event of the control channel, in table order. The list is immutable.</summary>
    public static IReadOnlyList<IpcEvent> All { get; } = Registry.ToArray().AsReadOnly();

    /// <summary>Finds an event by its name on the wire.</summary>
    /// <param name="name">The name; compared ordinally.</param>
    /// <returns>The event, or <see langword="null"/> when the table has none with that name.</returns>
    public static IpcEvent? Find(string? name)
    {
        foreach (IpcEvent candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IpcEvent<T> Define<T>(string name, string member, IpcEventTopics topic = IpcEventTopics.None)
    {
        var definition = new IpcEvent<T>(IpcChannel.Control, name) { Member = member, Topic = topic };
        Registry.Add(definition);
        return definition;
    }

    private static IpcEvent<T> DefineProgress<T>(string name)
    {
        var definition = new IpcEvent<T>(IpcChannel.Control, name) { IsProgress = true };
        Registry.Add(definition);
        return definition;
    }
}

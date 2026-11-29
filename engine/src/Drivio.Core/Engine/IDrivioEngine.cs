using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;

namespace Drivio.Core.Engine;

/// <summary>
/// The engine as its clients see it: one object that gathers the focused services a user interface works
/// with. The user interface depends on this interface and on nothing behind it.
/// </summary>
/// <remarks>
/// <para><b>Two ways to reach an engine.</b> The engine either lives in the caller's own process (development
/// mode) or in the per-user background process, in which case an implementation of this interface forwards
/// every call over the control channel. Both behave the same: the same members, the same results, the same
/// events. A client never needs to know which one it has.</para>
/// <para><b>First call.</b> A client attaches with <see cref="IEngineLifetime.AttachAsync"/> before it uses
/// any other member.</para>
/// <para><b>Results, not exceptions.</b> Members report the outcome of an operation in the value they return.
/// Apart from <see cref="ArgumentNullException"/> and <see cref="ArgumentException"/> for arguments that
/// violate a documented precondition, two exceptions can come out of any asynchronous member:</para>
/// <list type="bullet">
/// <item><description><see cref="OperationCanceledException"/>, when the caller's token was cancelled before
/// the operation had any effect. Operations that were already under way report the cancellation in their
/// result instead, as each member documents.</description></item>
/// <item><description><see cref="EngineException"/>, only from an engine reached through the control
/// channel, when the engine cannot be reached or stops answering: kinds
/// <see cref="EngineErrorKind.EngineUnavailable"/>, <see cref="EngineErrorKind.ProtocolVersionMismatch"/>,
/// <see cref="EngineErrorKind.TooManyClients"/>. Whether the operation took effect is then unknown; state
/// is re-read after the client has attached again.</description></item>
/// <item><description><see cref="EngineException"/> of kind <see cref="EngineErrorKind.AppLocked"/>, from
/// an engine in the caller's process and from a remote one alike, when a member that is refused while the
/// application is locked has a return type that cannot express a failure (a plain list, a set of keys, a
/// state). Nothing was done. Members whose return type has an error or an outcome report the refusal
/// there, and the members documented with a neutral answer for the locked state (the settings document,
/// the cache figures, the activity snapshots) give that answer instead of throwing.</description></item>
/// </list>
/// <para><b>Threading.</b> Every member of every service is thread-safe. Synchronous members (the snapshot
/// properties) never block and never perform I/O. <b>Events may be raised on any thread</b>, also
/// concurrently for different services; within one service they arrive in the order the changes occurred.
/// Handlers must return quickly, must not throw, and marshal to their own thread when they touch
/// user-interface objects. A handler may call back into the engine.</para>
/// <para><b>Snapshots.</b> Everything the engine hands out is immutable. A snapshot property of a remote
/// engine holds the last value the engine announced; the matching <c>Get...Async</c> member asks the engine.</para>
/// <para><b>Application lock.</b> The engine enforces the lock for every member according to
/// <see cref="AppLockPolicy"/>; the documentation of each service names what stays allowed. A refused call
/// is answered with <see cref="EngineErrorKind.AppLocked"/> (or the equivalent outcome of its result type)
/// and has no effect.</para>
/// <para><b>Secrets.</b> Secret values - passwords, keys, tokens, PINs, answers to prompts - travel from a
/// client to the engine and never back. No result, snapshot or event contains one.</para>
/// <para><b>Lifetime.</b> Disposing an engine that runs in the caller's process stops it as
/// <see cref="IEngineLifetime.ShutdownAsync"/> with <see cref="PendingUploadHandling.LeaveForLater"/> would;
/// disposing a remote engine only detaches this client and leaves the engine and its drives running.</para>
/// </remarks>
public interface IDrivioEngine : IAsyncDisposable
{
    /// <summary>Handshake, ready state, shutdown and diagnostics.</summary>
    IEngineLifetime Lifetime { get; }

    /// <summary>The drive list, the live state of the drives, and the commands on them.</summary>
    IDriveManager Drives { get; }

    /// <summary>The application settings, language and font, the update check.</summary>
    IEngineSettingsService Settings { get; }

    /// <summary>The application lock.</summary>
    IAppLockService Lock { get; }

    /// <summary>Export and import of the configuration.</summary>
    IConfigTransferService Transfer { get; }

    /// <summary>Live activity, transfers, pending uploads and the saving state.</summary>
    IActivityService Activity { get; }

    /// <summary>The engine's notices to the user.</summary>
    INotificationSource Notifications { get; }

    /// <summary>What the engine needs done in front of the user: sign-in windows, questions, trust decisions.</summary>
    IInteractionBroker Interactions { get; }

    /// <summary>
    /// Cache usage, the list of cached files, and deleting cached content. While the application is locked
    /// the members answer with empty figures and delete nothing
    /// (<see cref="GuardedOperation.ManageCacheAndUploads"/>).
    /// </summary>
    ICacheMaintenance Cache { get; }

    /// <summary>Operations on files and folders of connected drives beyond ordinary file access: quick operations, trash, versions, links, locks, commands of the storage service.</summary>
    IDriveItemService Items { get; }
}

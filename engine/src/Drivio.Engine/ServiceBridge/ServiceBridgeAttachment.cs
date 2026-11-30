using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Engine.Runtime;
using Drivio.Ipc.Messages;
using Drivio.Mount.WinFsp.Windows;

namespace Drivio.Engine.ServiceBridge;

/// <summary>What a <see cref="ServiceBridgeAttachment"/> does for its engine.</summary>
public sealed record ServiceBridgeAttachmentOptions
{
    /// <summary>
    /// Ask the service to define the letter of every connected private drive in the user's linked logon
    /// session, so that elevated programs (or, for an elevated engine, standard programs) see it. Default true;
    /// a drive whose mount options switch the linked session off is left alone.
    /// </summary>
    public bool MapLinkedSessions { get; init; } = true;

    /// <summary>Hand the user's settings to the service while the user owns public drives there. Default true.</summary>
    public bool HandOverSettings { get; init; } = true;

    /// <summary>Tell the user's file manager about public drives the service mounts and unmounts. Default true.</summary>
    public bool AnnouncePublicDrives { get; init; } = true;

    /// <summary>Merge the notices of the user's public drives into the engine's own notices. Default true.</summary>
    public bool MergeNotices { get; init; } = true;

    /// <summary>Carry out the service's interactions for the user's public drives in this session. Default true.</summary>
    public bool HandleInteractions { get; init; } = true;

    /// <summary>
    /// The application secrets handed over with the settings (proxy password, application registrations);
    /// <see langword="null"/> hands over none and leaves the service's copies as they are.
    /// </summary>
    public Func<DriveSecrets?>? ApplicationSecrets { get; init; }

    /// <summary>Reads the device a drive letter leads to in this process's logon session; <see langword="null"/> for the Windows function.</summary>
    public Func<char, string?>? QueryDosDevice { get; init; }

    /// <summary>Tells the user's file manager about a drive; <see langword="null"/> for the shell's change notification.</summary>
    public Action<bool, string>? NotifyShell { get; init; }

    /// <summary>The per-user runtime folder for crash-safe public-drive icon and label records; <see langword="null"/> skips presentation.</summary>
    public string? PresentationJournalDirectory { get; init; }

    /// <summary>Replaces icon and label registration for tests; a null drive restores the previous values.</summary>
    public Action<Guid, DriveSnapshot?>? PresentPublicDrive { get; init; }

    /// <summary>Starts a prepared sign-in browser command; <see langword="null"/> for the operating-system launcher.</summary>
    public Func<ProcessStartInfo, bool>? LaunchBrowser { get; init; }
}

/// <summary>
/// Joins a per-user engine to the machine-wide service through a <see cref="MachineServiceBridge"/>: keeps
/// the letters of the engine's private drives defined in the user's linked logon session, hands the user's
/// settings to the service while the user owns public drives there, announces the service's public drives to
/// the user's file manager, merges their notices into the engine's, carries out their interactions in the
/// user's session, and refreshes the engine's machine facts whenever the service appears or goes away.
/// </summary>
/// <remarks>
/// <para>Background updates run on one ordered work queue. A hosted connect waits asynchronously for its owner
/// settings to reach the service, without waiting on other background work.</para>
/// <para>The machine facts reach the engine through its fact gathering, which asks
/// <see cref="ApplyTo"/>; until the engine has that hook, <see cref="MachineFacts.ServiceAvailable"/> stays as
/// the engine states it (see the work package's change requests).</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed partial class ServiceBridgeAttachment : IPublicDriveHost, IForwardedService, IAsyncDisposable
{
    private readonly IDrivioEngine _engine;
    private readonly MachineServiceBridge _bridge;
    private readonly ServiceBridgeAttachmentOptions _options;
    private readonly ILogger _logger;
    private readonly PublicDriveShellAnnouncer _announcer;
    private readonly UserDrivePresentation? _shellPresentation;
    private readonly Dictionary<Guid, DriveSnapshot> _knownPublic = [];
    private readonly Func<char, string?> _queryDosDevice;
    private readonly Channel<Func<CancellationToken, Task>> _work = Channel.CreateUnbounded<Func<CancellationToken, Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _settingsHandoverGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<Guid, MappedLetter> _mapped = [];
    private readonly object _gate = new();
    private Task _worker = Task.CompletedTask;
    private int _started;
    private int _disposed;

    private ServiceBridgeAttachment(IDrivioEngine engine, MachineServiceBridge bridge, ServiceBridgeAttachmentOptions options, ILoggerFactory loggers)
    {
        _engine = engine;
        _bridge = bridge;
        _options = options;
        _logger = loggers.CreateLogger<ServiceBridgeAttachment>();
        _announcer = options.NotifyShell is { } notify
            ? new PublicDriveShellAnnouncer(_logger, notify)
            : new PublicDriveShellAnnouncer(_logger);
        if (options.PresentPublicDrive is null && options.PresentationJournalDirectory is { } directory)
        {
            _shellPresentation = new UserDrivePresentation(directory, _logger);
        }
        _queryDosDevice = options.QueryDosDevice ?? QueryOwnDosDevice;
    }

    /// <summary>The bridge.</summary>
    public MachineServiceBridge Bridge => _bridge;

    /// <inheritdoc />
    event EventHandler<ServiceAvailability>? IForwardedService.AvailabilityChanged
    {
        add => _bridge.AvailabilityChanged += value;
        remove => _bridge.AvailabilityChanged -= value;
    }

    /// <inheritdoc />
    event EventHandler<ForwardedServiceEvent>? IForwardedService.ForwardedEventReceived
    {
        add => _bridge.ForwardedEventReceived += value;
        remove => _bridge.ForwardedEventReceived -= value;
    }

    /// <inheritdoc />
    ValueTask<TResponse> IForwardedService.ForwardAsync<TRequest, TResponse>(
        Drivio.Ipc.IpcMethod<TRequest, TResponse> method, TRequest request,
        Action<System.Text.Json.JsonElement>? progress, CancellationToken cancellationToken) =>
        _bridge.ForwardAsync(method, request, progress, cancellationToken);

    /// <summary>The private drives whose letter the service defined in the linked logon session, with the letter.</summary>
    public IReadOnlyDictionary<Guid, char> MappedLetters
    {
        get
        {
            lock (_gate)
            {
                return _mapped.ToDictionary(entry => entry.Key, entry => entry.Value.Letter);
            }
        }
    }

    /// <summary>Joins an engine and a bridge; nothing happens until <see cref="StartAsync"/>.</summary>
    /// <param name="engine">The per-user engine.</param>
    /// <param name="bridge">The bridge; the attachment owns it from now on.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="options">What to do; <see langword="null"/> for everything.</param>
    /// <returns>The attachment.</returns>
    public static ServiceBridgeAttachment Attach(
        IDrivioEngine engine, MachineServiceBridge bridge, ILoggerFactory loggerFactory, ServiceBridgeAttachmentOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return new ServiceBridgeAttachment(engine, bridge, options ?? new ServiceBridgeAttachmentOptions(), loggerFactory);
    }

    /// <summary>States the service's presence in the engine's machine facts; the hook the engine's fact gathering calls.</summary>
    /// <param name="facts">The engine's own facts.</param>
    /// <returns>The facts to publish.</returns>
    public MachineFacts ApplyTo(MachineFacts facts) => _bridge.ApplyTo(facts);

    /// <summary>Subscribes to the engine and the bridge and looks for the service.</summary>
    /// <param name="cancellationToken">Cancels the first look for the service.</param>
    /// <returns>True when a service answered.</returns>
    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("The attachment was started already.");
        }

        _worker = Task.Run(WorkLoopAsync);
        _engine.Drives.DriveChanged += OnEngineDriveChanged;
        _engine.Settings.Changed += OnSettingsChanged;
        _bridge.AvailabilityChanged += OnAvailabilityChanged;
        _bridge.DriveChanged += OnServiceDriveChanged;
        _bridge.NoticeRaised += OnServiceNotice;
        if (_options.HandleInteractions)
        {
            _bridge.SetInteractionHandler(new ServiceInteractionForwarder(_engine.Interactions, _engine.Settings, _logger, _options.LaunchBrowser));
        }

        return await _bridge.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits until the work queued so far has been done (for tests and for an orderly exit).</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the queue reached this point.</returns>
    public Task FlushAsync(CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_work.Writer.TryWrite(_ =>
        {
            done.TrySetResult();
            return Task.CompletedTask;
        }))
        {
            done.TrySetResult();
        }

        return done.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Unsubscribes, removes the letters the service defined for this engine, and closes the bridge.</summary>
    /// <returns>A task that completes when everything has been released.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _started) != 0)
        {
            _engine.Drives.DriveChanged -= OnEngineDriveChanged;
            _engine.Settings.Changed -= OnSettingsChanged;
            _bridge.AvailabilityChanged -= OnAvailabilityChanged;
            _bridge.DriveChanged -= OnServiceDriveChanged;
            _bridge.NoticeRaised -= OnServiceNotice;
            _bridge.SetInteractionHandler(null);
            Enqueue(UnmapAllAsync);
        }

        _work.Writer.TryComplete();
        try
        {
            await _worker.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The service attachment did not finish its work within 10 seconds.");
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _bridge.DisposeAsync().ConfigureAwait(false);
        _announcer.Reset();
        ResetPublicPresentation();
        _lifetime.Dispose();
    }

    /// <summary>Tells whether a device path names a volume of the file-system driver.</summary>
    /// <param name="devicePath">The path.</param>
    /// <returns>True for <c>\Device\Volume{GUID}</c>, with or without a network name after it.</returns>
    public static bool IsDriverVolume(string? devicePath) => devicePath is not null && VolumePattern().IsMatch(devicePath);

    [GeneratedRegex(@"^\\Device\\Volume\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}(\\[^\\]+\\[^\\]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VolumePattern();

    private static string? QueryOwnDosDevice(char letter)
    {
        char[] buffer = new char[1024];
        uint length = QueryDosDeviceW(letter + ":", buffer, (uint)buffer.Length);
        if (length == 0)
        {
            return null;
        }

        int end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? (int)length : end);
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string deviceName, [Out] char[] targetPath, uint max);

    private void Enqueue(Func<CancellationToken, Task> work)
    {
        if (!_work.Writer.TryWrite(work))
        {
            _logger.LogDebug("The service attachment is closed; work was dropped.");
        }
    }

    private async Task WorkLoopAsync()
    {
        await foreach (Func<CancellationToken, Task> work in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await work(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "A step of the service attachment failed.");
            }
        }
    }

    // ------------------------------------------------------------------ engine side

    private void OnEngineDriveChanged(object? sender, EngineEventArgs<DriveChange> e)
    {
        DriveChange change = e.Data;
        if (change.Kind == DriveChangeKind.Reset)
        {
            Enqueue(SyncAllAsync);
            return;
        }

        if (change.Drive is not { } drive)
        {
            return;
        }

        Enqueue(token => SyncDriveAsync(drive, change.Kind == DriveChangeKind.Removed, token));
    }

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        Enqueue(HandOverSettingsAsync);
        Enqueue(SyncPublicDrivesAsync);
    }

    private async Task SyncAllAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DriveSnapshot> drives = await _engine.Drives.GetDrivesAsync(cancellationToken).ConfigureAwait(false);
        HashSet<Guid> present = [.. drives.Select(drive => drive.Definition.Id)];
        List<Guid> gone;
        lock (_gate)
        {
            gone = [.. _mapped.Keys.Where(id => !present.Contains(id))];
        }

        foreach (Guid id in gone)
        {
            await UnmapAsync(id, cancellationToken).ConfigureAwait(false);
        }

        foreach (DriveSnapshot drive in drives)
        {
            await SyncDriveAsync(drive, removed: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SyncDriveAsync(DriveSnapshot drive, bool removed, CancellationToken cancellationToken)
    {
        Guid id = drive.Definition.Id;
        char? wanted = !removed && _options.MapLinkedSessions && _bridge.IsAvailable ? LinkedLetterOf(drive) : null;
        MappedLetter? current;
        lock (_gate)
        {
            current = _mapped.TryGetValue(id, out MappedLetter mapped) ? mapped : null;
        }

        if (current is { } existing && existing.Letter == wanted)
        {
            return;
        }

        if (current is not null)
        {
            await UnmapAsync(id, cancellationToken).ConfigureAwait(false);
        }

        if (wanted is not { } letter)
        {
            return;
        }

        string? device = _queryDosDevice(letter);
        if (!IsDriverVolume(device))
        {
            _logger.LogDebug("Letter {Letter}: does not lead to a volume of the driver in this session; nothing to map.", letter);
            return;
        }

        SessionMapResult result = await _bridge.MapSessionAsync(id, letter, device!, null, cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            _logger.LogInformation("The service did not define letter {Letter}: in the linked logon session: {Kind}.", letter, error.Kind);
            return;
        }

        lock (_gate)
        {
            _mapped[id] = new MappedLetter(letter, device!);
        }

        if (result.Mappings.Any(mapping => !mapping.Succeeded))
        {
            _logger.LogInformation("Letter {Letter}: could not be defined in every linked logon session.", letter);
        }
    }

    /// <summary>The letter a drive needs in the linked logon session: a connected private letter mount that asks for it.</summary>
    private static char? LinkedLetterOf(DriveSnapshot drive)
    {
        DriveStatus status = drive.Status;
        if (status.State != DriveState.Connected || status.Mount is not { Letter: { } letter } mount || mount.Kind.Scope != MountScope.Private)
        {
            return null;
        }

        return char.ToUpperInvariant(letter);
    }

    private async Task UnmapAsync(Guid driveId, CancellationToken cancellationToken)
    {
        MappedLetter mapped;
        lock (_gate)
        {
            if (!_mapped.Remove(driveId, out mapped))
            {
                return;
            }
        }

        if (_bridge.IsAvailable)
        {
            await _bridge.UnmapSessionAsync(driveId, mapped.Letter, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UnmapAllAsync(CancellationToken cancellationToken)
    {
        List<Guid> ids;
        lock (_gate)
        {
            ids = [.. _mapped.Keys];
        }

        foreach (Guid id in ids)
        {
            await UnmapAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandOverSettingsAsync(CancellationToken cancellationToken)
    {
        if (!_options.HandOverSettings || !_bridge.IsAvailable)
        {
            return;
        }

        if (await SendOwnerSettingsAsync(driveId: null, cancellationToken).ConfigureAwait(false) is { } error)
        {
            _logger.LogWarning("The service did not take the settings: {Kind}.", error.Kind);
        }
    }

    private async Task<EngineError?> SendOwnerSettingsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        await _settingsHandoverGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A caller with permission to manage someone else's drive does not supply its owner settings.
            IReadOnlyList<ServiceDrive> own = await _bridge.GetDrivesAsync(ownOnly: true, cancellationToken).ConfigureAwait(false);
            if (own.Count == 0 || (driveId is { } id && !own.Any(drive => drive.Definition.Id == id)))
            {
                return null;
            }

            EngineResult result = await _bridge.PutSettingsAsync(
                _engine.Settings.Current, _options.ApplicationSecrets?.Invoke(), cancellationToken).ConfigureAwait(false);
            return result.Error;
        }
        finally
        {
            _settingsHandoverGate.Release();
        }
    }

    // ------------------------------------------------------------------ service side

    private void OnAvailabilityChanged(object? sender, ServiceAvailability availability)
    {
        if (availability.Available)
        {
            // The service released the letters of an earlier connection; define them again.
            lock (_gate)
            {
                _mapped.Clear();
            }

            Enqueue(SyncAllAsync);
            Enqueue(HandOverSettingsAsync);
            Enqueue(SyncPublicDrivesAsync);
        }
        else
        {
            lock (_gate)
            {
                _mapped.Clear();
            }

            if (_options.AnnouncePublicDrives)
            {
                _announcer.Reset();
            }

            ResetPublicPresentation();
        }

        Enqueue(async token =>
        {
            try
            {
                await _engine.Lifetime.RefreshMachineFactsAsync(token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EngineException or InvalidOperationException)
            {
                _logger.LogDebug(exception, "The engine's machine facts could not be refreshed.");
            }
        });
    }

    // The bridge raises this on its own event-loop thread; run it on the single work queue so public-drive
    // change processing stays serialized with SyncPublicDrivesAsync, which also runs there.
    private void OnServiceDriveChanged(object? sender, DriveChange change) =>
        Enqueue(_ =>
        {
            ApplyServiceDriveChange(change);
            return Task.CompletedTask;
        });

    private void ApplyServiceDriveChange(DriveChange change)
    {
        if (change.Kind == DriveChangeKind.Reset)
        {
            ResetPublicPresentation();
        }
        else if (change.Drive is { } drive)
        {
            lock (_gate)
            {
                if (change.Kind == DriveChangeKind.Removed)
                {
                    _knownPublic.Remove(change.DriveId);
                }
                else
                {
                    _knownPublic[change.DriveId] = drive;
                }
            }

            PresentPublic(change.DriveId, change.Kind == DriveChangeKind.Removed ? null : drive);
        }
        else if (change.Kind == DriveChangeKind.Removed)
        {
            lock (_gate)
            {
                _knownPublic.Remove(change.DriveId);
            }

            PresentPublic(change.DriveId, null);
        }

        if (_options.AnnouncePublicDrives)
        {
            _announcer.OnDriveChanged(change);
        }

        try
        {
            DriveChanged?.Invoke(this, change);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A handler of a public drive's change failed.");
        }
    }

    private async Task SyncPublicDrivesAsync(CancellationToken cancellationToken)
    {
        if (!_bridge.IsAvailable)
        {
            return;
        }

        IReadOnlyList<ServiceDrive> listed = await _bridge.GetDrivesAsync(ownOnly: false, cancellationToken).ConfigureAwait(false);
        HashSet<Guid> present = [.. listed.Select(drive => drive.Definition.Id)];
        DriveSnapshot[] removed;
        lock (_gate)
        {
            removed = [.. _knownPublic.Where(entry => !present.Contains(entry.Key)).Select(entry => entry.Value)];
        }

        foreach (DriveSnapshot drive in removed)
        {
            ApplyServiceDriveChange(new DriveChange
            {
                Kind = DriveChangeKind.Removed, DriveId = drive.Definition.Id, Drive = drive,
            });
        }

        foreach (ServiceDrive serviceDrive in listed)
        {
            var drive = new DriveSnapshot(serviceDrive.Definition, serviceDrive.Status);
            ApplyServiceDriveChange(new DriveChange
            {
                Kind = DriveChangeKind.StatusChanged, DriveId = drive.Definition.Id, Drive = drive,
            });
        }
    }

    private void PresentPublic(Guid id, DriveSnapshot? drive)
    {
        if (_options.PresentPublicDrive is { } fake)
        {
            fake(id, drive);
            return;
        }

        if (_shellPresentation is null)
        {
            return;
        }

        if (drive is null)
        {
            _shellPresentation.Remove(id);
        }
        else
        {
            var settings = _engine.Settings.Current;
            bool darkIcon = EngineContext.UseDarkIconVariant(settings.Appearance.Theme);
            DriveIcon? icon = DriveRuntimeMapper.ResolveIcon(drive.Definition, settings,
                EngineContext.ResolveMountedIcon(drive.Definition.FindDescriptor(), darkIcon, drive.Definition.Advanced.Icon), darkIcon);
            _shellPresentation.Apply(drive, icon);
        }
    }

    private void ResetPublicPresentation()
    {
        Guid[] known;
        lock (_gate)
        {
            known = [.. _knownPublic.Keys];
            _knownPublic.Clear();
        }

        if (_options.PresentPublicDrive is { } fake)
        {
            foreach (Guid id in known)
            {
                fake(id, null);
            }
        }
        else
        {
            _shellPresentation?.Reset();
        }
    }

    // ------------------------------------------------------------------ IPublicDriveHost

    /// <inheritdoc />
    public event EventHandler<DriveChange>? DriveChanged;

    /// <inheritdoc />
    bool IPublicDriveHost.IsAvailable => _bridge.IsAvailable;

    bool IForwardedService.IsAvailable => _bridge.IsAvailable;

    /// <inheritdoc />
    public async ValueTask<DriveOperationResult> PutAsync(DriveDefinition definition, DriveSecrets? secrets, CancellationToken cancellationToken)
    {
        DriveOperationResult result = await _bridge.PutDriveAsync(definition, secrets, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
        {
            // The user owns a public drive now: the service runs it with the user's settings.
            Enqueue(HandOverSettingsAsync);
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken)
    {
        if (_options.HandOverSettings)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_bridge.RequestTimeout);
            EngineError? error;
            try
            {
                error = await SendOwnerSettingsAsync(driveId, deadline.Token).ConfigureAwait(false);
            }
            catch (EngineException exception)
            {
                error = exception.Error;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                error = EngineError.Create(EngineErrorKind.Timeout, "The service did not receive the owner's settings in time.");
            }

            if (error is not null)
            {
                return new DriveOperationResult { DriveId = driveId, Error = error with { DriveId = driveId } };
            }
        }

        return await _bridge.ConnectAsync(driveId, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken) =>
        _bridge.DisconnectAsync(driveId, options, cancellationToken);

    /// <inheritdoc />
    public ValueTask<DriveOperationResult> RemoveAsync(Guid driveId, bool discardPendingUploads, CancellationToken cancellationToken) =>
        _bridge.RemoveDriveAsync(driveId, discardPendingUploads, cancellationToken);

    private void OnServiceNotice(object? sender, EngineNotice notice)
    {
        if (!_options.MergeNotices)
        {
            return;
        }

        if (_engine.Notifications is not NotificationCenter center)
        {
            _logger.LogDebug("A notice of the service cannot be merged into this engine's notices.");
            return;
        }

        switch (notice.Kind)
        {
            case EngineNoticeKind.Volume when notice.Volume is { } volume:
                center.RaiseVolume(volume);
                break;
            case EngineNoticeKind.Error when notice.Error is { } error:
                center.RaiseError(error);
                break;
            default:
                center.Raise(notice.Kind, notice.DriveId, notice.Arguments, notice.Error, notice.RepeatKey, notice.Path);
                break;
        }
    }

    private readonly record struct MappedLetter(char Letter, string Device);
}

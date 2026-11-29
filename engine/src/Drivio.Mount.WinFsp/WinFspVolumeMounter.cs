using Fsp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.FileSystem;
using Drivio.Mount.WinFsp.Adapter;
using Drivio.Mount.WinFsp.Driver;
using Drivio.Mount.WinFsp.Interop;
using Drivio.Mount.WinFsp.Windows;

namespace Drivio.Mount.WinFsp;

/// <summary>
/// Mounts <see cref="IVirtualVolume"/> instances through the WinFsp file-system driver: on a drive letter as
/// a network drive (with a UNC name) or as a local disk, or into an empty folder; private to the current
/// logon session, or - from an elevated process - public through the Mount Manager.
/// </summary>
/// <remarks>
/// <para>What can be mounted in the current process is reported by <see cref="GetCapabilitiesAsync"/>,
/// which probes the driver and the process instead of assuming. Mounts that need the optional background
/// service (public network drives, public folders, letters for the linked logon session, network shares,
/// mounts before sign-in) are reported as unavailable with the reason.</para>
/// <para>The mounter records the letters, folders and shell registrations it makes in a small journal
/// (<see cref="WinFspMounterOptions.JournalDirectory"/>), which is how
/// <see cref="CleanupStaleMountsAsync"/> proves that a leftover is this product's own.</para>
/// <para>All members are thread-safe. No member throws for mount failures; they are returned as
/// <see cref="MountError"/>.</para>
/// </remarks>
public sealed class WinFspVolumeMounter : IVolumeMounter
{
    private static readonly TimeSpan MountExGraceAfterTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DriverRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly WinFspMounterOptions _options;
    private readonly IDriverProbe _driver;
    private readonly IShellNotifier _shell;
    private readonly MountJournal _journal;
    private readonly TimeProvider _time;
    private readonly ProcessFacts _process;
    private readonly bool _serviceMode;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, MountedVolume> _mounts = [];
    private readonly HashSet<Guid> _pendingDrives = [];
    private readonly HashSet<char> _reservedLetters = [];
    private readonly HashSet<string> _reservedPrefixes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reservedFolders = new(StringComparer.OrdinalIgnoreCase);
    private DriverStatus? _driverStatus;
    private long _driverStatusTimestamp;
    private int _disposed;

    /// <summary>Creates a mounter with the default settings.</summary>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    public WinFspVolumeMounter(ILoggerFactory loggerFactory)
        : this(loggerFactory, new WinFspMounterOptions())
    {
    }

    /// <summary>Creates a mounter.</summary>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    /// <param name="options">The mounter's settings; must not be <see langword="null"/>.</param>
    public WinFspVolumeMounter(ILoggerFactory loggerFactory, WinFspMounterOptions options)
        : this(loggerFactory, options, driver: null, shell: null)
    {
    }

    /// <summary>Creates a mounter with replaceable system parts (tests).</summary>
    internal WinFspVolumeMounter(ILoggerFactory loggerFactory, WinFspMounterOptions options, IDriverProbe? driver, IShellNotifier? shell)
        : this(loggerFactory, options, driver, shell, process: null)
    {
    }

    /// <summary>Creates a mounter with replaceable system parts and process facts (tests).</summary>
    internal WinFspVolumeMounter(ILoggerFactory loggerFactory, WinFspMounterOptions options, IDriverProbe? driver, IShellNotifier? shell, ProcessFacts? process)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MountPointCheckInterval, TimeSpan.Zero);

        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<WinFspVolumeMounter>();
        _options = options;
        _time = options.TimeProvider;
        _driver = driver ?? new WinFspDriver(_logger);
        _shell = shell ?? new ShellNotifier(loggerFactory.CreateLogger<ShellNotifier>());
        _process = process ?? ProcessFacts.Current();
        _serviceMode = options.ServiceMode ?? _process.SessionId == 0;
        _journal = new MountJournal(options.ResolveJournalDirectory(), _process.SessionId, _logger);
    }

    /// <summary>True when the mounter works for the machine-wide service (<see cref="WinFspMounterOptions.ServiceMode"/>).</summary>
    internal bool IsServiceMode => _serviceMode;

    /// <summary>The journal file of this mounter, or <see langword="null"/> when the journal is off (tests and diagnostics).</summary>
    internal string? JournalFile => _journal.FilePath;

    /// <inheritdoc/>
    public IReadOnlyList<IMountedVolume> MountedVolumes
    {
        get
        {
            lock (_gate)
            {
                return [.. _mounts.Values.Where(static mount => mount.State is MountState.Mounted or MountState.Unmounting)];
            }
        }
    }

    // ================================================================== capabilities

    /// <inheritdoc/>
    public ValueTask<MounterCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DriverStatus driver = ProbeDriver(fresh: true);
        var kinds = new List<MountKindSupport>(MountKind.All.Count);
        foreach (MountKind kind in MountKind.All)
            kinds.Add(Evaluate(kind, driver));

        return ValueTask.FromResult(new MounterCapabilities
        {
            Driver = driver,
            Kinds = kinds,
            LocalDiskVariants = [LocalDiskVariant.Standard],
            CanMapLinkedLogonSession = false,
            CanShareOnLan = false,
            CanRegisterShellPresentation = !_serviceMode && ProbeShellRegistration(),
            CanMountBeforeSignIn = _serviceMode,
            DeferredCompletion = DeferredCompletion.All,
            SupportsCacheManager = driver.IsReady,
        });
    }

    /// <summary>Decides whether a mount kind can be made in this process, given the driver's state.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="driver">The driver's state.</param>
    /// <returns>The support entry.</returns>
    internal MountKindSupport Evaluate(MountKind kind, DriverStatus driver)
    {
        if (!driver.IsReady)
            return new MountKindSupport(kind, MountAvailability.DriverUnavailable, driver.Detail ?? driver.State.ToString());

        if (kind.Target == MountTargetKind.Folder && kind.Appearance == MountAppearance.NetworkDrive)
        {
            // Observed with driver 2.2: a volume with a UNC name cannot be attached to a folder
            // (the driver answers "network access denied").
            return new MountKindSupport(kind, MountAvailability.Unsupported,
                "The driver attaches network volumes to drive letters only; a folder mount must be a local disk.");
        }

        if (kind.Scope == MountScope.Public)
        {
            if (kind.Target == MountTargetKind.DriveLetter && kind.Appearance == MountAppearance.LocalDisk)
            {
                return _process.IsElevated
                    ? new MountKindSupport(kind, MountAvailability.Available)
                    : new MountKindSupport(kind, MountAvailability.RequiresElevation,
                        "A drive letter for every session is defined through the Mount Manager, which needs administrator rights.");
            }

            // The service defines its letters in the machine's global name space and its folders for every
            // account; a per-user process can do neither for a network volume.
            if (_serviceMode)
                return new MountKindSupport(kind, MountAvailability.Available);

            return new MountKindSupport(kind, MountAvailability.RequiresService,
                kind.Target == MountTargetKind.DriveLetter
                    ? "A network drive letter for every session and service needs the background service."
                    : "A folder mount visible to every account and service needs the background service.");
        }

        return new MountKindSupport(kind, MountAvailability.Available);
    }

    private static bool ProbeShellRegistration()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? classes = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes", writable: true);
            return classes is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private DriverStatus ProbeDriver(bool fresh)
    {
        lock (_gate)
        {
            if (!fresh && _driverStatus is { } cached && _time.GetElapsedTime(_driverStatusTimestamp) < _options.DriverProbeLifetime)
                return cached;
        }

        DriverStatus status;
        try
        {
            status = _driver.Probe();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DriverProbeFailed(_logger, ex);
            status = new DriverStatus { State = DriverState.Unusable, MinimumVersion = WinFspDriver.MinimumVersion, Detail = ex.Message };
        }

        lock (_gate)
        {
            _driverStatus = status;
            _driverStatusTimestamp = _time.GetTimestamp();
        }

        return status;
    }

    // ================================================================== letters

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<DriveLetterInfo>> GetDriveLettersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<char, MountedVolume> own = OwnLetters();
        IReadOnlyList<MountJournalEntry> stale = StaleEntries();

        var letters = new List<DriveLetterInfo>(26);
        for (char letter = 'A'; letter <= 'Z'; letter++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            letters.Add(Describe(letter, own, stale));
        }

        return ValueTask.FromResult<IReadOnlyList<DriveLetterInfo>>(letters);
    }

    private DriveLetterInfo Describe(char letter, Dictionary<char, MountedVolume> own, IReadOnlyList<MountJournalEntry> stale)
    {
        if (own.TryGetValue(letter, out MountedVolume? mounted))
            return new DriveLetterInfo(letter, DriveLetterUse.OwnMount, mounted.DriveId, mounted.Adapter.CurrentLabel);

        LetterOccupant occupant = DriveLetterScanner.Read(letter);
        if (occupant.IsFree)
            return new DriveLetterInfo(letter, DriveLetterUse.Free);

        if (occupant.Target is { } target && FindStale(stale, letter, target) is not null)
            return new DriveLetterInfo(letter, DriveLetterUse.StaleOwnMount);

        (DriveLetterUse use, string? description) = DriveLetterScanner.Classify(occupant);
        return new DriveLetterInfo(letter, use, null, description);
    }

    private Dictionary<char, MountedVolume> OwnLetters()
    {
        lock (_gate)
        {
            var own = new Dictionary<char, MountedVolume>();
            foreach (MountedVolume mount in _mounts.Values)
            {
                if (mount.MountPoint.Letter is { } letter && mount.State is MountState.Mounted or MountState.Unmounting or MountState.Mounting)
                    own[letter] = mount;
            }

            return own;
        }
    }

    private IReadOnlyList<MountJournalEntry> StaleEntries() =>
        [.. _journal.Load().Where(entry => !IsCurrentProcess(entry) && !MountJournal.IsOwnerAlive(entry))];

    private bool IsCurrentProcess(MountJournalEntry entry) =>
        entry.ProcessId == _process.ProcessId && (entry.ProcessStartUtc - _process.StartUtc).Duration() < TimeSpan.FromSeconds(2);

    private static MountJournalEntry? FindStale(IReadOnlyList<MountJournalEntry> stale, char letter, string target)
    {
        foreach (MountJournalEntry entry in stale)
        {
            if (entry.Letter == letter && string.Equals(entry.DeviceTarget, target, StringComparison.OrdinalIgnoreCase)
                && !DeviceAnswers(Win32.RootPath(letter)))
            {
                return entry;
            }
        }

        return null;
    }

    private static bool DeviceAnswers(string root)
    {
        int error = Win32.TryGetVolumeInformation(root, out _);
        return error is not (NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND or 15 or 55 or 161 or 433 or NativeMethods.ERROR_NOT_READY or 1005);
    }

    // ================================================================== stale clean-up

    /// <inheritdoc/>
    public async ValueTask<StaleMountCleanupResult> CleanupStaleMountsAsync(CancellationToken cancellationToken)
    {
        var removedLetters = new List<char>();
        var removedFolders = new List<string>();
        var failures = new List<MountError>();

        foreach (MountJournalEntry entry in StaleEntries())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.Letter is { } letter && entry.DeviceTarget is { } target)
            {
                string device = Win32.DeviceName(letter);
                string? current = Win32.QueryDosDevice(device);
                if (current is not null && string.Equals(current, target, StringComparison.OrdinalIgnoreCase) && !DeviceAnswers(Win32.RootPath(letter)))
                {
                    int error = Win32.RemoveDosDevice(device, current);
                    if (error == 0)
                    {
                        removedLetters.Add(letter);
                        Log.StaleLetterRemoved(_logger, letter);
                        await AnnounceStaleRemovalAsync(letter, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        failures.Add(MountErrors.Create(MountErrorKind.AccessDenied, $"The stale letter {letter}: could not be removed.", win32: error));
                    }
                }
            }

            if (entry.FolderPath is { } folder)
            {
                string? link = FolderMountPoint.ReadTarget(folder);
                if (link is not null && entry.DeviceTarget is { } folderTarget
                    && string.Equals(link, folderTarget, StringComparison.OrdinalIgnoreCase)
                    && !DeviceAnswers(folder + "\\"))
                {
                    try
                    {
                        Directory.Delete(folder, recursive: false);
                        removedFolders.Add(folder);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(MountErrors.Create(MountErrorKind.AccessDenied, "A stale mount folder could not be removed: " + ex.Message));
                    }
                }

                if (entry.RecreateFolderAttributes is { } attributes && !Directory.Exists(folder))
                {
                    if (FolderMountPoint.Restore(folder, attributes) is { } problem)
                        failures.Add(MountErrors.Create(MountErrorKind.Unknown, "A mount folder could not be created again: " + problem));
                }
            }

            if (entry.Registrations is { } registrations)
            {
                foreach (string failure in ShellRegistrations.Remove(registrations, _logger))
                    failures.Add(MountErrors.Create(MountErrorKind.ShellPresentationFailed, failure));
            }

            _journal.Remove(candidate => candidate.DriveId == entry.DriveId && candidate.ProcessId == entry.ProcessId);
        }

        removedLetters.Sort();
        return new StaleMountCleanupResult { RemovedLetters = removedLetters, RemovedFolders = removedFolders, Failures = failures };
    }

    private async Task AnnounceStaleRemovalAsync(char letter, CancellationToken cancellationToken)
    {
        string root = Win32.RootPath(letter);
        try
        {
            await _shell.CloseWindowsBelowAsync(root, cancellationToken).ConfigureAwait(false);
            await _shell.AnnounceRemovalAsync(root, letter, isNetwork: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Log.DisposeFailed(_logger, ex);
        }
    }

    // ================================================================== preflight

    /// <inheritdoc/>
    public ValueTask<MountError?> PreflightAsync(MountRequest request, VolumeFacts? facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (CheckRequest(request, facts) is { } invalid)
            return ValueTask.FromResult<MountError?>(invalid);

        lock (_gate)
        {
            if (_mounts.ContainsKey(request.DriveId) || _pendingDrives.Contains(request.DriveId))
                return ValueTask.FromResult<MountError?>(MountErrors.Create(MountErrorKind.AlreadyMounted, "The drive is already mounted."));
        }

        DriverStatus driver = ProbeDriver(fresh: false);
        if (MountErrors.FromDriver(driver) is { } driverError)
            return ValueTask.FromResult<MountError?>(driverError);
        if (MountErrors.FromAvailability(Evaluate(request.Kind, driver)) is { } kindError)
            return ValueTask.FromResult<MountError?>(kindError);

        if (request.Options.UncPrefix is { } prefix && IsPrefixTaken(prefix))
            return ValueTask.FromResult<MountError?>(MountErrors.Create(MountErrorKind.UncPrefixInUse, "Another mounted volume uses the UNC name."));

        if (request.Target.Kind == MountTargetKind.Folder)
        {
            string folder = FolderMountPoint.Normalize(request.Target.FolderPath!);
            lock (_gate)
            {
                if (_reservedFolders.Contains(folder))
                    return ValueTask.FromResult<MountError?>(MountErrors.Create(MountErrorKind.MountPointInUse, "The folder is being used by another mount."));
            }

            return ValueTask.FromResult(FolderMountPoint.Check(folder));
        }

        IReadOnlyList<MountJournalEntry> stale = StaleEntries();
        if (request.Target.Letter is { } letter)
            return ValueTask.FromResult(CheckLetter(letter, stale));

        return ValueTask.FromResult<MountError?>(
            ChooseLetter(request.Target, stale) is null
                ? MountErrors.Create(MountErrorKind.NoFreeDriveLetter, "No drive letter outside the exclusions is free.")
                : null);
    }

    private static MountError? CheckRequest(MountRequest request, VolumeFacts? facts)
    {
        if (MountRequestValidator.Validate(request, facts) is { } invalid)
            return invalid;
        if (request.Options.LanShare is not null)
            return MountErrors.Create(MountErrorKind.NotSupported, "Network sharing needs the background service.", requiresElevation: true);
        if (request.Options.Appearance == MountAppearance.LocalDisk && request.Options.LocalDiskVariant != LocalDiskVariant.Standard)
            return MountErrors.Create(MountErrorKind.NotSupported, "The plug-and-play disk variant is not available.");

        if (request.Options.FileSecurityDescriptorSddl is { } fileSddl && !SecurityDescriptors.TryConvert(fileSddl, out _, out string? fileProblem))
            return MountErrors.Create(MountErrorKind.InvalidOptions, "The file security descriptor is invalid: " + fileProblem);
        if (request.Options.MountPointSecurityDescriptorSddl is { } pointSddl && !SecurityDescriptors.TryConvert(pointSddl, out _, out string? pointProblem))
            return MountErrors.Create(MountErrorKind.InvalidOptions, "The mount point security descriptor is invalid: " + pointProblem);

        return null;
    }

    private MountError? CheckLetter(char letter, IReadOnlyList<MountJournalEntry> stale)
    {
        lock (_gate)
        {
            if (_reservedLetters.Contains(letter))
                return MountErrors.Create(MountErrorKind.MountPointInUse, $"The letter {letter}: is being used by another mount.", win32: NativeMethods.ERROR_ALREADY_ASSIGNED);
        }

        LetterOccupant occupant = DriveLetterScanner.Read(letter);
        if (occupant.IsFree)
            return null;
        if (occupant.Target is { } target && FindStale(stale, letter, target) is not null)
            return null;
        return MountErrors.Create(MountErrorKind.MountPointInUse, $"The letter {letter}: is in use.", win32: NativeMethods.ERROR_ALREADY_ASSIGNED);
    }

    private char? ChooseLetter(MountTarget target, IReadOnlyList<MountJournalEntry> stale)
    {
        string exclusions = target.AutoLetterExclusions ?? string.Empty;
        IEnumerable<char> order = target.AutoLetterOrder == DriveLetterSearchOrder.Ascending
            ? Enumerable.Range('A', 26).Select(static code => (char)code)
            : Enumerable.Range('A', 26).Select(static code => (char)code).Reverse();

        foreach (char letter in order)
        {
            if (exclusions.Contains(letter, StringComparison.Ordinal))
                continue;
            if (CheckLetter(letter, stale) is null)
                return letter;
        }

        return null;
    }

    private bool IsPrefixTaken(UncPrefix prefix)
    {
        string text = prefix.ToPrefixString();
        lock (_gate)
            return _reservedPrefixes.Contains(text);
    }

    // ================================================================== mount

    /// <inheritdoc/>
    public async ValueTask<MountResult> MountAsync(IVirtualVolume volume, MountRequest request, IProgress<MountProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(request);

        if (Volatile.Read(ref _disposed) != 0)
            return MountResult.Failed(MountErrors.Create(MountErrorKind.NotSupported, "The mounter has been disposed."));

        long started = _time.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(request.Options.Timeouts.Mount);

        Report(progress, MountStage.Validating);
        VolumeFacts facts = volume.Facts;
        if (CheckRequest(request, facts) is { } invalid)
            return MountResult.Failed(invalid);

        lock (_gate)
        {
            if (_mounts.ContainsKey(request.DriveId) || !_pendingDrives.Add(request.DriveId))
                return MountResult.Failed(MountErrors.Create(MountErrorKind.AlreadyMounted, "The drive is already mounted."));
        }

        var attempt = new MountAttempt(volume);
        try
        {
            MountResult result = await MountCoreAsync(volume, request, facts, attempt, progress, limit.Token).ConfigureAwait(false);
            if (result.Succeeded)
                Log.Mounted(_logger, request.DriveId, request.Kind.Target, request.Options.Appearance, (long)_time.GetElapsedTime(started).TotalMilliseconds);
            else
                Log.MountFailed(_logger, request.DriveId, result.Error!.Kind, result.Error.Message);
            return result;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            await attempt.UndoAsync(this).ConfigureAwait(false);
            MountError error = cancellationToken.IsCancellationRequested
                ? MountErrors.Create(MountErrorKind.Cancelled, "The mount was cancelled.")
                : MountErrors.Create(MountErrorKind.Timeout, "The mount did not complete in time.");
            Log.MountFailed(_logger, request.DriveId, error.Kind, error.Message);
            return MountResult.Failed(error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await attempt.UndoAsync(this).ConfigureAwait(false);
            Log.MountCrashed(_logger, request.DriveId, ex);
            return MountResult.Failed(MountErrors.Create(MountErrorKind.Unknown, ex.Message));
        }
        finally
        {
            lock (_gate)
            {
                _pendingDrives.Remove(request.DriveId);
                if (!attempt.Succeeded)
                    ReleaseReservations(attempt);
            }
        }
    }

    private async Task<MountResult> MountCoreAsync(
        IVirtualVolume volume,
        MountRequest request,
        VolumeFacts facts,
        MountAttempt attempt,
        IProgress<MountProgress>? progress,
        CancellationToken cancellationToken)
    {
        MountOptions options = request.Options;
        bool isNetwork = options.Appearance == MountAppearance.NetworkDrive;
        bool isPublic = options.Scope == MountScope.Public;

        // ---------------------------------------------------------------- driver
        Report(progress, MountStage.CheckingDriver);
        DriverStatus driver = await WaitForDriverAsync(options.Timeouts.DriverAvailability, cancellationToken).ConfigureAwait(false);
        if (MountErrors.FromDriver(driver) is { } driverError)
            return MountResult.Failed(driverError);
        if (MountErrors.FromAvailability(Evaluate(request.Kind, driver)) is { } kindError)
            return MountResult.Failed(kindError);

        // ---------------------------------------------------------------- mount point
        Report(progress, MountStage.SelectingMountPoint);
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectMountPoint(request, attempt) is { } pointError)
            return MountResult.Failed(pointError);
        Report(progress, MountStage.SelectingMountPoint, attempt.Letter is { } chosen ? Win32.DeviceName(chosen) : "folder");

        // ---------------------------------------------------------------- file system
        Report(progress, MountStage.CreatingFileSystem);
        cancellationToken.ThrowIfCancellationRequested();
        string ownerSid = request.OwnerSid ?? _process.UserSid;
        string fileSddl = options.FileSecurityDescriptorSddl ?? SecurityDescriptors.BuildStandardSddl(ownerSid, options.Scope);
        if (!SecurityDescriptors.TryConvert(fileSddl, out byte[] fileDescriptor, out string? sddlProblem))
            return MountResult.Failed(MountErrors.Create(MountErrorKind.InvalidOptions, "The security descriptor is invalid: " + sddlProblem));
        byte[]? pointDescriptor = null;
        if (options.MountPointSecurityDescriptorSddl is { } pointSddl && SecurityDescriptors.TryConvert(pointSddl, out byte[] converted, out _))
            pointDescriptor = converted;

        var adapter = new VolumeAdapter(volume, options, facts, fileDescriptor, _loggerFactory.CreateLogger<VolumeAdapter>());
        var host = new FileSystemHost(adapter);
        if (isNetwork && options.UncPrefix is { } prefix)
            host.Prefix = prefix.ToPrefixString();
        attempt.Adapter = adapter;
        attempt.Host = host;

        string rootPath = attempt.Letter is { } letter ? Win32.RootPath(letter) : attempt.FolderPath! + "\\";
        var info = new VolumeMountInfo
        {
            DriveId = request.DriveId,
            RootPath = rootPath,
            UncRootPath = isNetwork ? options.UncPrefix!.ToUncPath() + "\\" : null,
            IsNetworkDrive = isNetwork,
            IsPublic = isPublic,
            IsReadOnly = options.IsEffectivelyReadOnly(facts),
        };

        CancellationToken mountToken = cancellationToken;
        adapter.MountedHandler = () => NotifyVolumeMounted(volume, info, attempt, mountToken);

        if (attempt.FolderPath is { } folderPath)
        {
            if (FolderMountPoint.Prepare(folderPath, out FileAttributes? existing) is { } prepareError)
                return MountResult.Failed(prepareError);
            attempt.RecreateFolderAttributes = existing;
        }

        // ---------------------------------------------------------------- driver mount
        Report(progress, MountStage.Mounting);
        string driverMountPoint = attempt.Letter is { } mountLetter
            ? DriverMountPoint(mountLetter, isPublic, isNetwork, _serviceMode)
            : attempt.FolderPath!;
        uint debugFlags = 0;
        if (options.Diagnostics.DriverTracePath is { } tracePath)
        {
            FileSystemHost.SetDebugLogFile(tracePath);
            debugFlags = uint.MaxValue;
        }

        int status = await RunMountExAsync(
            host,
            driverMountPoint,
            (uint)Math.Max(0, options.DispatcherThreadCount),
            pointDescriptor,
            options.Adapter.Guard == OperationGuard.VolumeWide,
            debugFlags,
            cancellationToken).ConfigureAwait(false);

        if (status < 0)
        {
            attempt.Host = null;
            attempt.Adapter = null;
            host.Dispose();
            adapter.ReleaseResources();
            if (attempt.VolumeMounted)
                await SafeUnmountedAsync(volume, UnmountReason.MountFailed).ConfigureAwait(false);
            attempt.VolumeMounted = false;
            RestoreFolder(attempt);

            // A volume that gave up because the attempt was cancelled or timed out did not reject the mount.
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt.VolumeRejected is { } rejected)
            {
                return MountResult.Failed(MountErrors.Create(
                    MountErrorKind.VolumeRejectedMount,
                    $"The volume refused the mount ({rejected}).",
                    NtStatusMap.ToNtStatus(rejected)));
            }

            bool letterTaken = attempt.Letter is { } failedLetter && !DriveLetterScanner.Read(failedLetter).IsFree;
            return MountResult.Failed(MountErrors.FromMountStatus(status, attempt.FolderPath is not null, letterTaken, isNetwork, isPublic && attempt.Letter is not null));
        }

        attempt.DispatcherRunning = true;
        cancellationToken.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- sessions
        Report(progress, MountStage.MappingSessions);
        string? devicePath;
        IReadOnlyList<SessionMapping> sessions = [];
        if (attempt.Letter is { } mappedLetter)
        {
            devicePath = Win32.QueryDosDevice(Win32.DeviceName(mappedLetter));
            bool defined = devicePath is not null && DriveLetterScanner.IsVolumeGuidTarget(devicePath);
            sessions =
            [
                new SessionMapping
                {
                    Kind = isPublic ? LogonSessionKind.Global : LogonSessionKind.Current,
                    WindowsSessionId = isPublic ? null : _process.SessionId,
                    Succeeded = defined,
                    Win32Error = defined ? null : NativeMethods.ERROR_PATH_NOT_FOUND,
                },
            ];

            if (!defined)
            {
                await attempt.UndoAsync(this).ConfigureAwait(false);
                return MountResult.Failed(MountErrors.Create(MountErrorKind.SessionMappingFailed, $"The letter {mappedLetter}: was not defined in the current logon session.", win32: NativeMethods.ERROR_PATH_NOT_FOUND));
            }
        }
        else
        {
            devicePath = FolderMountPoint.ReadTarget(attempt.FolderPath!);
        }

        var mountPoint = new MountPointInfo
        {
            Kind = request.Kind,
            Letter = attempt.Letter,
            FolderPath = attempt.FolderPath,
            RootPath = rootPath,
            UncPrefix = isNetwork ? options.UncPrefix : null,
            DevicePath = devicePath,
            Sessions = sessions,
        };

        var mounted = new MountedVolume(
            this,
            volume,
            request,
            adapter,
            host,
            mountPoint,
            _shell,
            _journal,
            _time,
            _options.MountPointCheckInterval,
            _process.ProcessId,
            _loggerFactory.CreateLogger<MountedVolume>());
        mounted.SetRecreateFolder(attempt.RecreateFolderAttributes);
        attempt.Mounted = mounted;
        lock (_gate)
            _mounts[request.DriveId] = mounted;
        mounted.WriteJournal(_process.StartUtc);

        // ---------------------------------------------------------------- presentation
        var warnings = new List<MountError>();
        Report(progress, MountStage.RegisteringPresentation);
        if (_serviceMode)
        {
            // The service's own registry hive is read by no File Explorer; each user's engine presents the drive.
            Log.PresentationLeftToUsers(_logger, request.DriveId);
        }
        else
        {
            mounted.RegisterPresentation(warnings);
        }

        mounted.WriteJournal(_process.StartUtc);
        if (adapter.VolumeParameterProblem is { } parameterProblem && info.IsReadOnly)
            warnings.Add(MountErrors.Create(MountErrorKind.ShellPresentationFailed, "The read-only volume flag could not be set: " + parameterProblem));
        cancellationToken.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- announce
        mounted.SubscribeChanges();
        if (options.Shell.AnnounceMount)
        {
            Report(progress, MountStage.WaitingForVolume);
            await mounted.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
            Report(progress, MountStage.AnnouncingToShell);
            await mounted.AnnounceAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        mounted.Activate();
        attempt.Succeeded = true;
        Report(progress, MountStage.Completed);
        return new MountResult { Volume = mounted, Warnings = warnings };
    }

    /// <summary>
    /// The mount point the driver is given for a drive letter. A public local disk is defined through the Mount
    /// Manager (<c>\\.\X:</c>, global, needs administrator rights). A public network drive cannot go through the
    /// Mount Manager, which takes disk volumes only; the service defines it as a plain letter, which for a
    /// service account is a letter of the machine's global name space. A private letter belongs to the
    /// caller's logon session.
    /// </summary>
    /// <param name="letter">The letter.</param>
    /// <param name="isPublic">True for a drive of every session.</param>
    /// <param name="isNetwork">True for a network drive.</param>
    /// <param name="serviceMode">True when the mounter works for the service.</param>
    /// <returns>The mount point text.</returns>
    internal static string DriverMountPoint(char letter, bool isPublic, bool isNetwork, bool serviceMode) =>
        isPublic && !(isNetwork && serviceMode) ? @"\\.\" + Win32.DeviceName(letter) : Win32.DeviceName(letter);

    private int NotifyVolumeMounted(IVirtualVolume volume, VolumeMountInfo info, MountAttempt attempt, CancellationToken cancellationToken)
    {
        attempt.VolumeMounted = true;
        VfsResult result;
        try
        {
            ValueTask<VfsResult> pending = volume.OnMountedAsync(info, cancellationToken);
            result = pending.IsCompleted ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = new VfsResult(VfsException.GetStatus(ex));
        }

        if (result.IsSuccess)
            return 0;

        attempt.VolumeRejected = result.Status;
        int status = NtStatusMap.ToNtStatus(result.Status);
        return status < 0 ? status : NtStatusMap.ToNtStatus(VfsStatus.Unsuccessful);
    }

    private MountError? SelectMountPoint(MountRequest request, MountAttempt attempt)
    {
        IReadOnlyList<MountJournalEntry> stale = StaleEntries();
        if (request.Options.UncPrefix is { } prefix && request.Options.Appearance == MountAppearance.NetworkDrive)
        {
            string text = prefix.ToPrefixString();
            lock (_gate)
            {
                if (!_reservedPrefixes.Add(text))
                    return MountErrors.Create(MountErrorKind.UncPrefixInUse, "Another mounted volume uses the UNC name.");
            }

            attempt.Prefix = text;
        }

        if (request.Target.Kind == MountTargetKind.Folder)
        {
            string folder = FolderMountPoint.Normalize(request.Target.FolderPath!);
            lock (_gate)
            {
                if (!_reservedFolders.Add(folder))
                    return MountErrors.Create(MountErrorKind.MountPointInUse, "The folder is being used by another mount.");
            }

            attempt.FolderPath = folder;
            return FolderMountPoint.Check(folder);
        }

        char? letter = request.Target.Letter;
        if (letter is null)
        {
            lock (_gate)
            {
                letter = ChooseLetter(request.Target, stale);
                if (letter is null)
                    return MountErrors.Create(MountErrorKind.NoFreeDriveLetter, "No drive letter outside the exclusions is free.");
                _reservedLetters.Add(letter.Value);
            }
        }
        else
        {
            lock (_gate)
            {
                if (CheckLetter(letter.Value, stale) is { } letterError)
                    return letterError;
                _reservedLetters.Add(letter.Value);
            }
        }

        attempt.Letter = letter;

        // A leftover of this product on the letter is removed before the letter is taken.
        string device = Win32.DeviceName(letter.Value);
        if (Win32.QueryDosDevice(device) is { } target && FindStale(stale, letter.Value, target) is not null)
        {
            int error = Win32.RemoveDosDevice(device, target);
            if (error != 0)
                return MountErrors.Create(MountErrorKind.MountPointInUse, $"The stale letter {letter}: could not be removed.", win32: error);
            Log.StaleLetterRemoved(_logger, letter.Value);
        }

        return null;
    }

    private async Task<DriverStatus> WaitForDriverAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        long start = _time.GetTimestamp();
        DriverStatus status = ProbeDriver(fresh: false);
        while (status.State == DriverState.Unusable && _time.GetElapsedTime(start) < limit)
        {
            await Task.Delay(DriverRetryDelay, _time, cancellationToken).ConfigureAwait(false);
            status = ProbeDriver(fresh: true);
        }

        return status;
    }

    private async Task<int> RunMountExAsync(
        FileSystemHost host,
        string mountPoint,
        uint threadCount,
        byte[]? securityDescriptor,
        bool synchronized,
        uint debugFlags,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(host.MountEx(mountPoint, threadCount, securityDescriptor, synchronized, debugFlags));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Drivio mount",
        };
        thread.Start();

        try
        {
            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The driver call cannot be interrupted; wait a little more so that its outcome can be undone.
            try
            {
                int late = await completion.Task.WaitAsync(MountExGraceAfterTimeout, CancellationToken.None).ConfigureAwait(false);
                if (late >= 0)
                {
                    await RunOnThreadAsync(host.Unmount).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                Log.MountCallStuck(_logger);
            }

            throw;
        }
    }

    // ================================================================== helpers

    /// <summary>Removes a mount from the list once it is gone.</summary>
    /// <param name="mounted">The mount.</param>
    internal void Forget(MountedVolume mounted)
    {
        lock (_gate)
        {
            if (_mounts.TryGetValue(mounted.DriveId, out MountedVolume? current) && ReferenceEquals(current, mounted))
                _mounts.Remove(mounted.DriveId);
            if (mounted.MountPoint.Letter is { } letter)
                _reservedLetters.Remove(letter);
            if (mounted.MountPoint.FolderPath is { } folder)
                _reservedFolders.Remove(folder);
            if (mounted.MountPoint.UncPrefix is { } prefix)
                _reservedPrefixes.Remove(prefix.ToPrefixString());
        }
    }

    private void ReleaseReservations(MountAttempt attempt)
    {
        if (attempt.Letter is { } letter)
            _reservedLetters.Remove(letter);
        if (attempt.FolderPath is { } folder)
            _reservedFolders.Remove(folder);
        if (attempt.Prefix is { } prefix)
            _reservedPrefixes.Remove(prefix);
        if (attempt.Mounted is { } mounted && _mounts.TryGetValue(mounted.DriveId, out MountedVolume? current) && ReferenceEquals(current, mounted))
            _mounts.Remove(mounted.DriveId);
    }

    private static void RestoreFolder(MountAttempt attempt)
    {
        if (attempt.FolderPath is { } folder && attempt.RecreateFolderAttributes is { } attributes)
        {
            FolderMountPoint.Restore(folder, attributes);
            attempt.RecreateFolderAttributes = null;
        }
    }

    private async Task SafeUnmountedAsync(IVirtualVolume volume, UnmountReason reason)
    {
        try
        {
            await volume.OnUnmountedAsync(reason).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.VolumeUnmountCallbackFailed(_logger, ex);
        }
    }

    private static Task RunOnThreadAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Drivio unmount",
        };
        thread.Start();
        return completion.Task;
    }

    private static void Report(IProgress<MountProgress>? progress, MountStage stage, string? detail = null)
    {
        if (progress is null)
            return;
        try
        {
            progress.Report(new MountProgress(stage, detail));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.EventHandlerFailed(NullLogger.Instance, "progress", ex);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        MountedVolume[] mounts;
        lock (_gate)
            mounts = [.. _mounts.Values];

        foreach (MountedVolume mount in mounts)
            await mount.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The state of one mount call, for undoing it.</summary>
    private sealed class MountAttempt(IVirtualVolume volume)
    {
        public IVirtualVolume Volume { get; } = volume;

        public char? Letter { get; set; }

        public string? FolderPath { get; set; }

        public string? Prefix { get; set; }

        public FileAttributes? RecreateFolderAttributes { get; set; }

        public VolumeAdapter? Adapter { get; set; }

        public FileSystemHost? Host { get; set; }

        public bool VolumeMounted { get; set; }

        public VfsStatus? VolumeRejected { get; set; }

        public bool DispatcherRunning { get; set; }

        public MountedVolume? Mounted { get; set; }

        public bool Succeeded { get; set; }

        private int _undone;

        public async Task UndoAsync(WinFspVolumeMounter mounter)
        {
            if (Succeeded || Interlocked.Exchange(ref _undone, 1) != 0)
                return;

            if (Mounted is { } mounted)
            {
                await mounted.AbandonAsync(VolumeMounted).ConfigureAwait(false);
                mounted.Adapter.ReleaseResources();
                VolumeMounted = false;
                RecreateFolderAttributes = null;
                return;
            }

            if (DispatcherRunning && Host is { } host)
            {
                if (Adapter is { } adapter)
                    await adapter.QuiesceAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await RunOnThreadAsync(host.Unmount).ConfigureAwait(false);
                if (Adapter is { } released)
                {
                    await released.DisposeRemainingDescriptorsAsync().ConfigureAwait(false);
                    released.ReleaseResources();
                }
            }

            if (VolumeMounted)
                await mounter.SafeUnmountedAsync(Volume, UnmountReason.MountFailed).ConfigureAwait(false);
            VolumeMounted = false;
            RestoreFolder(this);
        }
    }
}

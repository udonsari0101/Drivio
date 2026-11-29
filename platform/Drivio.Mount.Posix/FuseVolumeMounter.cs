using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Drivio.Core.FileSystem;

namespace Drivio.Platform.Posix;

/// <summary>Private folder mounts backed by libfuse on Linux and macFUSE on macOS.</summary>
public sealed class FuseVolumeMounter : IVolumeMounter
{
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly ConcurrentDictionary<string, FuseMount> _mounts = new(StringComparer.Ordinal);
    private bool _disposed;

    public IReadOnlyList<IMountedVolume> MountedVolumes => [.. _mounts.Values];

    public ValueTask<MounterCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DriverStatus driver = Probe();
        return ValueTask.FromResult(new MounterCapabilities
        {
            Driver = driver,
            Kinds = [.. MountKind.All.Select(kind => new MountKindSupport(kind, Supported(kind)
                ? driver.IsReady ? MountAvailability.Available : MountAvailability.DriverUnavailable
                : MountAvailability.Unsupported))],
        });
    }

    public ValueTask<IReadOnlyList<DriveLetterInfo>> GetDriveLettersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<DriveLetterInfo>>([]);
    }

    public ValueTask<MountError?> PreflightAsync(MountRequest request, VolumeFacts? facts, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (!Supported(request.Kind) || request.Options.UncPrefix is not null || request.Options.LanShare is not null ||
            request.Options.LocalDiskVariant != LocalDiskVariant.Standard || request.Options.FileSecurityDescriptorSddl is not null ||
            request.Options.MountPointSecurityDescriptorSddl is not null)
            return ValueTask.FromResult<MountError?>(Error(MountErrorKind.NotSupported, "The FUSE backend supports private folder mounts."));

        if (request.DriveId == Guid.Empty || !ValidTimeout(request.Options.Timeouts.Mount)
            || !ValidTimeout(request.Options.Timeouts.Unmount) || !ValidTimeout(request.Options.Timeouts.SynchronousOperation))
            return ValueTask.FromResult<MountError?>(Error(MountErrorKind.InvalidOptions, "Invalid drive identifier or timeout."));

        DriverStatus driver = Probe();
        if (!driver.IsReady)
            return ValueTask.FromResult<MountError?>(Error(MountErrorKind.DriverNotInstalled, driver.Detail ?? "FUSE is unavailable."));

        MountError? result;
        try
        {
            string folder = Folder(request.Target);
            DirectoryInfo directory = new(folder);
            if (_mounts.ContainsKey(folder))
                result = Error(MountErrorKind.MountPointInUse, "This directory already hosts a mount.");
            else if (!directory.Exists)
                result = Error(MountErrorKind.FolderNotFound, "Create an empty mount directory before connecting.");
            else if (directory.Parent is null || !PlainDirectory(directory))
                result = Error(MountErrorKind.FolderLocationUnsupported, "Choose a mount directory with no symbolic links in its path.");
            else if (directory.EnumerateFileSystemInfos().Any())
                result = Error(MountErrorKind.FolderNotEmpty, "The mount directory is not empty.");
            else
                result = null;
        }
        catch (ArgumentException)
        {
            result = Error(MountErrorKind.InvalidMountPoint, "Choose an absolute mount directory.");
        }
        catch (UnauthorizedAccessException)
        {
            result = Error(MountErrorKind.AccessDenied, "The mount directory cannot be accessed.");
        }
        catch (IOException)
        {
            result = Error(MountErrorKind.FolderLocationUnsupported, "The mount directory is unavailable.");
        }
        return ValueTask.FromResult(result);
    }

    public async ValueTask<MountResult> MountAsync(IVirtualVolume volume, MountRequest request,
        IProgress<MountProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(request);
        bool ownsStart = false;
        FuseMount? mount = null;
        try
        {
            await _start.WaitAsync(cancellationToken).ConfigureAwait(false);
            ownsStart = true;
            ObjectDisposedException.ThrowIf(_disposed, this);
            progress?.Report(new MountProgress(MountStage.Validating));
            if (await PreflightAsync(request, volume.Facts, cancellationToken).ConfigureAwait(false) is { } invalid)
                return MountResult.Failed(invalid);
            string folder = Folder(request.Target);
            mount = new FuseMount(volume, request, folder, value => _mounts.TryRemove(new KeyValuePair<string, FuseMount>(folder, value)));
            progress?.Report(new MountProgress(MountStage.Mounting));
            MountError? failure = await mount.StartAsync(cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                await mount.AbortStartupAsync().ConfigureAwait(false);
                return MountResult.Failed(failure);
            }

            // Register before observing dismounts, so a drop during startup cannot leave a stale entry.
            if (!_mounts.TryAdd(folder, mount))
            {
                await mount.AbortStartupAsync().ConfigureAwait(false);
                return MountResult.Failed(Error(MountErrorKind.MountPointInUse, "This directory already hosts a mount."));
            }
            mount.Observe();
            progress?.Report(new MountProgress(MountStage.Completed));
            return new MountResult { Volume = mount };
        }
        catch (OperationCanceledException)
        {
            if (mount is not null)
                await mount.AbortStartupAsync().ConfigureAwait(false);
            return MountResult.Failed(Error(MountErrorKind.Cancelled, "The mount was cancelled."));
        }
        catch (TimeoutException)
        {
            if (mount is not null)
                await mount.AbortStartupAsync().ConfigureAwait(false);
            return MountResult.Failed(Error(MountErrorKind.Timeout, "FUSE did not initialize the mount in time."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
        {
            if (mount is not null)
                await mount.AbortStartupAsync().ConfigureAwait(false);
            return MountResult.Failed(Error(MountErrorKind.DriverFailure, $"FUSE mount failed ({ex.GetType().Name})."));
        }
        finally
        {
            if (ownsStart)
                _start.Release();
        }
    }

    public ValueTask<StaleMountCleanupResult> CleanupStaleMountsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new StaleMountCleanupResult());
    }

    public async ValueTask DisposeAsync()
    {
        await _start.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (FuseMount mount in _mounts.Values)
                await mount.DisposeAsync().ConfigureAwait(false);
        }
        finally { _start.Release(); }
    }

    private static bool Supported(MountKind kind) =>
        kind.Target == MountTargetKind.Folder && kind.Scope == MountScope.Private;

    private static bool ValidTimeout(TimeSpan time) => time > TimeSpan.Zero && time < TimeSpan.FromDays(1);

    private static string Folder(MountTarget target)
    {
        if (target.FolderPath is not { Length: > 0 } path || !Path.IsPathFullyQualified(path) || path.Contains('\0'))
            throw new ArgumentException("The mount path must be absolute.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool PlainDirectory(DirectoryInfo directory)
    {
        for (DirectoryInfo? component = directory; component is not null; component = component.Parent)
        {
            if (component.LinkTarget is not null)
                return false;
        }
        return true;
    }

    private static DriverStatus Probe()
    {
        var minimum = OperatingSystem.IsMacOS() ? new Version(2, 6) : new Version(3, 2);
        DriverStatus Missing(string detail) => new() { State = DriverState.NotInstalled, MinimumVersion = minimum, Detail = detail };
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return Missing("This backend requires Linux or macOS.");
        if (OperatingSystem.IsLinux() && (!File.Exists("/dev/fuse") || FuseMount.UnmountHelper is null))
            return Missing("The Linux FUSE device or the fusermount3 helper is unavailable.");
        try
        {
            if (FuseNative.GetAbi() != FuseNative.Abi)
                return new DriverStatus { State = DriverState.Unusable, MinimumVersion = minimum, Detail = "The FUSE shim ABI does not match." };
            int version = FuseNative.GetVersion();
            return new DriverStatus
            {
                State = DriverState.Ready,
                MinimumVersion = minimum,
                InstalledVersion = version >= 100 ? new Version(version / 100, version % 100) : new Version(version / 10, version % 10),
            };
        }
        catch (DllNotFoundException)
        {
            return Missing("The Drivio FUSE shim or its system FUSE library could not be loaded.");
        }
        catch (Exception ex) when (ex is BadImageFormatException or EntryPointNotFoundException)
        {
            return new DriverStatus { State = DriverState.Unusable, MinimumVersion = minimum, Detail = "The FUSE library is incompatible." };
        }
    }

    internal static MountError Error(MountErrorKind kind, string message) => new() { Kind = kind, Message = message };
}

internal sealed class FuseMount : IMountedVolume
{
    internal static string? UnmountHelper { get; } =
        new[] { "/run/wrappers/bin/fusermount3", "/usr/bin/fusermount3", "/bin/fusermount3" }.FirstOrDefault(File.Exists);

    private readonly object _nativeGate = new();
    private readonly SemaphoreSlim _detach = new(1, 1);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FuseVolumeBridge _bridge;
    private readonly Action<FuseMount> _remove;
    private GCHandle _context;
    private nint _native;
    private Task<int>? _loop;
    private int _state = (int)MountState.Mounting;
    private int _requested;
    private int _finishing;
    private bool _notified;
    private UnmountReason _reason;

    internal FuseMount(IVirtualVolume volume, MountRequest request, string folder, Action<FuseMount> remove)
    {
        Volume = volume;
        DriveId = request.DriveId;
        Options = request.Options;
        MountPoint = new MountPointInfo { Kind = request.Kind, RootPath = folder, FolderPath = folder };
        _bridge = new FuseVolumeBridge(volume, Options);
        _remove = remove;
    }

    public Guid DriveId { get; }
    public IVirtualVolume Volume { get; }
    public MountState State => (MountState)Volatile.Read(ref _state);
    public MountPointInfo MountPoint { get; }
    public MountOptions Options { get; }
    public DateTimeOffset MountedAt { get; private set; }
    public event EventHandler<MountStateChangedEventArgs>? StateChanged;
    public event EventHandler<DismountedEventArgs>? Dismounted;
    // UNIX mount names are implemented by the shell and do not emit a portable label-change event.
    public event EventHandler<DisplayLabelChangedEventArgs>? DisplayLabelChanged { add { } remove { } }

    internal async Task<MountError?> StartAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Options.Timeouts.Mount);
        CancellationToken token = deadline.Token;
        _context = GCHandle.Alloc(_bridge);
        _native = _bridge.Open(MountPoint.RootPath, GCHandle.ToIntPtr(_context), out int nativeError);
        if (_native == 0)
            return FuseVolumeMounter.Error(nativeError is 1 or 13 ? MountErrorKind.AccessDenied : MountErrorKind.DriverFailure,
                $"FUSE could not attach the directory (errno {nativeError}).");
        try
        {
            token.ThrowIfCancellationRequested();
            _notified = true;
            VfsResult acknowledged = await Volume.OnMountedAsync(new VolumeMountInfo
            {
                DriveId = DriveId,
                RootPath = MountPoint.RootPath,
                IsReadOnly = Options.IsEffectivelyReadOnly(Volume.Facts),
            }, token).ConfigureAwait(false);
            if (!acknowledged.IsSuccess)
                return FuseVolumeMounter.Error(MountErrorKind.VolumeRejectedMount, $"Volume initialization failed ({acknowledged.Status}).");

            nint native = _native;
            _loop = Task.Factory.StartNew(() => FuseNative.Run(native), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await Task.WhenAny(_bridge.Ready, _loop).WaitAsync(token).ConfigureAwait(false);
            if (_loop.IsCompleted)
                return FuseVolumeMounter.Error(MountErrorKind.DriverFailure, "FUSE stopped during initialization.");
            token.ThrowIfCancellationRequested();
            MountedAt = DateTimeOffset.UtcNow;
            Volatile.Write(ref _state, (int)MountState.Mounted);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("FUSE initialization timed out.");
        }
    }

    internal void Observe() => _ = ObserveAsync();

    internal async Task AbortStartupAsync()
    {
        _reason = UnmountReason.MountFailed;
        Volatile.Write(ref _requested, 1);
        if (_loop is not null)
            Force();
        await ObserveAsync().ConfigureAwait(false);
    }

    private async Task ObserveAsync()
    {
        bool failed = false;
        if (_loop is not null)
        {
            try { failed = await _loop.ConfigureAwait(false) != 0; }
            catch { failed = true; }
        }
        if (Interlocked.Exchange(ref _finishing, 1) != 0)
        {
            await _closed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            bool requested = Volatile.Read(ref _requested) != 0;
            UnmountReason reason = requested ? _reason : failed ? UnmountReason.DriverStopped : UnmountReason.MountPointRemoved;
            lock (_nativeGate)
            {
                if (_native != 0)
                {
                    FuseNative.Destroy(_native);
                    _native = 0;
                }
                if (_context.IsAllocated)
                    _context.Free();
            }
            try { await _bridge.CloseOutstandingAsync().ConfigureAwait(false); }
            finally
            {
                try
                {
                    if (_notified)
                        await Volume.OnUnmountedAsync(reason).ConfigureAwait(false);
                }
                finally
                {
                    _remove(this);
                    SetState(requested ? MountState.Unmounted : MountState.Dismounted);
                    if (!requested)
                        Raise(Dismounted, new DismountedEventArgs(reason, null));
                }
            }
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    public MountStatistics GetStatistics() => _bridge.Statistics;

    public async ValueTask<UnmountResult> UnmountAsync(UnmountOptions? options, CancellationToken cancellationToken)
    {
        options ??= UnmountOptions.Default;
        bool ownsGate = false;
        try
        {
            await _detach.WaitAsync(cancellationToken).ConfigureAwait(false);
            ownsGate = true;
            if (State is MountState.Unmounted or MountState.Dismounted)
                return new UnmountResult { Outcome = UnmountOutcome.AlreadyUnmounted };
            if (State == MountState.Unmounting)
            {
                if (options.Force)
                    Force();
                await _closed.Task.WaitAsync(Options.Timeouts.Unmount, cancellationToken).ConfigureAwait(false);
                return new UnmountResult { Outcome = UnmountOutcome.AlreadyUnmounted };
            }
            if (options.FlushTimeout is { } timeout)
            {
                using CancellationTokenSource flush = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                flush.CancelAfter(timeout);
                VfsResult result = await Volume.FlushAsync(flush.Token).ConfigureAwait(false);
                if (!result.IsSuccess && !options.Force)
                    return Failed(MountErrorKind.DriverFailure, $"Volume flush failed ({result.Status}).");
            }
            cancellationToken.ThrowIfCancellationRequested();
            VolumeUsage usage = Volume.GetUsage();
            if (!options.Force && usage.OpenHandles != 0)
                return new UnmountResult { Outcome = UnmountOutcome.RefusedInUse, Usage = usage };

            _reason = options.Reason;
            Volatile.Write(ref _requested, 1);
            SetState(MountState.Unmounting);
            bool detached;
            try
            {
                detached = await RequestDetachAsync(options.Force).ConfigureAwait(false);
            }
            catch
            {
                RestoreMountedState();
                throw;
            }
            if (!detached && _loop?.IsCompleted == false)
            {
                RestoreMountedState();
                return Failed(MountErrorKind.DriverFailure, "FUSE refused to detach the mount directory.");
            }
            await _closed.Task.WaitAsync(Options.Timeouts.Unmount).ConfigureAwait(false);
            return new UnmountResult { Outcome = UnmountOutcome.Unmounted };
        }
        catch (TimeoutException)
        {
            return Failed(MountErrorKind.Timeout, "FUSE did not release the mount in time.");
        }
        catch (OperationCanceledException)
        {
            return Failed(MountErrorKind.Cancelled, "The unmount was cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failed(MountErrorKind.DriverFailure, $"FUSE detach failed ({ex.GetType().Name}).");
        }
        finally
        {
            if (ownsGate)
                _detach.Release();
        }
    }

    private void RestoreMountedState()
    {
        Volatile.Write(ref _requested, 0);
        if (_loop?.IsCompleted == false)
            SetState(MountState.Mounted);
    }

    private async Task<bool> RequestDetachAsync(bool force)
    {
        if (OperatingSystem.IsMacOS())
        {
            lock (_nativeGate)
                return _native == 0 || FuseNative.DarwinDetach(_native, force ? 1 : 0) == 0;
        }
        if (force)
        {
            Force();
            return true;
        }
        if (UnmountHelper is not { } helper)
            return false;
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            ArgumentList = { "-u", "--", MountPoint.RootPath },
        };
        using Process? child = Process.Start(start);
        if (child is null)
            return false;
        Task<string> stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(Options.Timeouts.Unmount).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            try { child.Kill(); }
            catch (InvalidOperationException) { /* The helper exited while the timer was firing. */ }
            await child.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        await stderr.ConfigureAwait(false);
        return child.ExitCode == 0;
    }

    private void Force()
    {
        lock (_nativeGate)
            if (_native != 0)
                FuseNative.ForceDetach(_native);
    }

    private void SetState(MountState current)
    {
        var previous = (MountState)Interlocked.Exchange(ref _state, (int)current);
        if (previous != current)
            Raise(StateChanged, new MountStateChangedEventArgs(previous, current));
    }

    private void Raise<T>(EventHandler<T>? handler, T args) where T : EventArgs
    {
        try { handler?.Invoke(this, args); }
        catch { /* State changes are independent of observers. */ }
    }

    private static UnmountResult Failed(MountErrorKind kind, string message) =>
        new() { Outcome = UnmountOutcome.Failed, Error = FuseVolumeMounter.Error(kind, message) };

    public ValueTask<IReadOnlyList<SessionMapping>> RefreshSessionMappingsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<SessionMapping>>([]);
    }

    public ValueTask RefreshShellAsync(string? path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() =>
        _ = await UnmountAsync(new UnmountOptions { Force = true }, CancellationToken.None).ConfigureAwait(false);
}

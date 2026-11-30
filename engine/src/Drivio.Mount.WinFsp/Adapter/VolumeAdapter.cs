using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Fsp;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using FspFileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace Drivio.Mount.WinFsp.Adapter;

/// <summary>
/// The driver's callbacks, translated to the file-system seam (<see cref="IVirtualVolume"/> /
/// <see cref="IVirtualFile"/>). One instance per mount.
/// </summary>
/// <remarks>
/// <para><b>Threading.</b> The driver calls in on its dispatcher threads, several at once. Every request
/// that completes synchronously in the volume is answered inside the callback. Reads, writes and listings
/// that have to wait are answered later from the thread that completes the volume's task when
/// <see cref="AdapterOptions.DeferredCompletion"/> allows it; everything else is waited for on the dispatcher
/// thread within <see cref="MountTimeouts.SynchronousOperation"/> (cleanup and close without a limit).</para>
/// <para><b>Status mapping.</b> Every outcome goes through <see cref="NtStatusMap"/>; exceptions that escape
/// the volume are translated with <see cref="VfsException.GetStatus"/> and counted as defects.</para>
/// <para><b>Create options.</b> Passed to the volume as Windows sends them, without
/// <see cref="CreateOptions.OpenNoRecall"/>: Windows sets that bit for every program that asks for a
/// security quality of service, so it does not mean "do not download" (see
/// <see cref="FileInfoConverter.ToCreateOptions"/>).</para>
/// <para><b>Share access</b> is enforced by the driver in the kernel; the volume is never asked.</para>
/// </remarks>
internal sealed class VolumeAdapter : FileSystemBase
{
    private const uint ReadOnlyVolumeFlag = 0x200;
    private const int MinimumDirectoryEntryBytes = 104;
    private static readonly FieldInfo? VolumeParamsField =
        typeof(FileSystemHost).GetField("_VolumeParams", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly IVirtualVolume _volume;
    private readonly MountOptions _options;
    private readonly MountOptions _optionsWithoutLabel;
    private readonly VolumeFacts _facts;
    private readonly byte[] _securityDescriptor;
    private readonly ILogger _logger;
    private readonly bool _readOnly;
    private readonly int _allocationUnit;
    private readonly TimeSpan _synchronousLimit;
    private readonly DeferredCompletion _deferred;
    private readonly bool _bufferedDirectories;
    private readonly ConcurrentDictionary<long, OpenDescriptor> _descriptors = new();
    private readonly ConcurrentDictionary<long, Task> _deferredTasks = new();
    private readonly ConcurrentDictionary<int, byte> _dispatcherThreads = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ReaderWriterLockSlim _responseGate = new(LockRecursionPolicy.NoRecursion);

    private FileSystemHost? _host;
    private bool _responsesClosed;
    private volatile bool _useVolumeLabel;
    private long _deferredIds;
    private int _requestsInFlight;
    private int _peakRequestsInFlight;
    private int _deferredRequests;
    private long _totalRequests;
    private long _timedOutRequests;
    private long _translatedExceptions;
    private int _refusedSecurityChanges;

    /// <summary>Creates the adapter of one mount.</summary>
    /// <param name="volume">The volume to serve.</param>
    /// <param name="options">The mount's options.</param>
    /// <param name="facts">The volume's facts, read once at mount.</param>
    /// <param name="securityDescriptor">The self-relative security descriptor served for every item.</param>
    /// <param name="logger">The logger.</param>
    public VolumeAdapter(IVirtualVolume volume, MountOptions options, VolumeFacts facts, byte[] securityDescriptor, ILogger logger)
    {
        _volume = volume;
        _options = options;
        _optionsWithoutLabel = options with { VolumeLabel = null };
        _facts = facts;
        _securityDescriptor = securityDescriptor;
        _logger = logger;
        _readOnly = options.IsEffectivelyReadOnly(facts);
        _allocationUnit = Math.Max(1, facts.AllocationUnitSize);
        _synchronousLimit = options.Timeouts.SynchronousOperation;
        _deferred = options.Adapter.DeferredCompletion & DeferredCompletion.All;
        _bufferedDirectories = options.Adapter.DirectoryReadMode == DirectoryReadMode.Buffered;
    }

    /// <summary>Called inside the driver's "mounted" step, before the dispatcher starts; returns an NTSTATUS.</summary>
    public Func<int>? MountedHandler { get; set; }

    /// <summary>Called when the dispatcher stopped; the argument is false when the driver stopped it on its own.</summary>
    public Action<bool>? DispatcherStoppedHandler { get; set; }

    /// <summary>True when the read-only volume flag could be set on the driver's volume parameters.</summary>
    public bool ReadOnlyFlagApplied { get; private set; }

    /// <summary>Why an advanced volume parameter could not be applied, when it could not; otherwise <see langword="null"/>.</summary>
    public string? VolumeParameterProblem { get; private set; }

    /// <summary>The host, once the driver initialised the adapter.</summary>
    public FileSystemHost? Host => _host;

    /// <summary>Cancelled when the mount goes away; every volume call carries it.</summary>
    public CancellationToken Lifetime => _lifetime.Token;

    /// <summary>The descriptors currently open.</summary>
    public int OpenDescriptorCount => _descriptors.Count;

    /// <summary>
    /// The open descriptors split by who still holds them: <c>ProgramHandles</c> are opens a program has not
    /// closed yet (no cleanup arrived); <c>AwaitingClose</c> were closed by their program (cleanup ran) and
    /// are only still referenced by Windows itself, typically by the system cache, until the driver sends
    /// their close a moment later.
    /// </summary>
    /// <returns>Both counts; a snapshot.</returns>
    public (int ProgramHandles, int AwaitingClose) CountDescriptors()
    {
        (int programs, int awaitingClose, _) = InspectDescriptors(describe: false);
        return (programs, awaitingClose);
    }

    /// <summary>The open descriptors with their path, opener and cleanup state (diagnostics, tests).</summary>
    /// <returns>A snapshot.</returns>
    public IReadOnlyList<(string Path, int ProcessId, bool CleanedUp)> DescribeDescriptors() => InspectDescriptors(describe: true).Descriptions!;

    private (int Programs, int AwaitingClose, List<(string Path, int ProcessId, bool CleanedUp)>? Descriptions) InspectDescriptors(bool describe)
    {
        List<(string Path, int ProcessId, bool CleanedUp)>? descriptions = describe ? [] : null;
        int programs = 0;
        int awaitingClose = 0;
        foreach (OpenDescriptor descriptor in _descriptors.Values)
        {
            if (descriptor.IsClosed)
                continue;
            if (descriptor.IsCleanedUp)
                awaitingClose++;
            else
                programs++;
            descriptions?.Add((descriptor.File.Path, descriptor.ProcessId, descriptor.IsCleanedUp));
        }

        return (programs, awaitingClose, descriptions);
    }

    /// <summary>Distinct dispatcher threads that called the adapter (diagnostics).</summary>
    public int DispatcherThreadCount => _dispatcherThreads.Count;

    /// <summary>Requests to change a security descriptor that were refused (diagnostics).</summary>
    public int RefusedSecurityChanges => Volatile.Read(ref _refusedSecurityChanges);

    /// <summary>The highest number of requests served at the same time (diagnostics).</summary>
    public int PeakRequestsInFlight => Volatile.Read(ref _peakRequestsInFlight);

    /// <summary>Returns the counters.</summary>
    /// <returns>A snapshot.</returns>
    public MountStatistics GetStatistics() => new()
    {
        OpenDescriptors = _descriptors.Count,
        RequestsInFlight = Math.Max(0, Volatile.Read(ref _requestsInFlight)),
        DeferredRequests = Math.Max(0, Volatile.Read(ref _deferredRequests)),
        TotalRequests = Interlocked.Read(ref _totalRequests),
        TimedOutRequests = Interlocked.Read(ref _timedOutRequests),
        TranslatedExceptions = Interlocked.Read(ref _translatedExceptions),
    };

    // ================================================================== life cycle

    /// <inheritdoc/>
    public override int Init(object host)
    {
        var fileSystemHost = (FileSystemHost)host;
        _host = fileSystemHost;

        fileSystemHost.SectorSize = (ushort)Math.Clamp(_facts.SectorSize, 512, 4096);
        fileSystemHost.SectorsPerAllocationUnit = (ushort)Math.Clamp(_facts.SectorsPerAllocationUnit, 1, 128);
        fileSystemHost.MaxComponentLength = (ushort)Math.Clamp(_facts.MaxComponentLength, 1, EngineLimits.MaxComponentLength);
        fileSystemHost.VolumeCreationTime = FileInfoConverter.ToFileTime(_facts.CreationTime);
        fileSystemHost.VolumeSerialNumber = _facts.SerialNumber == 0 ? 1 : _facts.SerialNumber;

        KernelCacheOptions cache = _options.KernelCache;
        fileSystemHost.FileInfoTimeout = FileInfoConverter.ToDriverMilliseconds(cache.FileInfoTimeout);
        if (cache.DirectoryInfoTimeout is { } directoryTimeout)
            fileSystemHost.DirInfoTimeout = FileInfoConverter.ToDriverMilliseconds(directoryTimeout);
        // Capacity reads use memory snapshots. Let the shell's change notification see new values immediately.
        fileSystemHost.VolumeInfoTimeout = FileInfoConverter.ToDriverMilliseconds(cache.VolumeInfoTimeout ?? TimeSpan.Zero);
        if (cache.SecurityTimeout is { } securityTimeout)
            fileSystemHost.SecurityTimeout = FileInfoConverter.ToDriverMilliseconds(securityTimeout);
        fileSystemHost.FlushAndPurgeOnCleanup = cache.FlushAndPurgeOnCleanup;
        fileSystemHost.PostCleanupWhenModifiedOnly = cache.CleanupOnlyWhenModified;

        fileSystemHost.CaseSensitiveSearch = _facts.CaseSensitiveSearch;
        fileSystemHost.CasePreservedNames = _facts.CasePreservedNames;
        fileSystemHost.UnicodeOnDisk = _facts.UnicodeNames;
        fileSystemHost.PersistentAcls = false;
        fileSystemHost.ReparsePoints = false;
        fileSystemHost.ReparsePointsAccessCheck = false;
        fileSystemHost.NamedStreams = false;
        fileSystemHost.ExtendedAttributes = false;
        fileSystemHost.DeviceControl = false;
        fileSystemHost.WslFeatures = false;

        AdapterOptions adapter = _options.Adapter;
        fileSystemHost.PassQueryDirectoryPattern = adapter.PassDirectoryPattern;
        fileSystemHost.PassQueryDirectoryFileName = adapter.PassSingleNameQueries;
        fileSystemHost.AllowOpenInKernelMode = adapter.AllowKernelModeOpens;
        fileSystemHost.SupportsPosixUnlinkRename = adapter.PosixDeleteAndRename;
        fileSystemHost.RejectIrpPriorToTransact0 = adapter.RejectRequestsBeforeReady;
        fileSystemHost.PostDispositionWhenNecessaryOnly = false;

        fileSystemHost.FileSystemName = _options.GetEffectiveFileSystemName(_facts);
        if (_options.Appearance == MountAppearance.NetworkDrive && _options.UncPrefix is { } prefix)
            fileSystemHost.Prefix = prefix.ToPrefixString();

        ApplyAdvancedVolumeParameters(fileSystemHost);
        return STATUS_SUCCESS;
    }

    /// <inheritdoc/>
    public override int Mounted(object host) => MountedHandler?.Invoke() ?? STATUS_SUCCESS;

    /// <inheritdoc/>
    public override void Unmounted(object host) => Log.DriverUnmounted(_logger);

    /// <inheritdoc/>
    public override void DispatcherStopped(bool normally)
    {
        // The base implementation only matters to processes built on the driver's service wrapper.
        Log.DispatcherStopped(_logger, normally);
        DispatcherStoppedHandler?.Invoke(normally);
    }

    /// <inheritdoc/>
    public override int ExceptionHandler(Exception ex) => NtStatusMap.ToNtStatus(TranslateException(ex, "callback"));

    /// <summary>
    /// Stops every outstanding volume call and waits (at most <paramref name="timeout"/>) until the answers of
    /// deferred requests were sent. After the call no answer reaches the driver any more.
    /// </summary>
    /// <param name="timeout">How long to wait for deferred requests.</param>
    /// <returns>True when every deferred request finished in time.</returns>
    public async Task<bool> QuiesceAsync(TimeSpan timeout)
    {
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            Log.CancellationCallbackFailed(_logger, ex);
        }

        bool drained = true;
        Task[] pending = [.. _deferredTasks.Values];
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                drained = false;
                Log.DeferredRequestsDidNotFinish(_logger, pending.Length);
            }
        }

        CloseResponses();
        return drained;
    }

    /// <summary>Prevents further answers to the driver; called before the driver's file system is deleted.</summary>
    public void CloseResponses()
    {
        _responseGate.EnterWriteLock();
        try
        {
            _responsesClosed = true;
        }
        finally
        {
            _responseGate.ExitWriteLock();
        }
    }

    /// <summary>Disposes the volume handles the driver never closed (forced unmount, lost driver).</summary>
    /// <returns>A task that completes when every handle was disposed.</returns>
    public async Task DisposeRemainingDescriptorsAsync()
    {
        foreach (OpenDescriptor descriptor in _descriptors.Values)
        {
            if (!descriptor.MarkClosed())
                continue;

            _descriptors.TryRemove(descriptor.Number, out _);
            try
            {
                await descriptor.File.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _translatedExceptions);
                Log.HandleDisposeFailed(_logger, ex);
            }
        }
    }

    /// <summary>
    /// Sends one batch of change notifications to the driver, if the driver is still there.
    /// </summary>
    /// <param name="changes">The driver records.</param>
    /// <param name="timeout">How long the driver may wait for its rename lock.</param>
    /// <returns>The NTSTATUS of the attempt; <c>STATUS_CANT_WAIT</c> when the lock was busy.</returns>
    public int Notify(Fsp.Interop.NotifyInfo[] changes, uint timeout)
    {
        int notReady = NtStatusMap.ToNtStatus(VfsStatus.DeviceNotReady);
        if (!_responseGate.TryEnterReadLock(0))
            return notReady;

        try
        {
            if (_responsesClosed || _host is not { } host)
                return notReady;

            int begin = host.NotifyBegin(timeout);
            if (begin < 0)
                return begin;

            try
            {
                return host.Notify(changes);
            }
            finally
            {
                host.NotifyEnd();
            }
        }
        finally
        {
            _responseGate.ExitReadLock();
        }
    }

    /// <summary>Releases the adapter's own resources. The volume is not touched.</summary>
    public void ReleaseResources()
    {
        CloseResponses();
        _lifetime.Dispose();
    }

    // ================================================================== volume

    /// <inheritdoc/>
    public override int GetVolumeInfo(out FspVolumeInfo volumeInfo)
    {
        BeginRequest();
        try
        {
            volumeInfo = DescribeVolume();
            return STATUS_SUCCESS;
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int SetVolumeLabel(string volumeLabel, out FspVolumeInfo volumeInfo)
    {
        BeginRequest();
        try
        {
            if (_readOnly)
            {
                volumeInfo = DescribeVolume();
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);
            }

            string label = volumeLabel ?? string.Empty;
            VfsResult<VolumeFacts> result = WaitLimited(token => _volume.SetLabelAsync(label, token), "set-label");
            if (result.IsSuccess)
            {
                _useVolumeLabel = true;
                Log.VolumeLabelChanged(_logger);
            }

            volumeInfo = DescribeVolume();
            return NtStatusMap.ToNtStatus(result.Status);
        }
        finally
        {
            EndRequest();
        }
    }

    private FspVolumeInfo DescribeVolume()
    {
        VolumeFacts facts = _volume.Facts ?? _facts;
        ReportedVolumeSpace space = _volume.GetReportedSpace(_options.CapacityOverrideBytes, _allocationUnit);
        FspVolumeInfo info = default;
        info.TotalSize = (ulong)space.TotalBytes;
        info.FreeSize = (ulong)space.FreeBytes;
        info.SetVolumeLabel((_useVolumeLabel ? _optionsWithoutLabel : _options).GetEffectiveLabel(facts));
        return info;
    }

    /// <summary>The label currently reported to Windows.</summary>
    public string CurrentLabel => (_useVolumeLabel ? _optionsWithoutLabel : _options).GetEffectiveLabel(_volume.Facts ?? _facts);

    // ================================================================== lookup, create, open

    /// <inheritdoc/>
    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        BeginRequest();
        try
        {
            fileAttributes = 0;
            if (InvalidPath(fileName) is { } invalid)
                return invalid;

            var caller = OperationContext.FromProcess(SafeProcessId());
            VfsResult<DirectoryEntry> result = WaitLimited(token => _volume.LookupAsync(fileName, caller, token), "lookup");
            if (!result.IsSuccess)
                return NtStatusMap.ToNtStatus(result.Status);

            fileAttributes = (uint)result.Value.Info.EffectiveAttributes;
            if (securityDescriptor is not null && _options.Adapter.AnswerSecurityQueries)
                securityDescriptor = _securityDescriptor;
            return STATUS_SUCCESS;
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int Create(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        uint fileAttributes,
        byte[] securityDescriptor,
        ulong allocationSize,
        out object? fileNode,
        out object? fileDesc,
        out FspFileInfo fileInfo,
        out string? normalizedName)
    {
        BeginRequest();
        try
        {
            fileNode = null;
            fileDesc = null;
            fileInfo = default;
            normalizedName = null;

            if (InvalidPath(fileName) is { } invalid)
                return invalid;
            if (_readOnly)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            int processId = SafeProcessId();
            var request = new OpenRequest
            {
                Disposition = CreateDisposition.Create,
                GrantedAccess = (FileAccessRights)grantedAccess,
                Options = FileInfoConverter.ToCreateOptions(createOptions),
                Attributes = (NodeAttributes)fileAttributes & ~NodeAttributes.Directory,
                AllocationSize = allocationSize > long.MaxValue ? long.MaxValue : (long)allocationSize,
                Caller = OperationContext.FromProcess(processId),
            };

            return CompleteOpen(fileName, request, processId, out fileNode, out fileDesc, out fileInfo, out normalizedName);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int Open(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        out object? fileNode,
        out object? fileDesc,
        out FspFileInfo fileInfo,
        out string? normalizedName)
    {
        BeginRequest();
        try
        {
            fileNode = null;
            fileDesc = null;
            fileInfo = default;
            normalizedName = null;

            if (InvalidPath(fileName) is { } invalid)
                return invalid;
            if (_readOnly && ((CreateOptions)createOptions & CreateOptions.DeleteOnClose) != 0)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            int processId = SafeProcessId();
            var request = new OpenRequest
            {
                Disposition = CreateDisposition.Open,
                GrantedAccess = (FileAccessRights)grantedAccess,
                Options = FileInfoConverter.ToCreateOptions(createOptions),
                Caller = OperationContext.FromProcess(processId),
            };

            return CompleteOpen(fileName, request, processId, out fileNode, out fileDesc, out fileInfo, out normalizedName);
        }
        finally
        {
            EndRequest();
        }
    }

    private int CompleteOpen(
        string fileName,
        OpenRequest request,
        int processId,
        out object? fileNode,
        out object? fileDesc,
        out FspFileInfo fileInfo,
        out string? normalizedName)
    {
        fileNode = null;
        fileDesc = null;
        fileInfo = default;
        normalizedName = null;

        VfsResult<OpenResult> result = WaitLimited(
            token => _volume.OpenAsync(fileName, request, token),
            request.Disposition == CreateDisposition.Create ? "create" : "open",
            DisposeOrphanOpen);
        if (!result.IsSuccess)
            return NtStatusMap.ToNtStatus(result.Status);

        OpenResult opened = result.Value;
        var descriptor = new OpenDescriptor(opened.File, processId, VfsPath.IsRoot(opened.NormalizedPath));
        if (!_descriptors.TryAdd(descriptor.Number, descriptor))
        {
            // A volume must never reuse a handle id; refuse rather than corrupt the table.
            Log.DuplicateHandleId(_logger, descriptor.Number);
            DisposeOrphanOpen(opened);
            return NtStatusMap.ToNtStatus(VfsStatus.InternalError);
        }

        fileNode = descriptor;
        fileDesc = descriptor;
        fileInfo = FileInfoConverter.ToFileInfo(opened.Info, _allocationUnit);
        normalizedName = opened.NormalizedPath;
        return STATUS_SUCCESS;
    }

    private void DisposeOrphanOpen(OpenResult orphan)
    {
        // The open finished after the driver had been answered: nobody will ever use the handle.
        _ = DisposeOrphanAsync(orphan.File);
    }

    private async Task DisposeOrphanAsync(IVirtualFile file)
    {
        try
        {
            await file.CleanupAsync(CleanupIntent.None, CancellationToken.None).ConfigureAwait(false);
            await file.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _translatedExceptions);
            Log.HandleDisposeFailed(_logger, ex);
        }
    }

    /// <inheritdoc/>
    public override int Overwrite(
        object fileNode,
        object fileDesc,
        uint fileAttributes,
        bool replaceFileAttributes,
        ulong allocationSize,
        out FspFileInfo fileInfo)
    {
        BeginRequest();
        try
        {
            fileInfo = default;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (_readOnly)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            var attributes = (NodeAttributes)fileAttributes & ~NodeAttributes.Directory;
            long allocation = allocationSize > long.MaxValue ? long.MaxValue : (long)allocationSize;
            VfsResult<NodeInfo> result = WaitLimited(
                token => descriptor.File.OverwriteAsync(attributes, replaceFileAttributes, allocation, token), "overwrite");
            return Answer(result, out fileInfo);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        BeginRequest();
        try
        {
            if (fileDesc is not OpenDescriptor descriptor || descriptor.IsClosed || !descriptor.MarkCleanedUp())
                return;

            CleanupIntent intent = _readOnly ? CleanupIntent.None : FileInfoConverter.ToCleanupIntent(flags);
            VfsResult result = WaitUnlimited(token => descriptor.File.CleanupAsync(intent, token), "cleanup");
            if (!result.IsSuccess)
                Log.CleanupFailed(_logger, descriptor.Number, result.Status);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override void Close(object fileNode, object fileDesc)
    {
        BeginRequest();
        try
        {
            if (fileDesc is not OpenDescriptor descriptor || !descriptor.MarkClosed())
                return;

            _descriptors.TryRemove(descriptor.Number, out _);
            try
            {
                ValueTask disposal = descriptor.File.DisposeAsync();
                if (!disposal.IsCompletedSuccessfully)
                    disposal.AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _translatedExceptions);
                Log.HandleDisposeFailed(_logger, ex);
            }
        }
        finally
        {
            EndRequest();
        }
    }

    // ================================================================== content

    /// <inheritdoc/>
    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        BeginRequest();
        bool deferred = false;
        try
        {
            bytesTransferred = 0;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (offset > long.MaxValue || length > int.MaxValue)
                return NtStatusMap.ToNtStatus(VfsStatus.InvalidParameter);

            Memory<byte> memory = new DriverBuffer(buffer, (int)length).Memory;
            long position = (long)offset;

            if ((_deferred & DeferredCompletion.Read) != 0)
            {
                ValueTask<VfsResult<int>> pending = Call(token => descriptor.File.ReadAsync(memory, position, token), _lifetime.Token);
                if (!pending.IsCompleted)
                {
                    ulong hint = _host!.GetOperationRequestHint();
                    deferred = true;
                    Defer(pending.AsTask(), result =>
                    {
                        int nt = NtStatusMap.ToNtStatus(result.Status);
                        uint transferred = result.IsSuccess ? (uint)result.Value : 0;
                        Respond(host => host.SendReadResponse(hint, nt, transferred));
                    });
                    return STATUS_PENDING;
                }

                return AnswerRead(Settle(pending, "read"), out bytesTransferred);
            }

            return AnswerRead(WaitLimited(token => descriptor.File.ReadAsync(memory, position, token), "read"), out bytesTransferred);
        }
        finally
        {
            if (!deferred)
                EndRequest();
        }
    }

    private static int AnswerRead(VfsResult<int> result, out uint bytesTransferred)
    {
        bytesTransferred = result.IsSuccess ? (uint)result.Value : 0;
        return NtStatusMap.ToNtStatus(result.Status);
    }

    /// <inheritdoc/>
    public override int Write(
        object fileNode,
        object fileDesc,
        IntPtr buffer,
        ulong offset,
        uint length,
        bool writeToEndOfFile,
        bool constrainedIo,
        out uint bytesTransferred,
        out FspFileInfo fileInfo)
    {
        BeginRequest();
        bool deferred = false;
        try
        {
            bytesTransferred = 0;
            fileInfo = default;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (_readOnly)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);
            if (offset > long.MaxValue || length > int.MaxValue)
                return NtStatusMap.ToNtStatus(VfsStatus.InvalidParameter);

            ReadOnlyMemory<byte> data = new DriverBuffer(buffer, (int)length).Memory;
            long position = (long)offset;
            WriteMode mode = constrainedIo ? WriteMode.Constrained : writeToEndOfFile ? WriteMode.Append : WriteMode.Normal;

            if ((_deferred & DeferredCompletion.Write) != 0)
            {
                ValueTask<VfsResult<WriteResult>> pending = Call(token => descriptor.File.WriteAsync(data, position, mode, token), _lifetime.Token);
                if (!pending.IsCompleted)
                {
                    ulong hint = _host!.GetOperationRequestHint();
                    deferred = true;
                    Defer(pending.AsTask(), result =>
                    {
                        int nt = NtStatusMap.ToNtStatus(result.Status);
                        uint transferred = 0;
                        FspFileInfo info = default;
                        if (result.IsSuccess)
                        {
                            transferred = (uint)result.Value.BytesWritten;
                            info = FileInfoConverter.ToFileInfo(result.Value.Info, _allocationUnit);
                        }

                        Respond(host => host.SendWriteResponse(hint, nt, transferred, ref info));
                    });
                    return STATUS_PENDING;
                }

                return AnswerWrite(Settle(pending, "write"), out bytesTransferred, out fileInfo);
            }

            return AnswerWrite(WaitLimited(token => descriptor.File.WriteAsync(data, position, mode, token), "write"), out bytesTransferred, out fileInfo);
        }
        finally
        {
            if (!deferred)
                EndRequest();
        }
    }

    private int AnswerWrite(VfsResult<WriteResult> result, out uint bytesTransferred, out FspFileInfo fileInfo)
    {
        if (result.IsSuccess)
        {
            bytesTransferred = (uint)result.Value.BytesWritten;
            fileInfo = FileInfoConverter.ToFileInfo(result.Value.Info, _allocationUnit);
            return STATUS_SUCCESS;
        }

        bytesTransferred = 0;
        fileInfo = default;
        return NtStatusMap.ToNtStatus(result.Status);
    }

    /// <inheritdoc/>
    public override int Flush(object fileNode, object fileDesc, out FspFileInfo fileInfo)
    {
        BeginRequest();
        try
        {
            fileInfo = default;
            if (fileDesc is null)
            {
                // A flush of the whole volume.
                VfsResult volumeResult = WaitLimited(token => _volume.FlushAsync(token), "flush-volume");
                return NtStatusMap.ToNtStatus(volumeResult.Status);
            }

            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;

            VfsResult<NodeInfo> result = WaitLimited(token => descriptor.File.FlushAsync(token), "flush");
            return Answer(result, out fileInfo);
        }
        finally
        {
            EndRequest();
        }
    }

    // ================================================================== metadata

    /// <inheritdoc/>
    public override int GetFileInfo(object fileNode, object fileDesc, out FspFileInfo fileInfo)
    {
        BeginRequest();
        try
        {
            fileInfo = default;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;

            return Answer(WaitLimited(token => descriptor.File.GetInfoAsync(token), "get-info"), out fileInfo);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int SetBasicInfo(
        object fileNode,
        object fileDesc,
        uint fileAttributes,
        ulong creationTime,
        ulong lastAccessTime,
        ulong lastWriteTime,
        ulong changeTime,
        out FspFileInfo fileInfo)
    {
        BeginRequest();
        try
        {
            fileInfo = default;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;

            BasicInfo change = FileInfoConverter.ToBasicInfo(fileAttributes, creationTime, lastAccessTime, lastWriteTime, changeTime);
            if (_readOnly && !change.IsEmpty)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            return Answer(WaitLimited(token => descriptor.File.SetBasicInfoAsync(change, token), "set-basic-info"), out fileInfo);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FspFileInfo fileInfo)
    {
        BeginRequest();
        try
        {
            fileInfo = default;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (_readOnly)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);
            if (newSize > long.MaxValue)
                return NtStatusMap.ToNtStatus(VfsStatus.InvalidParameter);

            long size = (long)newSize;
            VfsResult<NodeInfo> result = setAllocationSize
                ? WaitLimited(token => descriptor.File.SetAllocationSizeAsync(size, token), "set-allocation")
                : WaitLimited(token => descriptor.File.SetLengthAsync(size, token), "set-length");
            return Answer(result, out fileInfo);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        BeginRequest();
        try
        {
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (_readOnly)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            return NtStatusMap.ToNtStatus(WaitLimited(token => descriptor.File.CanDeleteAsync(token), "can-delete").Status);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int SetDelete(object fileNode, object fileDesc, string fileName, bool deleteFile)
    {
        BeginRequest();
        try
        {
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (_readOnly && deleteFile)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            return NtStatusMap.ToNtStatus(
                WaitLimited(token => descriptor.File.SetDeleteOnCleanupAsync(deleteFile, token), "set-delete").Status);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
    {
        BeginRequest();
        try
        {
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;
            if (InvalidPath(newFileName) is { } invalid)
                return invalid;
            if (_readOnly)
                return NtStatusMap.ToNtStatus(VfsStatus.MediaWriteProtected);

            return NtStatusMap.ToNtStatus(
                WaitLimited(token => descriptor.File.RenameAsync(newFileName, replaceIfExists, token), "rename").Status);
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        BeginRequest();
        try
        {
            if (!_options.Adapter.AnswerSecurityQueries)
                return NtStatusMap.ToNtStatus(VfsStatus.InvalidDeviceRequest);

            securityDescriptor = _securityDescriptor;
            return STATUS_SUCCESS;
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int SetSecurity(object fileNode, object fileDesc, System.Security.AccessControl.AccessControlSections sections, byte[] securityDescriptor)
    {
        BeginRequest();
        try
        {
            // Descriptors are fixed per mount and never stored per item.
            Interlocked.Increment(ref _refusedSecurityChanges);
            return NtStatusMap.ToNtStatus(VfsStatus.InvalidDeviceRequest);
        }
        finally
        {
            EndRequest();
        }
    }

    // ================================================================== folders

    /// <inheritdoc/>
    public override int GetDirInfoByName(object fileNode, object fileDesc, string fileName, out string? normalizedName, out FspFileInfo fileInfo)
    {
        BeginRequest();
        try
        {
            normalizedName = null;
            fileInfo = default;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;

            VfsResult<DirectoryEntry> result = WaitLimited(token => descriptor.File.GetChildAsync(fileName, token), "get-child");
            if (!result.IsSuccess)
                return NtStatusMap.ToNtStatus(result.Status);

            normalizedName = result.Value.Name;
            fileInfo = FileInfoConverter.ToFileInfo(result.Value.Info, _allocationUnit);
            return STATUS_SUCCESS;
        }
        finally
        {
            EndRequest();
        }
    }

    /// <inheritdoc/>
    public override int ReadDirectory(
        object fileNode,
        object fileDesc,
        string pattern,
        string marker,
        IntPtr buffer,
        uint length,
        out uint bytesTransferred)
    {
        BeginRequest();
        bool deferred = false;
        try
        {
            bytesTransferred = 0;
            if (!TryGetOpen(fileDesc, out OpenDescriptor? descriptor, out int status))
                return status;

            string? volumePattern = _options.Adapter.PassDirectoryPattern && !string.IsNullOrEmpty(pattern) ? pattern : null;

            Task<VfsResult<IReadOnlyList<DirectoryEntry>>> load;
            if (_bufferedDirectories)
            {
                if (marker is not null && descriptor.Listing is not null)
                    return FillBuffered(descriptor, pattern, marker, buffer, length, descriptor.Listing, out bytesTransferred);

                load = descriptor.GetListingLoad(marker is null, () => LoadListingAsync(descriptor, volumePattern));
            }
            else
            {
                int wanted = (int)Math.Min(int.MaxValue, (length / MinimumDirectoryEntryBytes) + 2);
                load = LoadPageAsync(descriptor, marker, volumePattern, wanted);
            }

            if (!load.IsCompleted)
            {
                if ((_deferred & DeferredCompletion.ReadDirectory) != 0)
                {
                    ulong hint = _host!.GetOperationRequestHint();
                    deferred = true;
                    Defer(load, result =>
                    {
                        uint transferred = 0;
                        int nt = result.IsSuccess
                            ? FillDirectory(descriptor, pattern, marker, buffer, length, result.Value, out transferred)
                            : NtStatusMap.ToNtStatus(result.Status);
                        Respond(host => host.SendReadDirectoryResponse(hint, nt, transferred));
                    });
                    return STATUS_PENDING;
                }

                VfsResult<IReadOnlyList<DirectoryEntry>> waited = WaitTask(load, "read-directory");
                if (!waited.IsSuccess)
                    return NtStatusMap.ToNtStatus(waited.Status);
                return FillDirectory(descriptor, pattern, marker, buffer, length, waited.Value, out bytesTransferred);
            }

            VfsResult<IReadOnlyList<DirectoryEntry>> loaded = Unwrap(load, "read-directory");
            if (!loaded.IsSuccess)
                return NtStatusMap.ToNtStatus(loaded.Status);
            return FillDirectory(descriptor, pattern, marker, buffer, length, loaded.Value, out bytesTransferred);
        }
        finally
        {
            if (!deferred)
                EndRequest();
        }
    }

    private int FillDirectory(
        OpenDescriptor descriptor,
        string pattern,
        string? marker,
        IntPtr buffer,
        uint length,
        IReadOnlyList<DirectoryEntry> entries,
        out uint bytesTransferred)
    {
        if (descriptor.IsClosed)
        {
            bytesTransferred = 0;
            return NtStatusMap.ToNtStatus(VfsStatus.FileClosed);
        }

        if (_bufferedDirectories)
        {
            descriptor.Listing = entries;
            return FillBuffered(descriptor, pattern, marker, buffer, length, entries, out bytesTransferred);
        }

        lock (descriptor.ListingGate)
        {
            descriptor.PreparedEntries = entries;
            try
            {
                return SeekableReadDirectory(descriptor, descriptor, pattern, marker, buffer, length, out bytesTransferred);
            }
            finally
            {
                descriptor.PreparedEntries = null;
            }
        }
    }

    private int FillBuffered(
        OpenDescriptor descriptor,
        string pattern,
        string? marker,
        IntPtr buffer,
        uint length,
        IReadOnlyList<DirectoryEntry> listing,
        out uint bytesTransferred)
    {
        lock (descriptor.ListingGate)
        {
            if (descriptor.IsClosed)
            {
                bytesTransferred = 0;
                return NtStatusMap.ToNtStatus(VfsStatus.FileClosed);
            }

            // A continuation that meets a listing the buffer does not hold yet starts from a fresh buffer.
            if (marker is not null && !ReferenceEquals(descriptor.BufferedListing, listing))
                descriptor.ResetDirectoryBuffer();

            DirectoryBuffer directoryBuffer = descriptor.GetOrCreateDirectoryBuffer();
            descriptor.PreparedEntries = listing;
            try
            {
                int status = BufferedReadDirectory(directoryBuffer, descriptor, descriptor, pattern, marker, buffer, length, out bytesTransferred);
                descriptor.BufferedListing = listing;
                return status;
            }
            finally
            {
                descriptor.PreparedEntries = null;
            }
        }
    }

    /// <inheritdoc/>
    public override bool ReadDirectoryEntry(
        object fileNode,
        object fileDesc,
        string pattern,
        string marker,
        ref object? context,
        out string? fileName,
        out FspFileInfo fileInfo)
    {
        if (context is not EntryCursor cursor)
        {
            IReadOnlyList<DirectoryEntry> entries = (fileDesc as OpenDescriptor)?.PreparedEntries ?? [];
            cursor = new EntryCursor(entries);
            context = cursor;
        }

        if (cursor.Index < cursor.Entries.Count)
        {
            DirectoryEntry entry = cursor.Entries[cursor.Index++];
            fileName = entry.Name;
            fileInfo = FileInfoConverter.ToFileInfo(entry.Info, _allocationUnit);
            return true;
        }

        fileName = null;
        fileInfo = default;
        return false;
    }

    private async Task<VfsResult<IReadOnlyList<DirectoryEntry>>> LoadListingAsync(OpenDescriptor descriptor, string? pattern)
    {
        var entries = new List<DirectoryEntry>();
        AddDotEntries(descriptor, null, entries);

        string? continuation = null;
        while (true)
        {
            var query = new DirectoryQuery { Marker = continuation, Pattern = pattern };
            VfsResult<DirectoryPage> page = await AwaitCall(token => descriptor.File.ReadDirectoryAsync(query, token), _lifetime.Token).ConfigureAwait(false);
            if (!page.IsSuccess)
                return VfsResult.Fail<IReadOnlyList<DirectoryEntry>>(page.Status);

            entries.AddRange(page.Value.Entries);
            if (page.Value.EndOfDirectory || page.Value.Entries.Count == 0)
                return VfsResult.Ok<IReadOnlyList<DirectoryEntry>>(entries);
            continuation = page.Value.Entries[^1].Name;
        }
    }

    private async Task<VfsResult<IReadOnlyList<DirectoryEntry>>> LoadPageAsync(OpenDescriptor descriptor, string? marker, string? pattern, int wanted)
    {
        var entries = new List<DirectoryEntry>();
        AddDotEntries(descriptor, marker, entries);

        // "." and ".." sort before every entry, so they are valid markers for the volume as they are.
        string? continuation = marker;
        bool first = true;
        while (true)
        {
            var query = new DirectoryQuery
            {
                Marker = first ? marker : continuation,
                MaxEntries = Math.Max(16, wanted - entries.Count),
                Pattern = pattern,
            };
            first = false;

            VfsResult<DirectoryPage> page = await AwaitCall(token => descriptor.File.ReadDirectoryAsync(query, token), _lifetime.Token).ConfigureAwait(false);
            if (!page.IsSuccess)
                return VfsResult.Fail<IReadOnlyList<DirectoryEntry>>(page.Status);

            entries.AddRange(page.Value.Entries);
            if (page.Value.EndOfDirectory || page.Value.Entries.Count == 0 || entries.Count >= wanted)
            {
                if (!page.Value.EndOfDirectory && page.Value.Entries.Count == 0)
                    Log.EmptyPageWithoutEnd(_logger);
                return VfsResult.Ok<IReadOnlyList<DirectoryEntry>>(entries);
            }

            continuation = page.Value.Entries[^1].Name;
        }
    }

    private static void AddDotEntries(OpenDescriptor descriptor, string? marker, List<DirectoryEntry> entries)
    {
        if (descriptor.IsRoot)
            return;

        NodeInfo self = descriptor.File.Info;
        if (marker is null)
            entries.Add(new DirectoryEntry(".", self));
        if (marker is null or ".")
            entries.Add(new DirectoryEntry("..", self));
    }

    private sealed class EntryCursor(IReadOnlyList<DirectoryEntry> entries)
    {
        public IReadOnlyList<DirectoryEntry> Entries { get; } = entries;

        public int Index { get; set; }
    }

    // ================================================================== helpers: requests

    private void BeginRequest([System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        Log.RequestStarted(_logger, operation, Environment.CurrentManagedThreadId);
        Interlocked.Increment(ref _totalRequests);
        int now = Interlocked.Increment(ref _requestsInFlight);
        int peak = Volatile.Read(ref _peakRequestsInFlight);
        while (now > peak)
        {
            int seen = Interlocked.CompareExchange(ref _peakRequestsInFlight, now, peak);
            if (seen == peak)
                break;
            peak = seen;
        }

        _dispatcherThreads.TryAdd(Environment.CurrentManagedThreadId, 0);
    }

    private void EndRequest([System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        Interlocked.Decrement(ref _requestsInFlight);
        Log.RequestFinished(_logger, operation, Environment.CurrentManagedThreadId);
    }

    private bool TryGetOpen(object? fileDesc, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OpenDescriptor? descriptor, out int status)
    {
        descriptor = fileDesc as OpenDescriptor;
        if (descriptor is null)
        {
            status = NtStatusMap.ToNtStatus(VfsStatus.InvalidHandle);
            return false;
        }

        if (descriptor.IsClosed)
        {
            // Tolerated: the driver may race a request with the close of its descriptor.
            Log.RequestOnClosedDescriptor(_logger, descriptor.Number);
            status = NtStatusMap.ToNtStatus(VfsStatus.FileClosed);
            descriptor = null;
            return false;
        }

        status = STATUS_SUCCESS;
        return true;
    }

    private int? InvalidPath(string? path)
    {
        if (path is null || !VfsPath.IsWellFormed(path))
            return NtStatusMap.ToNtStatus(VfsStatus.ObjectNameInvalid);
        if (VfsPath.HasStreamSuffix(path))
            return NtStatusMap.ToNtStatus(VfsStatus.ObjectNameInvalid);
        if (path.Length > EngineLimits.MaxVolumePathLength)
            return NtStatusMap.ToNtStatus(VfsStatus.NameTooLong);
        return null;
    }

    private int SafeProcessId()
    {
        try
        {
            return Math.Max(0, GetOperationProcessId());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ProcessIdUnavailable(_logger, ex);
            return 0;
        }
    }

    private static int Answer(VfsResult<NodeInfo> result, int allocationUnit, out FspFileInfo fileInfo)
    {
        if (result.IsSuccess)
        {
            fileInfo = FileInfoConverter.ToFileInfo(result.Value, allocationUnit);
            return STATUS_SUCCESS;
        }

        fileInfo = default;
        return NtStatusMap.ToNtStatus(result.Status);
    }

    private int Answer(VfsResult<NodeInfo> result, out FspFileInfo fileInfo) => Answer(result, _allocationUnit, out fileInfo);

    // ================================================================== helpers: completion

    private ValueTask<VfsResult<T>> Call<T>(Func<CancellationToken, ValueTask<VfsResult<T>>> operation, CancellationToken token)
    {
        try
        {
            return operation(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ValueTask<VfsResult<T>>(VfsResult.Fail<T>(TranslateException(ex, "call")));
        }
    }

    private ValueTask<VfsResult> Call(Func<CancellationToken, ValueTask<VfsResult>> operation, CancellationToken token)
    {
        try
        {
            return operation(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ValueTask<VfsResult>(new VfsResult(TranslateException(ex, "call")));
        }
    }

    private async ValueTask<VfsResult<T>> AwaitCall<T>(Func<CancellationToken, ValueTask<VfsResult<T>>> operation, CancellationToken token)
    {
        try
        {
            return await Call(operation, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return VfsResult.Fail<T>(TranslateException(ex, "call"));
        }
    }

    private VfsResult<T> Settle<T>(ValueTask<VfsResult<T>> completed, string operation)
    {
        try
        {
            return completed.Result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return VfsResult.Fail<T>(TranslateException(ex, operation));
        }
    }

    private VfsResult<T> Unwrap<T>(Task<VfsResult<T>> completed, string operation)
    {
        try
        {
            return completed.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return VfsResult.Fail<T>(TranslateException(ex, operation));
        }
    }

    /// <summary>
    /// Runs a volume call that cannot be completed later and waits for it on the dispatcher thread, at most
    /// <see cref="MountTimeouts.SynchronousOperation"/>. On expiry the call is cancelled and answered with
    /// <see cref="VfsStatus.IoTimeout"/>; a value that arrives afterwards goes to <paramref name="orphan"/>.
    /// </summary>
    private VfsResult<T> WaitLimited<T>(Func<CancellationToken, ValueTask<VfsResult<T>>> operation, string name, Action<T>? orphan = null)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        limit.CancelAfter(_synchronousLimit);
        ValueTask<VfsResult<T>> pending = Call(operation, limit.Token);
        if (pending.IsCompleted)
        {
            VfsResult<T> quick = Settle(pending, name);
            limit.Dispose();
            return Classify(quick, limit, name);
        }

        Task<VfsResult<T>> task = pending.AsTask();
        if (!WaitFor(task, _synchronousLimit + GraceAfter(_synchronousLimit)))
        {
            Interlocked.Increment(ref _timedOutRequests);
            Log.RequestTimedOut(_logger, name, (long)_synchronousLimit.TotalMilliseconds);
            _ = task.ContinueWith(
                static (finished, state) =>
                {
                    var (source, callback) = ((CancellationTokenSource, Action<T>?))state!;
                    source.Dispose();
                    if (finished.IsCompletedSuccessfully && finished.Result.IsSuccess)
                        callback?.Invoke(finished.Result.Value);
                },
                (limit, orphan),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return VfsResult.Fail<T>(VfsStatus.IoTimeout);
        }

        VfsResult<T> result = Unwrap(task, name);
        limit.Dispose();
        return Classify(result, limit, name);
    }

    private VfsResult WaitLimited(Func<CancellationToken, ValueTask<VfsResult>> operation, string name)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        limit.CancelAfter(_synchronousLimit);
        ValueTask<VfsResult> pending = Call(operation, limit.Token);
        VfsResult result;
        if (pending.IsCompleted)
        {
            result = SettlePlain(pending.AsTask(), name);
        }
        else
        {
            Task<VfsResult> task = pending.AsTask();
            if (!WaitFor(task, _synchronousLimit + GraceAfter(_synchronousLimit)))
            {
                Interlocked.Increment(ref _timedOutRequests);
                Log.RequestTimedOut(_logger, name, (long)_synchronousLimit.TotalMilliseconds);
                _ = task.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    limit,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return new VfsResult(VfsStatus.IoTimeout);
            }

            result = SettlePlain(task, name);
        }

        limit.Dispose();
        if (result.Status == VfsStatus.Cancelled && limit.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            Interlocked.Increment(ref _timedOutRequests);
            Log.RequestTimedOut(_logger, name, (long)_synchronousLimit.TotalMilliseconds);
            return new VfsResult(VfsStatus.IoTimeout);
        }

        return result;
    }

    private VfsResult<T> Classify<T>(VfsResult<T> result, CancellationTokenSource limit, string name)
    {
        if (result.Status == VfsStatus.Cancelled && limit.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            Interlocked.Increment(ref _timedOutRequests);
            Log.RequestTimedOut(_logger, name, (long)_synchronousLimit.TotalMilliseconds);
            return VfsResult.Fail<T>(VfsStatus.IoTimeout);
        }

        return result;
    }

    /// <summary>Waits for a listing load that is shared between queries, within the synchronous limit.</summary>
    private VfsResult<T> WaitTask<T>(Task<VfsResult<T>> task, string name)
    {
        if (!WaitFor(task, _synchronousLimit))
        {
            Interlocked.Increment(ref _timedOutRequests);
            Log.RequestTimedOut(_logger, name, (long)_synchronousLimit.TotalMilliseconds);
            return VfsResult.Fail<T>(VfsStatus.IoTimeout);
        }

        return Unwrap(task, name);
    }

    /// <summary>Waits for a call without a time limit (cleanup may carry an upload); a forced unmount cancels it.</summary>
    private VfsResult WaitUnlimited(Func<CancellationToken, ValueTask<VfsResult>> operation, string name)
    {
        ValueTask<VfsResult> pending = Call(operation, _lifetime.Token);
        return SettlePlain(pending.AsTask(), name);
    }

    private VfsResult SettlePlain(Task<VfsResult> task, string name)
    {
        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new VfsResult(TranslateException(ex, name));
        }
    }

    private static bool WaitFor(Task task, TimeSpan timeout)
    {
        try
        {
            return task.Wait(timeout);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    private static TimeSpan GraceAfter(TimeSpan limit) => limit < TimeSpan.FromSeconds(1) ? limit : TimeSpan.FromSeconds(1);

    private void Defer<T>(Task<VfsResult<T>> task, Action<VfsResult<T>> respond)
    {
        Interlocked.Increment(ref _deferredRequests);
        long id = Interlocked.Increment(ref _deferredIds);
        Task completion = task.ContinueWith(
            finished =>
            {
                try
                {
                    VfsResult<T> result = Unwrap(finished, "deferred");
                    respond(result);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Interlocked.Increment(ref _translatedExceptions);
                    Log.DeferredAnswerFailed(_logger, ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _deferredRequests);
                    EndRequest();
                    _deferredTasks.TryRemove(id, out _);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        if (!completion.IsCompleted)
            _deferredTasks.TryAdd(id, completion);
    }

    private void Respond(Action<FileSystemHost> send)
    {
        _responseGate.EnterReadLock();
        try
        {
            if (_responsesClosed || _host is not { } host)
                return;
            send(host);
        }
        finally
        {
            _responseGate.ExitReadLock();
        }
    }

    private VfsStatus TranslateException(Exception exception, string operation)
    {
        VfsStatus status = VfsException.GetStatus(exception);
        if (status != VfsStatus.Cancelled)
        {
            Interlocked.Increment(ref _translatedExceptions);
            Log.VolumeThrew(_logger, operation, status, exception);
        }

        return status;
    }

    private void ApplyAdvancedVolumeParameters(FileSystemHost host)
    {
        uint? irpTimeout = _options.Timeouts.DriverRequest is { } driverRequest
            ? (uint)Math.Clamp(driverRequest.TotalMilliseconds, 60_000, 600_000)
            : null;
        if (!_readOnly && irpTimeout is null)
            return;

        try
        {
            if (VolumeParamsField?.GetValue(host) is not { } boxed)
            {
                VolumeParameterProblem = "The driver binding does not expose its volume parameters.";
                Log.VolumeParametersUnavailable(_logger, VolumeParameterProblem);
                return;
            }

            Type type = boxed.GetType();
            if (_readOnly && type.GetField("Flags", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is { } flagsField)
            {
                flagsField.SetValue(boxed, (uint)flagsField.GetValue(boxed)! | ReadOnlyVolumeFlag);
                ReadOnlyFlagApplied = true;
            }

            if (irpTimeout is { } timeout && type.GetField("IrpTimeout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is { } timeoutField)
                timeoutField.SetValue(boxed, timeout);

            VolumeParamsField.SetValue(host, boxed);
        }
        catch (Exception ex) when (ex is TargetException or FieldAccessException or ArgumentException or InvalidCastException or NotSupportedException)
        {
            VolumeParameterProblem = ex.Message;
            Log.VolumeParametersUnavailable(_logger, ex.Message);
        }
    }

}

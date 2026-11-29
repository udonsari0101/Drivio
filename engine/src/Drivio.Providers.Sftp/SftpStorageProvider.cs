using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Sftp.Internal;
using Renci.SshNet.Sftp;

namespace Drivio.Providers.Sftp;

/// <summary>
/// One SFTP connection of one drive (SFTP version 3 over SSH-2), addressed by paths relative to the drive's
/// root folder on the server.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sign-in.</b> Password, private key (OpenSSH, PEM, PKCS#8 and PuTTY formats, with the passphrase asked
/// through the prompt channel when it is not stored) and keyboard-interactive answers, including one-time
/// codes. The server's host key is verified against the fingerprints stored with the drive before anything
/// is sent; an unknown key is shown to the user for a decision, a changed one is never trusted silently.
/// </para>
/// <para>
/// <b>Connections.</b> A small pool of SSH connections per drive carries the parallel ranged reads of the
/// file system; connections send keep-alives, lost ones are replaced on the next request, and requests that
/// change nothing are repeated once on a fresh connection when the connection was lost under them.
/// </para>
/// <para>
/// <b>Writing.</b> Uploads go to a temporary name in the target folder and replace the target in one rename
/// (the posix-rename extension where the server offers it, a rename with a safety copy otherwise), so that a
/// failed or cancelled upload never leaves a partial file under the target name. Bytes of an existing file can
/// also be rewritten in place (<see cref="WriteAtAsync"/>, <see cref="AppendAsync"/>, <see cref="SetLengthAsync"/>).
/// </para>
/// <para>
/// <b>Symbolic links.</b> A link whose target can be resolved is presented as the target's kind with the
/// target's size and times; reading and writing go through the link to the target. Renaming, moving and
/// deleting act on the link itself, never on its target, and a recursive delete or copy does not descend into
/// linked folders. A link whose target is missing is reported as <see cref="ItemKind.Link"/> with
/// <see cref="ItemFlags.BrokenLink"/>.
/// </para>
/// <para>
/// <b>Server-side copy.</b> Copies run as a <c>cp</c> command on the server when the server lets the account
/// run commands; otherwise the provider copies through this computer. Times have whole-second resolution.
/// </para>
/// </remarks>
public sealed partial class SftpStorageProvider : IStorageProvider, IRandomWriteOperations
{
    private const string StatusMissing = "missing";

    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private volatile ProviderInfo _info;
    private volatile ConnectedState? _state;
    private SftpConnector? _connector;
    private int _disposed;

    internal SftpStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(SftpLog.Category);
        _clock = context.Clock;
        _info = TypicalInfo(context);
    }

    /// <inheritdoc />
    public ProviderInfo Info => _info;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // A connect may wait minutes for the user (host key, passphrase, codes); disposing the provider ends it.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            await ConnectCoreAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _lifetime.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(SftpStorageProvider));
        }
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_state is { } existing && existing.Pool.HasUsableConnection)
            {
                return;
            }

            try
            {
                SftpRawSession.EnsureAvailable();
            }
            catch (InvalidOperationException exception)
            {
                SftpLog.LibraryMismatch(_logger, exception);
                throw new StorageException(StorageErrorKind.NotSupported, exception.Message, exception);
            }

            SftpSettings settings = SftpSettings.From(_context);
            SftpConnector connector = _connector ??= new SftpConnector(settings, _context, _logger, _clock);
            SftpConnection first = await connector.ConnectAsync(_context.Prompt, cancellationToken).ConfigureAwait(false);
            ConnectedState state;
            try
            {
                state = await PrepareAsync(connector, first, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await first.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            ConnectedState? previous = _state;
            _state = state;
            _info = state.Info;
            if (previous is not null)
            {
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            SftpLog.Connected(_logger, first.Endpoint.Display, first.Endpoint.Index, first.ServerSoftware, first.ProtocolVersion);
            _context.Remember(FieldKeys.LastAddressIndex, first.Endpoint.Index.ToString(CultureInfo.InvariantCulture));
            _context.Remember(FieldKeys.HomePath, first.HomeDirectory);
            if (first.ServerSoftware is not null)
            {
                _context.Remember(FieldKeys.ServerPlatform, first.ServerSoftware);
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        StorageItem? root = await RunAsync(
            "Reading the root folder",
            null,
            idempotent: true,
            (lease, ct) => StatAsync(lease.Connection, state, new ItemId("/"), ct),
            cancellationToken).ConfigureAwait(false);
        return root ?? throw new StorageException(StorageErrorKind.NotFound, "The drive's root folder does not exist any more.") { ItemId = new ItemId("/") };
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        if (id.IsEmpty || !IsOwnHandle(id))
        {
            return null;
        }

        return await RunAsync(
            "Reading an item",
            id,
            idempotent: true,
            (lease, ct) => StatAsync(lease.Connection, state, id, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!StoragePath.IsValidSegment(name) || RemotePath.IsTemporaryName(name) || folder.IsEmpty || !IsOwnHandle(folder))
        {
            return null;
        }

        ItemId id = ChildId(folder, name);
        return await RunAsync(
            "Looking up an item",
            id,
            idempotent: true,
            async (lease, ct) =>
            {
                StorageItem? item = await StatAsync(lease.Connection, state, id, ct).ConfigureAwait(false);
                if (item is null || state.CaseSensitive)
                {
                    return item;
                }

                // The server matched the name without regard to case: report the name it really has.
                string? actual = await FindActualNameAsync(lease.Connection, state, folder, name, ct).ConfigureAwait(false);
                return actual is null || string.Equals(actual, name, StringComparison.Ordinal)
                    ? item
                    : await StatAsync(lease.Connection, state, ChildId(folder, actual), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        if (!state.StatVfs)
        {
            return null;
        }

        SftpFileSystemInformation? information = await RunAsync(
            "Reading the capacity",
            null,
            idempotent: true,
            async (lease, ct) =>
            {
                try
                {
                    return await lease.Connection.Raw.StatVfsAsync(state.Root, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is NotSupportedException || SftpErrors.StatusOf(exception) == StatusCode.OperationUnsupported)
                {
                    SftpLog.ExtensionUnavailable(_logger, "statvfs@openssh.com", exception);
                    return null;
                }
            },
            cancellationToken).ConfigureAwait(false);

        return information is null ? null : ToSpace(information);
    }

    /// <inheritdoc />
    /// <remarks>
    /// SFTP has no tokens: with or without <paramref name="force"/>, a request on the least busy connection keeps
    /// it alive, detects a connection that died quietly (sleep, network change) and replaces it while the drive
    /// is idle rather than in the middle of the next file operation.
    /// </remarks>
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        _ = await RunAsync(
            "Checking the connection",
            null,
            idempotent: true,
            async (lease, ct) => await lease.Connection.Raw.LStatAsync(state.Root, ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ConnectedState? state = _state;
            _state = null;
            if (state is not null)
            {
                await state.DisposeAsync().ConfigureAwait(false);
            }

            _connector?.Dispose();
            _connector = null;
        }
        finally
        {
            _connectGate.Release();
        }

        _lifetime.Dispose();
    }

    // ------------------------------------------------------------------------------------ connection state

    private async Task<ConnectedState> PrepareAsync(SftpConnector connector, SftpConnection first, CancellationToken cancellationToken)
    {
        SftpSettings settings = connector.Settings;
        string root = SftpSettings.ResolveRoot(settings.RootPath, first.HomeDirectory);
        if (string.IsNullOrWhiteSpace(settings.RootPath))
        {
            SftpLog.RootIsHome(_logger);
        }

        SftpLog.RootResolved(_logger, root, first.HomeDirectory);
        SftpFileAttributes rootAttributes;
        try
        {
            rootAttributes = await first.Raw.LStatAsync(root, cancellationToken).ConfigureAwait(false);
            if (rootAttributes.IsSymbolicLink)
            {
                rootAttributes = (await first.Client.GetAsync(root, cancellationToken).ConfigureAwait(false)).Attributes;
            }
        }
        catch (Exception exception) when (SftpErrors.IsNotFound(exception))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The remote path of the drive does not exist on the server.", exception)
            {
                SettingKey = FieldKeys.Path,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw SftpErrors.Map(exception, "Reading the drive's remote path");
        }

        if (!rootAttributes.IsDirectory)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Path, "the remote path is not a folder");
        }

        bool windows = first.ServerSoftware?.Contains("Windows", StringComparison.OrdinalIgnoreCase) == true;
        bool posixRename = first.Raw.Announces(Extensions.PosixRename) ?? true;
        bool statVfs = first.Raw.Announces(Extensions.StatVfs) ?? await ProbeStatVfsAsync(first, root, cancellationToken).ConfigureAwait(false);

        var pool = new SftpConnectionPool(
            first,
            ct => connector.ConnectAsync(null, ct),
            () => !connector.RequiresInteraction,
            SftpDefaults.MaxConnections,
            SftpDefaults.TransfersPerConnection,
            _clock,
            _logger);

        var state = new ConnectedState
        {
            Pool = pool,
            Commands = new SftpCommandRunner(connector, settings.Encoding, windows, _logger),
            Root = root,
            CaseSensitive = !windows,
            WindowsServer = windows,
            StatVfs = statVfs,
            Settings = settings,
            Info = BuildInfo(first, settings, windows, posixRename, statVfs),
        };
        state.PosixRename = posixRename;
        return state;
    }

    private async Task<bool> ProbeStatVfsAsync(SftpConnection connection, string root, CancellationToken cancellationToken)
    {
        try
        {
            _ = await connection.Raw.StatVfsAsync(root, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is NotSupportedException or Renci.SshNet.Common.SftpException)
        {
            SftpLog.ExtensionUnavailable(_logger, Extensions.StatVfs, exception);
            return false;
        }
    }

    private ProviderInfo BuildInfo(SftpConnection connection, SftpSettings settings, bool windows, bool posixRename, bool statVfs)
    {
        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.Write
            | ProviderCapabilities.RealFolders
            | ProviderCapabilities.AtomicFileMove
            | ProviderCapabilities.AtomicFolderMove
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.UploadUnknownLength
            | ProviderCapabilities.UploadSessions
            | ProviderCapabilities.ResumableUpload
            | ProviderCapabilities.ParallelParts
            | ProviderCapabilities.RandomWrite
            | ProviderCapabilities.Append
            | ProviderCapabilities.SetModifiedTime
            | ProviderCapabilities.ModifiedTimeOnUpload
            | ProviderCapabilities.ServerSideCopy
            | ProviderCapabilities.ServerSideFolderCopy
            | ProviderCapabilities.UnixPermissions;
        if (!windows)
        {
            capabilities |= ProviderCapabilities.CaseSensitiveNames;
        }

        if (posixRename)
        {
            capabilities |= ProviderCapabilities.MoveOverwrite;
        }

        if (statVfs)
        {
            capabilities |= ProviderCapabilities.SpaceInfo;
        }

        return new ProviderInfo
        {
            Family = ProviderFamilies.Sftp,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities,
            Limits = Limits,
            Names = windows ? WindowsNames : SftpEncodings.IsUtf8(settings.Encoding) ? UnixNames with { MaxUtf8Bytes = 255 } : UnixNames,
            ChangeDetection = ChangeDetectionHints.Default,
            ServerDescription = connection.ServerSoftware is null
                ? string.Create(CultureInfo.InvariantCulture, $"SFTP version {connection.ProtocolVersion}")
                : string.Create(CultureInfo.InvariantCulture, $"{connection.ServerSoftware}, SFTP version {connection.ProtocolVersion}"),
            AddressIndex = connection.Endpoint.Index,
            Address = connection.Endpoint.Display,
        };
    }

    private static ProviderLimits Limits { get; } = new()
    {
        MaxConcurrency = SftpDefaults.MaxConnections * SftpDefaults.TransfersPerConnection,
        MaxListPageSize = SftpDefaults.MaxListPageSize,
        MaxParallelParts = SftpDefaults.MaxConnections,
        PreferredPartSize = SftpDefaults.PreferredPartSize,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    private static NameRules UnixNames { get; } = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\0",
        ForbidsControlChars = false,
    };

    private static NameRules WindowsNames { get; } = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\\:*?\"<>|\0",
        ForbidsControlChars = true,
        AllowsLeadingOrTrailingSpaceOrDot = false,
        ReservedNames =
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        ],
    };

    private static ProviderInfo TypicalInfo(ProviderContext context) => new()
    {
        Family = ProviderFamilies.Sftp,
        StorageKey = context.StorageKey,
        Capabilities = context.Descriptor.TypicalCapabilities,
        Limits = Limits,
        Names = UnixNames,
    };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>
    /// Whether a failure is a bug of the caller that must surface as it is: an argument error, except the
    /// encoder's report of a name the drive's encoding cannot hold, which is a property of the name.
    /// </summary>
    private static bool IsCallerError(Exception exception) =>
        exception is ArgumentException and not System.Text.EncoderFallbackException;

    private ConnectedState RequireState()
    {
        ThrowIfDisposed();
        return _state ?? throw new InvalidOperationException("The SFTP provider is not connected; call ConnectAsync first.");
    }

    /// <summary>
    /// Runs one operation on a pooled connection. A failure that means the connection was lost marks it so;
    /// an operation that changes nothing is then repeated once on a fresh connection. Every other failure is
    /// mapped to a <see cref="StorageException"/>.
    /// </summary>
    private async Task<T> RunAsync<T>(
        string operation,
        ItemId? item,
        bool idempotent,
        Func<SftpLease, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        for (int attempt = 0; ; attempt++)
        {
            SftpLease lease = await AcquireAsync(state, operation, cancellationToken).ConfigureAwait(false);
            try
            {
                return await body(lease, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (!IsCallerError(exception))
            {
                bool lost = SftpErrors.IsConnectionLoss(exception) || !lease.Connection.IsUsable;
                if (lost)
                {
                    lease.MarkBroken();
                }

                if (lost && idempotent && attempt == 0 && Volatile.Read(ref _disposed) == 0)
                {
                    SftpLog.RetryingAfterConnectionLoss(_logger, operation);
                    continue;
                }

                throw SftpErrors.Map(exception, operation, item);
            }
            finally
            {
                lease.Dispose();
            }
        }
    }

    private async Task<SftpLease> AcquireAsync(ConnectedState state, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await state.Pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0 || _state != state)
        {
            ThrowIfDisposed();
            throw new StorageException(StorageErrorKind.Offline, $"{operation}: the connection was replaced while the request was waiting.");
        }
    }

    // ------------------------------------------------------------------------------------ items

    /// <summary>The state of an item, following a symbolic link to its target; <c>null</c> when nothing exists at the path.</summary>
    private async Task<StorageItem?> StatAsync(SftpConnection connection, ConnectedState state, ItemId id, CancellationToken cancellationToken)
    {
        string path = RemotePath.ToServer(state.Root, id);
        SftpFileAttributes? attributes = await TryLStatAsync(connection, path, cancellationToken).ConfigureAwait(false);
        if (attributes is null)
        {
            return null;
        }

        StoragePath storagePath = id.ToPath();
        ItemId? parent = storagePath.IsRoot ? null : storagePath.Parent.ToItemId();
        string name = storagePath.Name;
        if (attributes.IsSymbolicLink)
        {
            ResolvedLink? link = await ResolveLinkAsync(connection, state, path, cancellationToken).ConfigureAwait(false);
            return ToItem(id, name, parent, attributes, link);
        }

        return ToItem(id, name, parent, attributes, null);
    }

    /// <summary>The attributes of exactly this path (a link itself, not its target); <c>null</c> when nothing is there.</summary>
    internal static async Task<SftpFileAttributes?> TryLStatAsync(SftpConnection connection, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.Raw.LStatAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.IsNotFound(exception))
        {
            return null;
        }
    }

    /// <summary>
    /// Follows a symbolic link: the server resolves the path, and the resolved path is read. <c>null</c> when
    /// the link's target does not exist or cannot be read (a broken link).
    /// </summary>
    private async Task<ResolvedLink?> ResolveLinkAsync(SftpConnection connection, ConnectedState state, string path, CancellationToken cancellationToken)
    {
        try
        {
            ISftpFile target = await connection.Client.GetAsync(path, cancellationToken).ConfigureAwait(false);
            if (target.Attributes.IsSymbolicLink)
            {
                SftpLog.LinkUnresolved(_logger, path, null);
                return null;
            }

            string resolved = RemotePath.Normalize(target.FullName);
            return new ResolvedLink(target.Attributes, resolved, RemotePath.ToItemId(state.Root, resolved));
        }
        catch (Exception exception) when (SftpErrors.StatusOf(exception) is StatusCode.NoSuchFile or StatusCode.PermissionDenied or StatusCode.Failure)
        {
            SftpLog.LinkUnresolved(_logger, path, exception);
            return null;
        }
    }

    private static StorageItem ToItem(ItemId id, string name, ItemId? parent, SftpFileAttributes attributes, ResolvedLink? link)
    {
        SftpFileAttributes effective = link?.Attributes ?? attributes;
        ItemKind kind;
        ItemFlags flags = ItemFlags.None;
        long? size = null;
        int mode = Mode(effective);
        if (attributes.IsSymbolicLink && link is null)
        {
            kind = ItemKind.Link;
            flags |= ItemFlags.BrokenLink;
        }
        else if (effective.IsDirectory)
        {
            kind = ItemKind.Folder;
        }
        else if (effective.IsRegularFile || (mode & 0xFFF) == 0)
        {
            kind = ItemKind.File;
            size = effective.Size >= 0 ? effective.Size : null;
        }
        else
        {
            kind = ItemKind.File;
            flags |= ItemFlags.Special;
            size = 0;
        }

        if ((mode & 0x1FF) != 0 && (mode & 0x92) == 0 && kind != ItemKind.Link)
        {
            flags |= ItemFlags.ReadOnly;
        }

        return new StorageItem
        {
            Id = id,
            ParentId = parent,
            Name = name,
            Kind = kind,
            Size = size,
            ModifiedUtc = Time(effective.LastWriteTimeUtc),
            AccessedUtc = Time(effective.LastAccessTimeUtc),
            Flags = flags,
            LinkTarget = link?.Path,
            TargetId = link?.TargetId,
            Unix = new UnixFileInfo
            {
                Permissions = (mode & 0xFFF) == 0 && !effective.IsDirectory && !effective.IsRegularFile ? null : mode & 0xFFF,
                Owner = effective.UserId.ToString(CultureInfo.InvariantCulture),
                Group = effective.GroupId.ToString(CultureInfo.InvariantCulture),
            },
        };
    }

    /// <summary>The permission bits (lower 12 bits of the mode) as the server reported them.</summary>
    internal static int Mode(SftpFileAttributes attributes)
    {
        int mode = 0;
        if (attributes.IsUIDBitSet)
        {
            mode |= 0x800;
        }

        if (attributes.IsGroupIDBitSet)
        {
            mode |= 0x400;
        }

        if (attributes.IsStickyBitSet)
        {
            mode |= 0x200;
        }

        if (attributes.OwnerCanRead)
        {
            mode |= 0x100;
        }

        if (attributes.OwnerCanWrite)
        {
            mode |= 0x80;
        }

        if (attributes.OwnerCanExecute)
        {
            mode |= 0x40;
        }

        if (attributes.GroupCanRead)
        {
            mode |= 0x20;
        }

        if (attributes.GroupCanWrite)
        {
            mode |= 0x10;
        }

        if (attributes.GroupCanExecute)
        {
            mode |= 0x8;
        }

        if (attributes.OthersCanRead)
        {
            mode |= 0x4;
        }

        if (attributes.OthersCanWrite)
        {
            mode |= 0x2;
        }

        if (attributes.OthersCanExecute)
        {
            mode |= 0x1;
        }

        return mode;
    }

    private static DateTimeOffset? Time(DateTime value)
    {
        if (value == DateTime.MinValue || value == DateTime.MaxValue)
        {
            return null;
        }

        return new DateTimeOffset(DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Utc));
    }

    private static SpaceInfo ToSpace(SftpFileSystemInformation information)
    {
        ulong block = information.BlockSize > 0 ? information.BlockSize : information.FileSystemBlockSize;
        if (block == 0 || information.TotalBlocks == 0)
        {
            return SpaceInfo.Unknown;
        }

        long? total = Multiply(information.TotalBlocks, block);
        long? free = Multiply(information.AvailableBlocks, block);
        long? used = information.TotalBlocks >= information.FreeBlocks ? Multiply(information.TotalBlocks - information.FreeBlocks, block) : null;
        return new SpaceInfo(total, used, free);
    }

    private static long? Multiply(ulong blocks, ulong size)
    {
        if (blocks == 0)
        {
            return 0;
        }

        return size > (ulong)long.MaxValue / blocks ? long.MaxValue : (long)(blocks * size);
    }

    private static ItemId ChildId(ItemId folder, string name) => folder.ToPath().Child(name).ToItemId();

    private static bool IsOwnHandle(ItemId id) => id.Value.StartsWith('/');

    private async Task<string?> FindActualNameAsync(SftpConnection connection, ConnectedState state, ItemId folder, string name, CancellationToken cancellationToken)
    {
        string folderPath = RemotePath.ToServer(state.Root, folder);
        byte[] handle = await connection.Raw.OpenDirectoryAsync(folderPath, cancellationToken).ConfigureAwait(false);
        string? match = null;
        try
        {
            while (true)
            {
                KeyValuePair<string, SftpFileAttributes>[] batch = await connection.Raw.ReadDirectoryAsync(handle, cancellationToken).ConfigureAwait(false);
                if (batch.Length == 0)
                {
                    break;
                }

                foreach (KeyValuePair<string, SftpFileAttributes> entry in batch)
                {
                    if (string.Equals(entry.Key, name, StringComparison.Ordinal))
                    {
                        return entry.Key;
                    }

                    if (match is null && string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase))
                    {
                        match = entry.Key;
                    }
                }
            }
        }
        finally
        {
            await CloseQuietlyAsync(connection, handle).ConfigureAwait(false);
        }

        return match;
    }

    /// <summary>Closes a remote handle; a failure is logged, not reported (the handle dies with the connection).</summary>
    private async Task CloseQuietlyAsync(SftpConnection connection, byte[] handle)
    {
        using var limit = new CancellationTokenSource(SftpDefaults.CleanupTimeout);
        try
        {
            await connection.Raw.CloseAsync(handle, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SftpLog.CloseFailed(_logger, exception);
            if (SftpErrors.IsConnectionLoss(exception))
            {
                connection.MarkBroken();
            }
        }
    }

    /// <summary>A symbolic link followed to its target.</summary>
    private sealed record ResolvedLink(SftpFileAttributes Attributes, string Path, ItemId? TargetId);

    /// <summary>Names of the SFTP extensions the provider uses.</summary>
    private static class Extensions
    {
        public const string PosixRename = "posix-rename@openssh.com";
        public const string StatVfs = "statvfs@openssh.com";
    }

    /// <summary>Everything that belongs to one successful connect.</summary>
    private sealed class ConnectedState : IAsyncDisposable
    {
        private int _posixRename;

        public required SftpConnectionPool Pool { get; init; }

        public required SftpCommandRunner Commands { get; init; }

        public required SftpSettings Settings { get; init; }

        /// <summary>The server path of the drive's root folder.</summary>
        public required string Root { get; init; }

        public required bool CaseSensitive { get; init; }

        public required bool WindowsServer { get; init; }

        public required bool StatVfs { get; init; }

        public required ProviderInfo Info { get; init; }

        /// <summary>Whether the posix-rename extension is usable; cleared when the server turns out not to have it.</summary>
        public bool PosixRename
        {
            get => Volatile.Read(ref _posixRename) != 0;
            set => Volatile.Write(ref _posixRename, value ? 1 : 0);
        }

        public async ValueTask DisposeAsync()
        {
            await Commands.DisposeAsync().ConfigureAwait(false);
            await Pool.DisposeAsync().ConfigureAwait(false);
        }
    }
}

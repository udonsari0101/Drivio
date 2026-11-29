using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Core.Policy;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.ServiceBridge;
using Drivio.Service.Security;
using Drivio.Shell;
using Drivio.Vfs;

namespace Drivio.Service.Drives;

/// <summary>What a <see cref="IWorkspaceEngineFactory"/> gets to build one owner's engine.</summary>
/// <param name="OwnerSid">The owner.</param>
/// <param name="OwnerAccountName">The owner's account name without domain.</param>
/// <param name="Paths">The workspace's path layout.</param>
/// <param name="DriveStore">The owner's drive store (the service's view of it).</param>
/// <param name="Secrets">The owner's secret store, protected for the machine.</param>
/// <param name="SettingsStore">The owner's settings store.</param>
public sealed record WorkspaceEngineRequest(
    string OwnerSid, string OwnerAccountName, IAppPaths Paths, IDriveStore DriveStore, ISecretStore Secrets, ISettingsStore SettingsStore);

/// <summary>Builds the engine that runs one owner's public drives.</summary>
public interface IWorkspaceEngineFactory
{
    /// <summary>Builds and starts the engine.</summary>
    /// <param name="request">The owner and the stores.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The engine; the caller disposes it.</returns>
    ValueTask<IDrivioEngine> CreateAsync(WorkspaceEngineRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The real factory: <see cref="ServiceEngineComposition"/> with the service's shared mounter and power relay,
/// and the File Explorer integration of the owner's drives (<see cref="ShellIntegration"/>): every volume serves
/// the marker file, and each served drive has a shell pipe that the owner - whose File Explorer runs in the
/// owner's logon session, not in the service's - may open (<see cref="ShellChannelOptions.AdditionalPipeUsers"/>, CR-132).
/// </summary>
public sealed class EngineWorkspaceFactory : IWorkspaceEngineFactory
{
    private readonly ILoggerFactory _loggers;
    private readonly TimeProvider _time;
    private readonly IVolumeMounter _mounter;
    private readonly ServicePowerRelay _power;
    private readonly IProviderRegistry? _providers;
    private readonly IVirtualVolumeFactory? _volumes;
    private readonly IMachinePolicySource? _machinePolicySource;
    private readonly IServiceCacheFolderGuard _cacheFolderGuard;
    private readonly bool _shellIntegration;

    /// <summary>Creates the factory.</summary>
    /// <param name="loggers">The logger factory.</param>
    /// <param name="time">The clock.</param>
    /// <param name="mounter">The service's mounter, shared by every owner's engine.</param>
    /// <param name="power">The relay of sleep and resume.</param>
    /// <param name="providers">The provider registry; <see langword="null"/> for every provider of this build.</param>
    /// <param name="volumes">The file-system factory; <see langword="null"/> for the virtual file system of this build.</param>
    /// <param name="shellIntegration">True (the default) to serve the File Explorer integration of the owner's drives.</param>
    /// <param name="machinePolicySource">The shared machine policy source; <see langword="null"/> uses the secured machine policy file.</param>
    /// <param name="cacheFolderGuard">Rechecks the service cache root at each volume operation.</param>
    public EngineWorkspaceFactory(
        ILoggerFactory loggers,
        TimeProvider time,
        IVolumeMounter mounter,
        ServicePowerRelay power,
        IProviderRegistry? providers = null,
        IVirtualVolumeFactory? volumes = null,
        bool shellIntegration = true,
        IMachinePolicySource? machinePolicySource = null,
        IServiceCacheFolderGuard? cacheFolderGuard = null)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(mounter);
        ArgumentNullException.ThrowIfNull(power);
        _loggers = loggers;
        _time = time;
        _mounter = mounter;
        _power = power;
        _providers = providers;
        _volumes = volumes;
        _machinePolicySource = machinePolicySource;
        _cacheFolderGuard = cacheFolderGuard ?? new SecureServiceCacheFolderGuard();
        _shellIntegration = shellIntegration;
    }

    /// <inheritdoc />
    public async ValueTask<IDrivioEngine> CreateAsync(WorkspaceEngineRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        int sessionId;
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
        {
            sessionId = process.SessionId;
        }

        ShellMarkerSource? markers = _shellIntegration ? new ShellMarkerSource() : null;
        IVirtualVolumeFactory? volumes = markers is null
            ? _volumes
            : new ShellVolumeFactory(_volumes ?? new VfsVolumeFactory(_loggers, _time), markers);
        volumes = new GuardedServiceVolumeFactory(volumes ?? new VfsVolumeFactory(_loggers, _time), _cacheFolderGuard);
        IDrivioEngine engine = await ServiceEngineComposition.CreateAsync(new ServiceEngineOptions
        {
            Paths = request.Paths,
            LoggerFactory = _loggers,
            TimeProvider = _time,
            OwnerSid = request.OwnerSid,
            OwnerAccountName = request.OwnerAccountName,
            DriveStore = request.DriveStore,
            Secrets = request.Secrets,
            SettingsStore = request.SettingsStore,
            Mounter = _mounter,
            Providers = _providers,
            VolumeFactory = volumes,
            MachinePolicySource = _machinePolicySource,
            Power = _power,
            ServiceSessionId = sessionId,
        }, cancellationToken).ConfigureAwait(false);
        if (markers is null)
        {
            return engine;
        }

        try
        {
            return ShellIntegration.Attach(engine, ShellOptionsFor(request.OwnerSid, markers));
        }
        catch
        {
            await engine.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>How the shell pipes of one owner's drives are served: by the service's user, open to the owner as well.</summary>
    /// <param name="ownerSid">The owner's security identifier.</param>
    /// <param name="markers">The marker source handed to the owner's volumes.</param>
    /// <returns>The options.</returns>
    internal ShellChannelOptions ShellOptionsFor(string ownerSid, ShellMarkerSource markers) => new()
    {
        LoggerFactory = _loggers,
        TimeProvider = _time,
        Markers = markers,
        AdditionalPipeUsers = [ownerSid],
    };
}

/// <summary>What the service records about the owner of a workspace.</summary>
internal sealed record OwnerRecord
{
    public required string OwnerSid { get; init; }

    public required string AccountName { get; init; }

    public DateTimeOffset RegisteredUtc { get; init; }
}

/// <summary>The JSON contract of <see cref="OwnerRecord"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(OwnerRecord))]
internal sealed partial class OwnerRecordContext : JsonSerializerContext
{
}

/// <summary>
/// One owner's public drives inside the service: the owner's engine with its stores. Created when the owner
/// registers the first public drive or hands over settings; loaded again at every service start.
/// </summary>
public sealed class OwnerWorkspace : IAsyncDisposable
{
    private readonly IReadOnlyList<object> _owned;
    private int _disposed;

    internal OwnerWorkspace(
        string ownerSid, string accountName, IAppPaths paths, IDrivioEngine engine, WorkspaceDriveStore drives, ISecretStore secrets, IReadOnlyList<object> owned)
    {
        OwnerSid = ownerSid;
        AccountName = accountName;
        Paths = paths;
        Engine = engine;
        Drives = drives;
        Secrets = secrets;
        _owned = owned;
    }

    /// <summary>The owner (security identifier in text form).</summary>
    public string OwnerSid { get; }

    /// <summary>The owner's account name without domain.</summary>
    public string AccountName { get; }

    /// <summary>The workspace's paths.</summary>
    public IAppPaths Paths { get; }

    /// <summary>The engine of the owner's public drives.</summary>
    public IDrivioEngine Engine { get; }

    /// <summary>The engine's view of the owner's drive store.</summary>
    public WorkspaceDriveStore Drives { get; }

    /// <summary>The owner's secrets.</summary>
    public ISecretStore Secrets { get; }

    /// <summary>The owner's settings as in force in the owner's engine.</summary>
    public AppSettings Settings => Engine.Settings.Current;

    /// <summary>Creates the workspace: folders, owner record, stores and engine.</summary>
    /// <param name="layout">The service's data layout.</param>
    /// <param name="ownerSid">The owner.</param>
    /// <param name="accountName">The owner's account name; <see langword="null"/> to read it from the owner record.</param>
    /// <param name="protector">The protection of the secret files.</param>
    /// <param name="factory">The engine factory.</param>
    /// <param name="loggers">The logger factory.</param>
    /// <param name="time">The clock.</param>
    /// <param name="cancellationToken">Cancels the creation.</param>
    /// <returns>The workspace; its engine has been started.</returns>
    internal static async Task<OwnerWorkspace> OpenAsync(
        ServiceDataLayout layout,
        string ownerSid,
        string? accountName,
        Storage.ISecretProtector protector,
        IWorkspaceEngineFactory factory,
        ILoggerFactory loggers,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        AppPaths paths = layout.GetWorkspacePaths(ownerSid);

        // The folders inherit the descriptor of the data root (operating system and administrators only).
        Directory.CreateDirectory(paths.DataRoot);
        Directory.CreateDirectory(paths.ConfigDirectory);
        Directory.CreateDirectory(paths.SecretsDirectory);
        Directory.CreateDirectory(paths.DefaultCacheRoot);
        Directory.CreateDirectory(paths.RuntimeDirectory);
        string recordFile = Path.Combine(paths.DataRoot, ServiceDataLayout.OwnerFileName);
        OwnerRecord record = await ReadOrWriteRecordAsync(recordFile, ownerSid, accountName, time, cancellationToken).ConfigureAwait(false);

        var owned = new List<object>();
        var driveStore = new Drivio.Engine.Stores.JsonDriveStore(paths, loggers);
        owned.Add(driveStore);
        var settingsStore = new Drivio.Engine.Stores.JsonSettingsStore(paths, loggers);
        owned.Add(settingsStore);
        var view = new WorkspaceDriveStore(driveStore);
        var secrets = new Storage.MachineSecretStore(paths, protector, loggers.CreateLogger<Storage.MachineSecretStore>());

        IDrivioEngine engine;
        try
        {
            engine = await factory.CreateAsync(
                new WorkspaceEngineRequest(record.OwnerSid, record.AccountName, paths, view, secrets, settingsStore), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach (IDisposable disposable in owned.OfType<IDisposable>())
            {
                disposable.Dispose();
            }

            throw;
        }

        return new OwnerWorkspace(record.OwnerSid, record.AccountName, paths, engine, view, secrets, owned);
    }

    /// <summary>Stops the engine: pending uploads are saved within the allowance, drives are unmounted.</summary>
    /// <param name="reason">Why the service stops.</param>
    /// <param name="flushAllowance">The longest wait for pending uploads.</param>
    /// <param name="cancellationToken">Cancels the wait for uploads.</param>
    /// <returns>The engine's answer.</returns>
    public async ValueTask<ShutdownResult> StopAsync(ShutdownReason reason, TimeSpan flushAllowance, CancellationToken cancellationToken) =>
        await Engine.Lifetime.ShutdownAsync(
            new ShutdownRequest { Reason = reason, PendingUploads = PendingUploadHandling.Wait, FlushTimeout = flushAllowance, Force = true },
            null,
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Engine.DisposeAsync().ConfigureAwait(false);
        foreach (object part in _owned)
        {
            switch (part)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    private static async Task<OwnerRecord> ReadOrWriteRecordAsync(
        string file, string ownerSid, string? accountName, TimeProvider time, CancellationToken cancellationToken)
    {
        OwnerRecord? existing = null;
        if (File.Exists(file))
        {
            try
            {
                await using FileStream stream = File.OpenRead(file);
                existing = await JsonSerializer.DeserializeAsync(stream, OwnerRecordContext.Default.OwnerRecord, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                existing = null;
            }
        }

        if (existing is not null && string.Equals(existing.OwnerSid, ownerSid, StringComparison.OrdinalIgnoreCase)
            && (accountName is null || string.Equals(existing.AccountName, accountName, StringComparison.Ordinal)))
        {
            return existing;
        }

        var record = new OwnerRecord
        {
            OwnerSid = ownerSid,
            AccountName = accountName ?? existing?.AccountName ?? AccountNames.Resolve(ownerSid),
            RegisteredUtc = existing?.RegisteredUtc ?? time.GetUtcNow(),
        };

        string temporary = file + AppPathLayout.TemporarySuffix;
        await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(record, OwnerRecordContext.Default.OwnerRecord), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, file, overwrite: true);
        return record;
    }
}

/// <summary>Turns security identifiers into account names.</summary>
public static class AccountNames
{
    /// <summary>The account name of a security identifier, without domain.</summary>
    /// <param name="sid">The security identifier in text form.</param>
    /// <returns>The name; the identifier itself when it cannot be translated.</returns>
    public static string Resolve(string sid)
    {
        ArgumentException.ThrowIfNullOrEmpty(sid);
        try
        {
            string account = new System.Security.Principal.SecurityIdentifier(sid).Translate(typeof(System.Security.Principal.NTAccount)).Value;
            int separator = account.LastIndexOf('\\');
            return separator >= 0 ? account[(separator + 1)..] : account;
        }
        catch (Exception exception) when (exception is System.Security.Principal.IdentityNotMappedException or SystemException)
        {
            return sid;
        }
    }
}

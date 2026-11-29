using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Ipc.Client;

namespace Drivio.App.Engine;

/// <summary>
/// The drive form's remote lists while the engine cannot be reached (SVC-005): the entries of a remote-choice
/// field, the folders of the folder browser and a pasted folder link, answered in this process with the
/// provider packages of this build and the credentials typed into the form. The pipe client asks it only when
/// a call fails because the engine is unavailable (<see cref="EngineClientOptions.OfflineDraftQueries"/>).
/// </summary>
/// <remarks>
/// <para><b>What it can use.</b> Only what the window has: the draft with its typed secrets, kept in memory for
/// the call and dropped afterwards; the last settings document the window received (application
/// registrations by their identifiers, the application's proxy without its password). Secrets stored in the
/// engine never come back to the window, so a draft that relies on a stored token or a stored registration
/// secret fails here as the provider reports it (for example "sign-in required"), and the form shows that
/// error as it shows the engine's. Nothing can ask the user: the queries carry no prompt.</para>
/// <para><b>Threading.</b> Thread-safe; every call is independent. The provider registry is built at the first
/// call.</para>
/// </remarks>
internal sealed class OfflineDraftQueries : IOfflineDraftQueries
{
    private readonly Lazy<IProviderRegistry> _registry;
    private readonly Func<AppSettings> _settings;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly string _userAgent;

    /// <summary>Creates the queries.</summary>
    /// <param name="registry">Creates the provider registry at the first call (normally <c>AllProviders.CreateRegistry</c>).</param>
    /// <param name="settings">The settings document in force as far as the window knows; called at every query.</param>
    /// <param name="loggerFactory">Logging; nothing typed into the form is logged.</param>
    /// <param name="productVersion">The product version, for the providers' user agent.</param>
    /// <param name="time">The clock; <see langword="null"/> for the system clock.</param>
    public OfflineDraftQueries(Func<IProviderRegistry> registry, Func<AppSettings> settings, ILoggerFactory loggerFactory, string productVersion, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        _registry = new Lazy<IProviderRegistry>(registry, LazyThreadSafetyMode.ExecutionAndPublication);
        _settings = settings;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<OfflineDraftQueries>();
        _time = time ?? TimeProvider.System;
        _userAgent = "Drivio/" + productVersion;
    }

    /// <inheritdoc />
    public ValueTask<EngineResult<RemoteChoiceList>> ListChoicesAsync(DriveDraft draft, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fieldKey);
        return RunAsync(draft, "choices", (factory, context) => factory.ListChoicesAsync(context, fieldKey, request, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<EngineResult<RemoteFolderPage>> BrowseFoldersAsync(DriveDraft draft, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(request);
        return RunAsync(draft, "folders", (factory, context) => factory.BrowseAsync(context, request, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<EngineResult<RemoteFolderLink>> ResolveFolderLinkAsync(DriveDraft draft, string fieldKey, string link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fieldKey);
        ArgumentNullException.ThrowIfNull(link);
        return RunAsync(draft, "folder link", (factory, context) => factory.ResolveFolderLinkAsync(context, fieldKey, link, cancellationToken), cancellationToken);
    }

    /// <summary>The host a draft connects to, for the bypass rules of the application's proxy (as the engine reads it).</summary>
    /// <param name="definition">The draft's definition.</param>
    /// <returns>The host; <see langword="null"/> when the draft names none.</returns>
    internal static string? GetTargetHost(DriveDefinition definition)
    {
        if (definition.GetSetting(FieldKeys.Host) is { } host)
        {
            return host;
        }

        return definition.GetSetting(FieldKeys.Endpoint) is { } endpoint && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            ? uri.Host
            : null;
    }

    private async ValueTask<EngineResult<T>> RunAsync<T>(
        DriveDraft draft, string what, Func<IProviderFactory, ProviderContext, Task<T>> request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DriveDefinition definition = DriveDefinitionNormalizer.Normalize(draft.Definition);
        if (definition.Network.ProxyMode is DriveProxyMode.WireGuard or DriveProxyMode.VpnGateway
            || DriveNetworkRoutes.IsAuthenticatedTunnel(definition.Network.ProxyMode))
        {
            return EngineResult<T>.Failure(EngineError.FromStorage(
                StorageException.Offline("the Drivio engine is required for this VPN route").ToError(), definition.Id));
        }

        IProviderRegistry registry = _registry.Value;
        ProviderDescriptor? descriptor = StorageCatalog.Find(definition.StorageKey) ?? registry.FindDescriptor(definition.StorageKey);
        if (descriptor is null)
        {
            return EngineResult<T>.Failure(EngineError.Create(EngineErrorKind.UnknownStorage, "The storage kind is not in this build's catalogue.", definition.Id));
        }

        if (registry.FindFactoryFor(definition.StorageKey) is not { } factory)
        {
            return EngineResult<T>.Failure(EngineError.Create(EngineErrorKind.StorageNotImplemented, "This build has no provider for the storage kind.", definition.Id));
        }

        AppSettings settings = _settings() ?? AppSettings.Default;
        var secrets = new TypedSecrets(draft.Secrets);
        var context = new ProviderContext
        {
            DriveId = definition.Id,
            Descriptor = descriptor,
            Settings = definition.Settings,
            Secrets = secrets,
            LoggerFactory = _loggerFactory,
            Proxy = DriveRuntimeMapper.ResolveProxy(definition, settings, applicationSecrets: null, secrets, effective: null, GetTargetHost(definition)),
            Timeouts = ProviderTimeouts.Interactive,
            UserAgent = _userAgent,
            Application = DriveRuntimeMapper.ResolveApplication(descriptor, settings, secrets: null),
            Prompt = null,
            LearnedSettings = null,
            ReadOnly = definition.Behavior.ReadOnly,
            Clock = _time,
            AddressOrder = DriveRuntimeMapper.GetAddressOrder(definition),
        };

        _logger.LogInformation("The engine is unavailable: the drive form's {What} of a {Family} drive are loaded in this process.", what, descriptor.Family);
        try
        {
            return EngineResult<T>.Success(await request(factory, context).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return EngineResult<T>.Failure(EngineError.Create(EngineErrorKind.Cancelled, "Cancelled.", definition.Id));
        }
        catch (StorageException exception)
        {
            _logger.LogInformation("The drive form's {What} could not be loaded in this process: {Kind}.", what, exception.Kind);
            return EngineResult<T>.Failure(EngineError.FromStorage(exception.ToError(), definition.Id));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The drive form's {What} could not be loaded in this process.", what);
            return EngineResult<T>.Failure(EngineError.FromException(exception, definition.Id));
        }
    }

    /// <summary>The secrets typed into the form, in memory for one call; what a provider writes (a rotated token) stays here and is dropped.</summary>
    private sealed class TypedSecrets : ISecretAccessor
    {
        private readonly ConcurrentDictionary<string, string?> _values = new(StringComparer.Ordinal);

        public TypedSecrets(DriveSecrets typed)
        {
            foreach (KeyValuePair<string, string?> pair in typed.Values)
            {
                _values[pair.Key] = string.IsNullOrEmpty(pair.Value) ? null : pair.Value;
            }
        }

        public string? Get(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            return _values.TryGetValue(key, out string? value) ? value : null;
        }

        public void Set(string key, string? value)
        {
            ArgumentNullException.ThrowIfNull(key);
            _values[key] = string.IsNullOrEmpty(value) ? null : value;
        }
    }
}

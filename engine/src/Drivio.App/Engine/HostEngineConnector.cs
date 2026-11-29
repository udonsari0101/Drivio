using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.App.Hosting;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Ipc.Client;
using Drivio.Providers;

namespace Drivio.App.Engine;

/// <summary>
/// The per-user background engine, reached through the control pipe. When the pipe is absent the client starts
/// <c>Drivio.Host.exe</c> (next to this executable, or in the development output tree) with the same instance
/// and data root, and restores a lost connection by itself.
/// </summary>
internal sealed class HostEngineConnector : IEngineConnector
{
    private readonly AppEnvironment _environment;
    private readonly AppCommandLine _commandLine;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EngineClientInfo _client;

    /// <summary>Creates the connector.</summary>
    /// <param name="environment">The process environment.</param>
    /// <param name="commandLine">The command line (pipe, instance, data root).</param>
    /// <param name="loggerFactory">Logging.</param>
    /// <param name="client">What the client tells the engine about itself.</param>
    public HostEngineConnector(AppEnvironment environment, AppCommandLine commandLine, ILoggerFactory loggerFactory, EngineClientInfo client)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(client);
        _environment = environment;
        _commandLine = commandLine;
        _loggerFactory = loggerFactory;
        _client = client;
    }

    /// <inheritdoc />
    public EngineSourceKind Kind => EngineSourceKind.Host;

    /// <summary>Finds the engine executable: next to this one, or in the development output tree (<c>bin\Drivio.Host\&lt;configuration&gt;</c>).</summary>
    /// <param name="baseDirectory">The folder of this executable.</param>
    /// <returns>The path, or <see langword="null"/> when no engine executable was found.</returns>
    public static string? FindHostExecutable(string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        string beside = Path.Combine(baseDirectory, "Drivio.Host.exe");
        if (File.Exists(beside))
        {
            return beside;
        }

        // Development: <artifacts>\bin\Drivio.App\<configuration>\ next to <artifacts>\bin\Drivio.Host\<configuration>\.
        DirectoryInfo current = new(Path.TrimEndingDirectorySeparator(baseDirectory));
        if (current.Parent?.Parent is { } bin)
        {
            string development = Path.Combine(bin.FullName, "Drivio.Host", current.Name, "Drivio.Host.exe");
            if (File.Exists(development))
            {
                return development;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async ValueTask<IDrivioEngine> ConnectAsync(CancellationToken cancellationToken)
    {
        // SVC-005: while the engine cannot be reached, the drive form's remote lists are answered in this process.
        var settings = new SettingsHolder();
        EngineClientOptions options = CreateOptions(withLauncher: true) with
        {
            OfflineDraftQueries = new OfflineDraftQueries(
                AllProviders.CreateRegistry, settings.Read, _loggerFactory, _environment.ProductVersion),
        };
        if (options.HostLauncher is null)
        {
            _loggerFactory.CreateLogger<HostEngineConnector>().LogWarning("No engine executable was found; the client waits for a running engine.");
        }

        EngineClient client = await EngineClient.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        settings.Source = client.Settings;
        return client;
    }

    /// <summary>Stops an engine of another protocol version so that one of this version can start.</summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns><see langword="true"/> when such an engine stopped.</returns>
    public async ValueTask<bool> ReplaceIncompatibleEngineAsync(CancellationToken cancellationToken)
    {
        ShutdownResult? result = await EngineClient.ShutdownEngineOfOtherVersionAsync(
            CreateOptions(withLauncher: false),
            new ShutdownRequest { Reason = ShutdownReason.Restart, PendingUploads = PendingUploadHandling.Wait },
            cancellationToken).ConfigureAwait(false);
        return result?.HasStopped == true;
    }

    /// <summary>The settings document the client last received, for the offline queries; the defaults before the first connection.</summary>
    private sealed class SettingsHolder
    {
        private Drivio.Core.Settings.ISettingsService? _source;

        public Drivio.Core.Settings.ISettingsService? Source
        {
            get => Volatile.Read(ref _source);
            set => Volatile.Write(ref _source, value);
        }

        public Drivio.Core.Settings.AppSettings Read() => Source?.Current ?? Drivio.Core.Settings.AppSettings.Default;
    }

    private EngineClientOptions CreateOptions(bool withLauncher)
    {
        string? host = withLauncher ? FindHostExecutable(_environment.BaseDirectory) : null;
        return new EngineClientOptions
        {
            PipeName = _commandLine.Common.PipeName,
            Instance = _environment.Instance,
            Client = _client,
            LoggerFactory = _loggerFactory,
            HostLauncher = host is null
                ? null
                : new ProcessEngineHostLauncher(
                    host,
                    HostCommandLine.ForApp(_commandLine with { Common = _commandLine.Common with { Instance = _environment.Instance } }, _environment.ProcessId),
                    _loggerFactory),
        };
    }
}

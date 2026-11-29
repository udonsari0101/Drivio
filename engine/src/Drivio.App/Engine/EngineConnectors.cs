using Microsoft.Extensions.Logging;
using Drivio.App.Hosting;
using Drivio.Core.Engine;

namespace Drivio.App.Engine;

/// <summary>Obtains the engine the user interface talks to.</summary>
internal interface IEngineConnector
{
    /// <summary>Which engine this connector provides.</summary>
    EngineSourceKind Kind { get; }

    /// <summary>Creates or reaches the engine. The caller attaches to it and owns it.</summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>The engine, not attached yet.</returns>
    /// <exception cref="EngineException">The engine cannot be started or reached (<see cref="Drivio.Core.Drives.EngineErrorKind.EngineUnavailable"/>).</exception>
    ValueTask<IDrivioEngine> ConnectAsync(CancellationToken cancellationToken);

    /// <summary>Stops an engine that refused this window for its protocol version, so that one of this version can start.</summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns><see langword="true"/> when such an engine stopped; <see langword="false"/> when there was none or the source has no such engine.</returns>
    ValueTask<bool> ReplaceIncompatibleEngineAsync(CancellationToken cancellationToken) => ValueTask.FromResult(false);
}

/// <summary>Creates the connector a start plan asks for.</summary>
internal static class EngineConnectorFactory
{
    /// <summary>Creates the connector.</summary>
    /// <param name="kind">The engine source.</param>
    /// <param name="environment">The process environment.</param>
    /// <param name="commandLine">The command line (pipe name, data root).</param>
    /// <param name="loggerFactory">Logging.</param>
    /// <returns>The connector.</returns>
    /// <param name="client">What the client tells the engine about itself.</param>
    public static IEngineConnector Create(
        EngineSourceKind kind,
        AppEnvironment environment,
        Drivio.Core.Hosting.AppCommandLine commandLine,
        ILoggerFactory loggerFactory,
        EngineClientInfo client) => kind switch
    {
        EngineSourceKind.Fake => new FakeEngineConnector(environment.BaseDirectory, loggerFactory),
        EngineSourceKind.InProcess => new InProcessEngineConnector(environment, loggerFactory),
        _ => new HostEngineConnector(environment, commandLine, loggerFactory, client),
    };
}

/// <summary>The in-memory fake engine of the test kit (development and tests).</summary>
/// <param name="directory">The folder that holds the kit's assembly.</param>
/// <param name="loggerFactory">Logging.</param>
internal sealed class FakeEngineConnector(string directory, ILoggerFactory loggerFactory) : IEngineConnector
{
    /// <inheritdoc />
    public EngineSourceKind Kind => EngineSourceKind.Fake;

    /// <inheritdoc />
    public ValueTask<IDrivioEngine> ConnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(FakeEngineLoader.Create(directory, loggerFactory));
    }
}

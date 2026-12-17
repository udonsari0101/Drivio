using Microsoft.Extensions.Logging;
using Drivio.App.Hosting;
using Drivio.Core.Engine;
using Drivio.Engine;
using Drivio.Shell;

namespace Drivio.App.Engine;

/// <summary>
/// An engine hosted in this process (<c>--engine inproc</c>), built exactly as the background process builds
/// it: through the hosting hook of the Explorer integration (<see cref="ShellIntegration.CreateEngineAsync"/>),
/// so that the drives of a development run carry their marker files and serve their shell pipes too. The
/// in-process engine never attaches to the machine-wide service.
/// </summary>
/// <param name="environment">The process environment (paths).</param>
/// <param name="loggerFactory">Logging; the engine logs into the window's log.</param>
internal sealed class InProcessEngineConnector(AppEnvironment environment, ILoggerFactory loggerFactory) : IEngineConnector
{
    /// <inheritdoc />
    public EngineSourceKind Kind => EngineSourceKind.InProcess;

    /// <inheritdoc />
    public async ValueTask<IDrivioEngine> ConnectAsync(CancellationToken cancellationToken)
    {
        var options = new EngineCompositionOptions
        {
            Paths = environment.Paths,
            LoggerFactory = loggerFactory,
            InProcess = true,
            IsolatedStartup = environment.IsPortable || environment.Instance is not null,
        };

        try
        {
            return environment.IsPortable
                ? await EngineComposition.CreateAsync(options, cancellationToken).ConfigureAwait(false)
                : await ShellIntegration.CreateEngineAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not EngineException)
        {
            throw new EngineException(
                Drivio.Core.Drives.EngineError.Create(Drivio.Core.Drives.EngineErrorKind.EngineUnavailable, "The in-process engine could not be created."),
                exception);
        }
    }
}

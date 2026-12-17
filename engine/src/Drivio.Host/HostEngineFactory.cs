using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Engine;

namespace Drivio.Host;

/// <summary>What the engine of the process is built from.</summary>
/// <param name="Paths">The paths of the user (or of the data root given with <c>--data-root</c>).</param>
/// <param name="LoggerFactory">The process's logger factory.</param>
/// <param name="CommandLine">The process's command line.</param>
/// <param name="TimeProvider">The clock.</param>
/// <param name="IsPortable">Whether the engine uses an independent portable installation.</param>
internal sealed record HostEngineContext(IAppPaths Paths, ILoggerFactory LoggerFactory, HostCommandLine CommandLine,
    TimeProvider TimeProvider, bool IsPortable = false);

/// <summary>Builds the engine the process serves.</summary>
/// <param name="context">What it is built from.</param>
/// <param name="cancellationToken">Cancels the build.</param>
/// <returns>The engine; the process owns and disposes it.</returns>
internal delegate ValueTask<IDrivioEngine> HostEngineFactory(HostEngineContext context, CancellationToken cancellationToken);

/// <summary>The engine sources of the process.</summary>
internal static class HostEngineFactories
{
    /// <summary>
    /// The environment variable that names a test bootstrap: <c>&lt;assembly path&gt;|&lt;type name&gt;</c>. The type
    /// has a public static method <c>CreateEngineAsync(IAppPaths, ILoggerFactory, CancellationToken)</c> returning
    /// <c>ValueTask&lt;IDrivioEngine&gt;</c>. Honoured only for a named instance (<c>--instance</c>), which
    /// installed products never use.
    /// </summary>
    public const string TestBootstrapVariable = "DRIVIO_HOST_TEST_BOOTSTRAP";

    /// <summary>The engine of this build (<see cref="EngineComposition.CreateAsync"/> through the hook of the Explorer integration), honouring <c>--no-autoconnect</c>.</summary>
    public static HostEngineFactory Default { get; } = (context, cancellationToken) =>
        context.IsPortable
            ? EngineComposition.CreateAsync(OptionsFor(context), cancellationToken)
            : Drivio.Shell.ShellIntegration.CreateEngineAsync(OptionsFor(context), cancellationToken);

    /// <summary>The composition options of the engine of this build for a run of the process.</summary>
    /// <param name="context">What the engine is built from.</param>
    /// <returns>The options: the paths, logging and clock of the run, a background engine, and <c>--no-autoconnect</c>.</returns>
    internal static EngineCompositionOptions OptionsFor(HostEngineContext context) => new()
    {
        Paths = context.Paths,
        LoggerFactory = context.LoggerFactory,
        TimeProvider = context.TimeProvider,
        InProcess = false,
        NoAutoConnect = context.CommandLine.NoAutoConnect,
        IsolatedStartup = context.IsPortable || context.CommandLine.Common.Instance is not null,
        AttachToMachineService = !context.IsPortable,
    };

    /// <summary>Chooses the engine source for a command line: a test bootstrap when one is named and allowed, otherwise <see cref="Default"/>.</summary>
    /// <param name="commandLine">The command line.</param>
    /// <param name="bootstrap">The value of <see cref="TestBootstrapVariable"/>; <see langword="null"/> when unset.</param>
    /// <returns>The factory and, for a bootstrap, its description for the log.</returns>
    public static (HostEngineFactory Factory, string? Bootstrap) Select(HostCommandLine commandLine, string? bootstrap)
    {
        if (string.IsNullOrWhiteSpace(bootstrap) || commandLine.Common.Instance is null)
        {
            return (Default, null);
        }

        return (FromBootstrap(bootstrap), bootstrap);
    }

    private static HostEngineFactory FromBootstrap(string bootstrap)
    {
        string[] parts = bootstrap.Split('|', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !Path.IsPathFullyQualified(parts[0]))
        {
            return (_, _) => throw new InvalidOperationException("The test bootstrap must be '<absolute assembly path>|<type name>'.");
        }

        string assemblyPath = parts[0];
        string typeName = parts[1];
        return async (context, cancellationToken) =>
        {
            string directory = Path.GetDirectoryName(assemblyPath)!;
            AssemblyLoadContext.Default.Resolving += (loadContext, name) =>
            {
                string candidate = Path.Combine(directory, name.Name + ".dll");
                return File.Exists(candidate) ? loadContext.LoadFromAssemblyPath(candidate) : null;
            };

            Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
            Type type = assembly.GetType(typeName, throwOnError: true)!;
            MethodInfo create = type.GetMethod("CreateEngineAsync", BindingFlags.Public | BindingFlags.Static, [typeof(IAppPaths), typeof(ILoggerFactory), typeof(CancellationToken)])
                ?? throw new InvalidOperationException("The test bootstrap has no CreateEngineAsync(IAppPaths, ILoggerFactory, CancellationToken).");
            var engine = (ValueTask<IDrivioEngine>)create.Invoke(null, [context.Paths, context.LoggerFactory, cancellationToken])!;
            return await engine.ConfigureAwait(false);
        };
    }
}

using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Engine;

namespace Drivio.Shell;

/// <summary>
/// The hosting hook of the Explorer integration: builds the engine with the shell channel. Called by the
/// background process (<c>Drivio.Host</c>) and by the in-process engine of the application in place of
/// <see cref="EngineComposition.CreateAsync"/>.
/// </summary>
/// <remarks>
/// <para>The engine is built exactly as <see cref="EngineComposition.CreateAsync"/> builds it, with one
/// difference: its volumes carry the marker source of the integration
/// (<see cref="EngineCompositionOptions.ShellMarkerSource"/>), so that every folder of a served drive answers
/// the marker file. Then the shell pipes of the engine's drives
/// are served (<see cref="ShellChannelHost"/>) until the returned engine is disposed; disposing it stops the
/// pipes first and then disposes the engine.</para>
/// </remarks>
public static class ShellIntegration
{
    /// <summary>Builds the engine with the Explorer integration; see the type remarks.</summary>
    /// <param name="options">The parts and the paths of the engine, as for <see cref="EngineComposition.CreateAsync"/>; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the composition.</param>
    /// <returns>The engine. The caller owns it and disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public static async ValueTask<IDrivioEngine> CreateEngineAsync(EngineCompositionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var markers = new ShellMarkerSource();
        TimeProvider time = options.TimeProvider ?? TimeProvider.System;
        IDrivioEngine engine = await EngineComposition.CreateAsync(
            options with { ShellMarkerSource = markers },
            cancellationToken).ConfigureAwait(false);
        return Attach(engine, new ShellChannelOptions { LoggerFactory = options.LoggerFactory, TimeProvider = time, Markers = markers });
    }

    /// <summary>
    /// Serves the shell channel of an engine that was built elsewhere and returns an engine that stops the
    /// channel when it is disposed. The engine's volumes must have been given <see cref="ShellChannelOptions.Markers"/>
    /// (through <see cref="ShellVolumeFactory"/>); otherwise the pipes listen but no folder carries a marker.
    /// </summary>
    /// <param name="engine">The engine; must not be <see langword="null"/>. The returned engine owns it.</param>
    /// <param name="options">How to serve; must not be <see langword="null"/>.</param>
    /// <returns>The engine with the channel.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static IDrivioEngine Attach(IDrivioEngine engine, ShellChannelOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ShellChannelHost host = ShellChannelHost.Start(engine, options);
        return new ShellIntegratedEngine(engine, host);
    }

    /// <summary>The engine together with its shell channel.</summary>
    private sealed class ShellIntegratedEngine(IDrivioEngine inner, ShellChannelHost host) : IDrivioEngine
    {
        private int _disposed;

        public IEngineLifetime Lifetime => inner.Lifetime;

        public IDriveManager Drives => inner.Drives;

        public IEngineSettingsService Settings => inner.Settings;

        public IAppLockService Lock => inner.Lock;

        public IConfigTransferService Transfer => inner.Transfer;

        public IActivityService Activity => inner.Activity;

        public INotificationSource Notifications => inner.Notifications;

        public IInteractionBroker Interactions => inner.Interactions;

        public ICacheMaintenance Cache => inner.Cache;

        public IDriveItemService Items => inner.Items;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

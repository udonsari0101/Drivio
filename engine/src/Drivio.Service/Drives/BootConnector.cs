using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;

namespace Drivio.Service.Drives;

/// <summary>The time limits of the connections at boot.</summary>
public sealed record BootConnectOptions
{
    /// <summary>How long the service waits for a network before it tries the drives anyway. Default 2 minutes.</summary>
    public TimeSpan NetworkWait { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How often the network is looked at while waiting. Default 2 seconds.</summary>
    public TimeSpan NetworkPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How many drives are connected at the same time. Default 4.</summary>
    public int Parallelism { get; init; } = 4;

    /// <summary>
    /// The pauses before the further attempts of a drive whose connect failed for a reason that may pass
    /// (network not ready, server not reachable yet). Default 5, 15, 30 and 60 seconds; after the last one
    /// the drive is left to the engine's own reconnect policy.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
}

/// <summary>What the boot connection found out about the machine.</summary>
public interface IBootConditions
{
    /// <summary>True when the machine has a usable network.</summary>
    bool IsNetworkAvailable();
}

/// <summary>The machine's network interfaces.</summary>
public sealed class SystemBootConditions : IBootConditions
{
    /// <inheritdoc />
    public bool IsNetworkAvailable() => NetworkInterface.GetIsNetworkAvailable();
}

/// <summary>The outcome of the connections at boot.</summary>
/// <param name="Candidates">Drives marked for boot whose owner allows boot connections.</param>
/// <param name="Connected">Of those, the drives that are connected.</param>
/// <param name="Failed">The drives that could not be connected, with the last error.</param>
public sealed record BootConnectReport(int Candidates, int Connected, IReadOnlyList<(Guid DriveId, EngineError Error)> Failed);

/// <summary>
/// Connects the public drives marked "connect at boot" when the service starts, before anybody signs in:
/// drives of owners who did not switch boot connections off (<c>ConnectPublicDrivesAtBoot</c>), without a
/// user (a drive that needs a sign-in goes to "sign-in required" and waits for its owner), after the network
/// came up or the wait for it ran out, several at a time, retrying failures that may pass.
/// </summary>
public sealed class BootConnector
{
    private readonly WorkspaceRegistry _registry;
    private readonly IBootConditions _conditions;
    private readonly BootConnectOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    /// <summary>Creates the connector.</summary>
    /// <param name="registry">The workspaces.</param>
    /// <param name="conditions">The machine's conditions.</param>
    /// <param name="options">The limits; <see langword="null"/> for the defaults.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public BootConnector(WorkspaceRegistry registry, IBootConditions conditions, BootConnectOptions? options, TimeProvider time, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(conditions);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _conditions = conditions;
        _options = options ?? new BootConnectOptions();
        _time = time;
        _logger = logger;
    }

    /// <summary>Tells whether a drive is connected at boot.</summary>
    /// <param name="stored">The drive as stored.</param>
    /// <param name="ownerAllowsBootConnections">The owner's master switch.</param>
    /// <returns><see langword="true"/> for a public drive marked "connect at boot" of an owner who allows it.</returns>
    public static bool IsBootCandidate(DriveDefinition stored, bool ownerAllowsBootConnections)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return ownerAllowsBootConnections && stored.Behavior.ConnectAtBoot && stored.Mount.Scope == MountScope.Public;
    }

    /// <summary>Connects the drives marked for boot.</summary>
    /// <param name="cancellationToken">Cancels the waiting and the retries (the service stops).</param>
    /// <returns>What happened.</returns>
    public async Task<BootConnectReport> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<HostedDrive> drives = await _registry.ListDrivesAsync(cancellationToken).ConfigureAwait(false);
        List<HostedDrive> candidates = [.. drives
            .Where(drive => IsBootCandidate(drive.StoredDefinition, drive.Workspace.Settings.Service.ConnectPublicDrivesAtBoot))
            .OrderBy(drive => drive.Snapshot.Definition.Order)];
        if (candidates.Count == 0)
        {
            _logger.LogInformation("No public drive is to be connected at boot.");
            return new BootConnectReport(0, 0, []);
        }

        await WaitForNetworkAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Connecting {Count} public drives at boot.", candidates.Count);

        var failures = new System.Collections.Concurrent.ConcurrentBag<(Guid, EngineError)>();
        int connected = 0;
        using var limiter = new SemaphoreSlim(Math.Max(1, _options.Parallelism));
        await Task.WhenAll(candidates.Select(async drive =>
        {
            await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EngineError? error = await ConnectWithRetriesAsync(drive, cancellationToken).ConfigureAwait(false);
                if (error is null)
                {
                    Interlocked.Increment(ref connected);
                }
                else
                {
                    failures.Add((drive.Snapshot.Definition.Id, error));
                }
            }
            finally
            {
                limiter.Release();
            }
        })).ConfigureAwait(false);

        _logger.LogInformation("Boot connections finished: {Connected} of {Count} drives connected.", connected, candidates.Count);
        return new BootConnectReport(candidates.Count, connected, [.. failures]);
    }

    private async Task WaitForNetworkAsync(CancellationToken cancellationToken)
    {
        long started = _time.GetTimestamp();
        bool logged = false;
        while (!_conditions.IsNetworkAvailable())
        {
            if (_time.GetElapsedTime(started) >= _options.NetworkWait)
            {
                _logger.LogWarning("No network after {Seconds} seconds; the boot connections are tried anyway.", (int)_options.NetworkWait.TotalSeconds);
                return;
            }

            if (!logged)
            {
                _logger.LogInformation("Waiting for the network before connecting public drives.");
                logged = true;
            }

            await Task.Delay(_options.NetworkPollInterval, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<EngineError?> ConnectWithRetriesAsync(HostedDrive drive, CancellationToken cancellationToken)
    {
        Guid id = drive.Snapshot.Definition.Id;
        var options = new DriveConnectOptions
        {
            Interactive = false,
            Origin = DriveCommandOrigin.Automatic,
            OpenFileManager = false,
            WaitForCompletion = true,
        };

        EngineError? last = null;
        for (int attempt = 0; attempt <= _options.RetryDelays.Count; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(_options.RetryDelays[attempt - 1], _time, cancellationToken).ConfigureAwait(false);
            }

            DriveSnapshot? current = await drive.Workspace.Engine.Drives.GetDriveAsync(id, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return EngineError.Create(EngineErrorKind.DriveNotFound, "The drive was removed during the boot connections.", id);
            }

            if (current.Status.State == DriveState.Connected)
            {
                return null;
            }

            DriveOperationResult result = await drive.Workspace.Engine.Drives.ConnectAsync(id, options, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return null;
            }

            last = result.Error!;
            if (!last.IsTransient)
            {
                _logger.LogWarning("A public drive could not be connected at boot: {Kind}.", last.Kind);
                return last;
            }

            _logger.LogInformation("A public drive could not be connected at boot yet ({Kind}); attempt {Attempt}.", last.Kind, attempt + 1);
        }

        return last;
    }
}

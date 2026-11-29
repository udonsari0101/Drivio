using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Drivio.Ipc.Transport;
using Drivio.Shell.Dispatch;

namespace Drivio.Shell.Pipes;

/// <summary>
/// The shell pipe of one drive: listens on the drive's pipe name for the current Windows user (and the further
/// users of <see cref="ShellChannelOptions.AdditionalPipeUsers"/>) only, accepts
/// up to the configured number of connections at the same time, and serves each with a
/// <see cref="ShellConnection"/>. Stopping gives running requests a grace period - so that a disconnect asked
/// for through the pipe itself still gets its answer - and then cancels what is left.
/// </summary>
internal sealed class ShellPipeServer : IAsyncDisposable
{
    private readonly IShellDrive _drive;
    private readonly ShellChannelOptions _options;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _accepting = new();
    private readonly CancellationTokenSource _hardStop = new();
    private readonly SemaphoreSlim _slots;
    private readonly object _gate = new();
    private readonly HashSet<ShellConnection> _connections = [];
    private readonly PipeSecurity _security;
    private readonly List<Task> _connectionTasks = [];
    private NamedPipeServerStream? _listening;
    private Task _acceptLoop = Task.CompletedTask;
    private int _stopped;

    private ShellPipeServer(IShellDrive drive, string pipeName, ShellChannelOptions options, ILogger logger)
    {
        _drive = drive;
        PipeName = pipeName;
        _options = options;
        _logger = logger;
        _slots = new SemaphoreSlim(Math.Max(1, options.MaxConnectionsPerDrive));
        _security = CreateSecurity(options);
    }

    /// <summary>The pipe name without the pipe prefix.</summary>
    public string PipeName { get; }

    /// <summary>Creates the first listening instance of the pipe and starts accepting.</summary>
    /// <param name="drive">The drive.</param>
    /// <param name="pipeName">The pipe name.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The listening server.</returns>
    /// <exception cref="UnauthorizedAccessException">A pipe of that name exists and belongs to somebody else.</exception>
    /// <exception cref="IOException">The pipe could not be created.</exception>
    public static ShellPipeServer Start(IShellDrive drive, string pipeName, ShellChannelOptions options, ILogger logger)
    {
        var server = new ShellPipeServer(drive, pipeName, options, logger);
        // The first instance is created here so that a failure is reported to the caller, and so that the pipe
        // exists before the drive's marker announces it.
        server._listening = IpcPipeSecurity.CreateServerInstance(pipeName, server._security);
        server._acceptLoop = Task.Run(server.AcceptLoopAsync);
        return server;
    }

    /// <summary>The descriptor of the drive's pipe: the host's user, and the further users the options name.</summary>
    /// <param name="options">The options.</param>
    /// <returns>The descriptor.</returns>
    /// <exception cref="ArgumentException">An entry of <see cref="ShellChannelOptions.AdditionalPipeUsers"/> is not a security identifier.</exception>
    internal static PipeSecurity CreateSecurity(ShellChannelOptions options)
    {
        var users = new List<SecurityIdentifier>(options.AdditionalPipeUsers.Count);
        foreach (string sid in options.AdditionalPipeUsers)
        {
            users.Add(new SecurityIdentifier(sid));
        }

        return IpcPipeSecurity.CreateCurrentUserAnd(users);
    }

    /// <summary>Stops listening, lets running requests finish within the grace period, then closes every connection.</summary>
    /// <returns>A task that completes when nothing of the pipe is left.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        await _accepting.CancelAsync().ConfigureAwait(false);
        await _acceptLoop.ConfigureAwait(false);

        // The grace period is real time whatever clock the options carry: it bounds how long a stop can take.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (HasActiveRequests() && waited.Elapsed < _options.StopGrace)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25)).ConfigureAwait(false);
        }

        await _hardStop.CancelAsync().ConfigureAwait(false);
        Task[] remaining;
        lock (_gate)
        {
            foreach (ShellConnection connection in _connections)
            {
                connection.Abort();
            }

            remaining = [.. _connectionTasks];
        }

        await Task.WhenAll(remaining).ConfigureAwait(false);
        _accepting.Dispose();
        _hardStop.Dispose();
        _slots.Dispose();
    }

    private bool HasActiveRequests()
    {
        lock (_gate)
        {
            foreach (ShellConnection connection in _connections)
            {
                if (connection.ActiveRequests > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private async Task AcceptLoopAsync()
    {
        CancellationToken stopping = _accepting.Token;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await _slots.WaitAsync(stopping).ConfigureAwait(false);
                bool slotHanded = false;
                try
                {
                    NamedPipeServerStream pipe = _listening ?? IpcPipeSecurity.CreateServerInstance(PipeName, _security);
                    _listening = null;
                    try
                    {
                        await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    }
                    catch
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    var connection = new ShellConnection(pipe, _drive, _options, _logger, _hardStop.Token);
                    lock (_gate)
                    {
                        _connections.Add(connection);
                        _connectionTasks.RemoveAll(task => task.IsCompleted);
                        _connectionTasks.Add(RunConnectionAsync(connection));
                    }

                    slotHanded = true;
                }
                catch (IOException exception)
                {
                    // A client that connected and vanished at once, or a pipe instance that could not be
                    // created right now: log, breathe, and listen again.
                    ShellLog.AcceptFailed(_logger, _drive.DriveId, exception);
                    await Task.Delay(TimeSpan.FromMilliseconds(50), stopping).ConfigureAwait(false);
                }
                finally
                {
                    if (!slotHanded)
                    {
                        _slots.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or ObjectDisposedException)
        {
            ShellLog.PipeLost(_logger, _drive.DriveId, exception);
        }
        finally
        {
            if (_listening is { } unused)
            {
                _listening = null;
                await unused.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task RunConnectionAsync(ShellConnection connection)
    {
        try
        {
            await Task.Yield();
            await connection.RunAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShellLog.ConnectionFailed(_logger, _drive.DriveId, exception);
        }
        finally
        {
            lock (_gate)
            {
                _connections.Remove(connection);
            }

            try
            {
                _slots.Release();
            }
            catch (ObjectDisposedException)
            {
                // The server is gone.
            }
        }
    }
}

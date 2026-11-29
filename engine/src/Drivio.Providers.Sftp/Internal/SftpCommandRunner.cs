using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>The outcome of a command run on the server.</summary>
/// <param name="ExitStatus">The command's exit status; <c>null</c> when the server reported none.</param>
/// <param name="Error">What the command wrote to its error output, trimmed.</param>
internal sealed record CommandResult(int? ExitStatus, string? Error)
{
    /// <summary>Whether the command succeeded.</summary>
    public bool Succeeded => ExitStatus == 0;
}

/// <summary>
/// Runs POSIX shell commands on the server over a separate SSH channel, for operations SFTP lacks (server-side
/// copy, moves across file systems). Whether the server allows command execution is learned on first use; a
/// server that refuses, has no such commands, or needs the user to sign in again is not asked again.
/// </summary>
internal sealed class SftpCommandRunner : IAsyncDisposable
{
    private const string ProbeText = "drivio-command-probe";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly SftpConnector _connector;
    private readonly Encoding _encoding;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SshClient? _client;
    private IReadOnlyList<IDisposable>? _owned;
    private volatile string? _unavailable;
    private volatile bool _probed;
    private int _disposed;

    public SftpCommandRunner(SftpConnector connector, Encoding encoding, bool windowsServer, ILogger logger)
    {
        _connector = connector;
        _encoding = encoding;
        _logger = logger;
        if (windowsServer)
        {
            _unavailable = "the server runs Windows";
        }
    }

    /// <summary>Whether commands may be tried.</summary>
    public bool IsAvailable => _unavailable is null && !_connector.RequiresInteraction && Volatile.Read(ref _disposed) == 0;

    /// <summary>Quotes a value for a POSIX shell: single quotes, each embedded quote closed, escaped and reopened.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Runs a command and returns its outcome; <c>null</c> when commands cannot be run on this server (the
    /// caller then does the work through SFTP).
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled; the server is asked to end the command.</exception>
    public async Task<CommandResult?> RunAsync(string commandText, string operation, CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            return null;
        }

        SshClient? client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        if (!_probed && !await ProbeAsync(client, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        using SshCommand command = client.CreateCommand(commandText, _encoding);
        try
        {
            await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (SftpErrors.IsConnectionLoss(exception))
        {
            await ResetClientAsync().ConfigureAwait(false);
            SftpLog.CommandFailed(_logger, operation, null);
            return null;
        }
        catch (SshException exception)
        {
            Disable("the server refuses to run commands", exception);
            return null;
        }

        int? status = command.ExitStatus;
        if (status is null || status == SftpDefaults.CommandNotFound)
        {
            Disable(status is null ? "the server reported no exit status" : "the command is not available on the server", null);
            return null;
        }

        string? error = command.Error?.Trim();
        if (status != 0)
        {
            SftpLog.CommandFailed(_logger, operation, status);
        }

        return new CommandResult(status, string.IsNullOrEmpty(error) ? null : error);
    }

    /// <summary>
    /// Records that commands do not do what they should on this server (for example a command the server
    /// reported as successful left no result), so that they are not tried again.
    /// </summary>
    public void MarkUnavailable(string reason) => Disable(reason, null);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseClientAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs <c>echo</c> once, within a short time limit, before the first real command: a server that refuses
    /// commands without saying so (some keep the request open), that has no POSIX shell, or that forces every
    /// command to be its SFTP server, is found out here instead of in the middle of a copy.
    /// </summary>
    private async Task<bool> ProbeAsync(SshClient client, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ProbeTimeout);
        using SshCommand probe = client.CreateCommand("echo " + ProbeText, _encoding);
        try
        {
            await probe.ExecuteAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await ResetClientAsync().ConfigureAwait(false);
            Disable("the server does not answer commands", exception);
            return false;
        }

        if (probe.ExitStatus != 0 || probe.Result?.Contains(ProbeText, StringComparison.Ordinal) != true)
        {
            Disable("the server does not run shell commands", null);
            return false;
        }

        _probed = true;
        return true;
    }

    private async Task<SshClient?> GetClientAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            if (_client is { IsConnected: true } existing)
            {
                return existing;
            }

            await CloseClientAsync().ConfigureAwait(false);
            try
            {
                (SshClient client, IReadOnlyList<IDisposable> owned) = await _connector.ConnectCommandClientAsync(cancellationToken).ConfigureAwait(false);
                _client = client;
                _owned = owned;
                return client;
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.InteractionRequired or StorageErrorKind.AuthenticationRequired
                or StorageErrorKind.UntrustedServer or StorageErrorKind.NotSupported)
            {
                Disable("a second connection cannot be opened without the user", exception);
                return null;
            }
            catch (StorageException exception)
            {
                // Unreachable just now: the caller does the work through SFTP this time.
                SftpLog.CommandConnectionFailed(_logger, exception.Kind, exception);
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ResetClientAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseClientAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CloseClientAsync()
    {
        SshClient? client = _client;
        IReadOnlyList<IDisposable>? owned = _owned;
        _client = null;
        _owned = null;
        if (client is not null)
        {
            await _connector.DisposeClientAsync(client).ConfigureAwait(false);
        }

        if (owned is not null)
        {
            foreach (IDisposable disposable in owned)
            {
                disposable.Dispose();
            }
        }
    }

    private void Disable(string reason, Exception? exception)
    {
        if (_unavailable is null)
        {
            _unavailable = reason;
            SftpLog.CommandsUnavailable(_logger, reason);
            if (exception is not null)
            {
                SftpLog.CommandRefused(_logger, exception);
            }
        }
    }
}

using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// One authenticated SSH connection with its SFTP subsystem. Carries any number of concurrent requests; the
/// pool counts how many transfers use it.
/// </summary>
internal sealed class SftpConnection : IAsyncDisposable
{
    private readonly IReadOnlyList<IDisposable> _ownedAuthentication;
    private readonly ILogger _logger;
    private int _disposed;
    private int _broken;

    public SftpConnection(
        SftpClient client,
        SftpRawSession raw,
        SftpEndpoint endpoint,
        string? serverSoftware,
        IReadOnlyList<IDisposable> ownedAuthentication,
        ILogger logger,
        long createdTimestamp)
    {
        Client = client;
        Raw = raw;
        Endpoint = endpoint;
        ServerSoftware = serverSoftware;
        HomeDirectory = RemotePath.Normalize(client.WorkingDirectory);
        ProtocolVersion = client.ProtocolVersion;
        _ownedAuthentication = ownedAuthentication;
        _logger = logger;
        LastUsedTimestamp = createdTimestamp;
    }

    /// <summary>The library client; its public members are used for reading file content and resolving links.</summary>
    public SftpClient Client { get; }

    /// <summary>The request layer for exact-path requests.</summary>
    public SftpRawSession Raw { get; }

    /// <summary>The address the connection was made to.</summary>
    public SftpEndpoint Endpoint { get; }

    /// <summary>The software version the server announced, for example <c>OpenSSH_9.6</c>.</summary>
    public string? ServerSoftware { get; }

    /// <summary>The account's home directory as the server resolved it at sign-in.</summary>
    public string HomeDirectory { get; }

    /// <summary>The negotiated SFTP protocol version.</summary>
    public int ProtocolVersion { get; }

    /// <summary>Transfers currently using the connection; maintained by the pool under its lock.</summary>
    public int Active { get; set; }

    /// <summary>When the connection was last released (a <see cref="TimeProvider"/> timestamp); maintained by the pool.</summary>
    public long LastUsedTimestamp { get; set; }

    /// <summary>Whether the connection can still carry requests.</summary>
    public bool IsUsable => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _broken) == 0 && Client.IsConnected;

    /// <summary>Marks the connection as lost; the pool closes it when the last transfer releases it.</summary>
    public void MarkBroken() => Interlocked.Exchange(ref _broken, 1);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            // Closing sends the disconnect message and waits for the library's receive thread: off the pool.
            await Blocking.RunAsync(Client.Dispose, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Closing a connection that is already gone may fail in many ways; the connection is unusable
            // either way, and the failure is recorded.
            SftpLog.CloseFailed(_logger, exception);
        }
        finally
        {
            foreach (IDisposable owned in _ownedAuthentication)
            {
                owned.Dispose();
            }
        }
    }
}

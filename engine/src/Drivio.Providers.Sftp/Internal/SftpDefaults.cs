namespace Drivio.Providers.Sftp.Internal;

/// <summary>The provider's own constants (checklist section 15: values the reference does not reveal).</summary>
internal static class SftpDefaults
{
    /// <summary>The SSH port.</summary>
    public const int Port = 22;

    /// <summary>
    /// Connections per drive: one SSH connection carries several requests at once, a few connections carry
    /// the parallel ranged reads of the file system (four per file, eight per drive) without one slow
    /// transfer holding up the others.
    /// </summary>
    public const int MaxConnections = 4;

    /// <summary>Concurrent transfers a connection takes before the pool opens another connection.</summary>
    public const int TransfersPerConnection = 2;

    /// <summary>How long an additional connection may stay unused before it is closed.</summary>
    public static readonly TimeSpan IdleConnectionLifetime = TimeSpan.FromMinutes(2);

    /// <summary>How often idle connections are looked for.</summary>
    public static readonly TimeSpan IdleSweepInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long the pool does not try to grow after the server refused an additional connection.</summary>
    public static readonly TimeSpan GrowthBackoff = TimeSpan.FromMinutes(1);

    /// <summary>Upper bound of a listing page.</summary>
    public const int MaxListPageSize = 1000;

    /// <summary>Page size when the caller asks for none.</summary>
    public const int DefaultListPageSize = 500;

    /// <summary>Links of one listing batch resolved at the same time.</summary>
    public const int LinkResolutionParallelism = 8;

    /// <summary>Payload of one write request (the channel's packet size may lower it).</summary>
    public const int WriteChunkSize = 32 * 1024;

    /// <summary>Write requests in flight per upload.</summary>
    public const int WritesInFlight = 16;

    /// <summary>The part size upload sessions recommend.</summary>
    public const long PreferredPartSize = 8L << 20;

    /// <summary>Concurrent entries of a recursive delete or copy.</summary>
    public const int TreeParallelism = 8;

    /// <summary>Shortest pause between two progress reports.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long cleaning up after a failed or cancelled transfer may take.</summary>
    public static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Passphrase prompts before the sign-in fails.</summary>
    public const int PassphraseAttempts = 3;

    /// <summary>Exit status of a shell for "command not found".</summary>
    public const int CommandNotFound = 127;
}

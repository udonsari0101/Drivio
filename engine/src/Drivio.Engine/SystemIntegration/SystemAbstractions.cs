namespace Drivio.Engine.Runtime;

/// <summary>Tells whether the machine has a usable network and when that may have changed.</summary>
/// <remarks>
/// The probe is local: it looks at the machine's own network interfaces and never contacts a server, so that
/// the product talks to nothing but the storage the user configured.
/// </remarks>
internal interface INetworkMonitor : IDisposable
{
    /// <summary>Raised on an arbitrary thread when the network availability or the addresses changed.</summary>
    event EventHandler? NetworkChanged;

    /// <summary>Probes the network. Never throws; returns quickly.</summary>
    bool IsNetworkAvailable();

    /// <summary>
    /// Returns the operating system's internet-access hint, or null when it cannot tell. This is a hint only:
    /// the provider's own health check decides whether its configured endpoint actually answers. Local-only
    /// access must not prevent a LAN drive from reconnecting.
    /// </summary>
    bool? IsInternetAvailable() => null;
}

/// <summary>The two power transitions the engine reacts to.</summary>
internal enum PowerTransition
{
    /// <summary>The machine is about to sleep or hibernate.</summary>
    Suspending = 0,

    /// <summary>The machine woke up again.</summary>
    Resumed = 1,
}

/// <summary>Reports sleep and resume.</summary>
internal interface IPowerEventSource : IDisposable
{
    /// <summary>Raised on an arbitrary thread.</summary>
    event EventHandler<PowerTransition>? PowerChanged;
}

/// <summary>Opens folders in the file manager of the user's session.</summary>
internal interface IFileManagerLauncher
{
    /// <summary>Opens a folder, or the parent of an item with the item selected.</summary>
    /// <param name="path">The full Windows path.</param>
    /// <param name="select">True to open the parent and select the item.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>False when the file manager cannot be reached from this process.</returns>
    ValueTask<bool> OpenAsync(string path, bool select, CancellationToken cancellationToken);
}

/// <summary>Facts about the process and the Windows account the engine runs as.</summary>
internal interface IProcessEnvironment
{
    /// <summary>The engine's process id.</summary>
    int ProcessId { get; }

    /// <summary>The Windows session the engine runs in.</summary>
    int SessionId { get; }

    /// <summary>The account name of the Windows user without domain.</summary>
    string UserName { get; }

    /// <summary>The security identifier of the Windows user, or <see langword="null"/>.</summary>
    string? UserSid { get; }

    /// <summary>True when the engine runs with administrator rights.</summary>
    bool IsElevated { get; }

    /// <summary>The network name a letter of another network provider points at, or <see langword="null"/>.</summary>
    string? GetRemotePath(char letter);

    /// <summary>Tells whether a process id belongs to a running process.</summary>
    bool IsProcessAlive(int processId);

    /// <summary>Working set, managed heap, threads and handles of the engine process.</summary>
    (long WorkingSet, long ManagedMemory, int Threads, int Handles) GetResourceFigures();
}

using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Testing.Storage;

namespace Drivio.Testing.Engine;

/// <summary>How a <see cref="FakeDrivioEngine"/> behaves: its pace, its machine, and what it starts with.</summary>
public sealed record FakeEngineOptions
{
    /// <summary>The clock for every time stamp, delay, retry and time-out; <see langword="null"/> for the system clock. Tests pass a clock they move by hand.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>Receives the failures of event handlers, which the engine otherwise ignores. <see langword="null"/> for none.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>The pause between two steps of a connect, a disconnect or a shutdown (every stage change waits this long). Default none: operations complete at once, but every step is still announced.</summary>
    public TimeSpan StepDelay { get; init; }

    /// <summary>
    /// How long pending uploads take to save before a disconnect or an exit: <see cref="TimeSpan.Zero"/> (the
    /// default) saves them at once, <see cref="Timeout.InfiniteTimeSpan"/> never - the engine then waits for
    /// the user's decision (<see cref="IActivityService.ResolveSavingAsync"/>) or a cancel.
    /// </summary>
    public TimeSpan SaveDuration { get; init; }

    /// <summary>The time a browser sign-in takes once its page was opened. Default none.</summary>
    public TimeSpan BrowserSignInDuration { get; init; }

    /// <summary>The shape of every drive's in-memory storage. Default <see cref="InMemoryPersonality.Full"/>.</summary>
    public InMemoryPersonality Personality { get; init; } = InMemoryPersonality.Full;

    /// <summary>The drives stored when the engine starts.</summary>
    public IReadOnlyList<DriveDefinition> Drives { get; init; } = [];

    /// <summary>The settings stored when the engine starts; <see langword="null"/> for the defaults.</summary>
    public AppSettings? Settings { get; init; }

    /// <summary>The PIN of the application lock when the engine starts; <see langword="null"/> for none (lock disabled).</summary>
    public string? Pin { get; init; }

    /// <summary>The machine facts the engine reports. Default: a machine on which everything is possible.</summary>
    public MachineFacts Facts { get; init; } = FakeDrivioEngine.CapableMachine;

    /// <summary>True (the default) when the engine is ready at once; false to start in <see cref="EngineReadyState.Starting"/> until <see cref="FakeDrivioEngine.CompleteStartAsync"/>.</summary>
    public bool StartReady { get; init; } = true;

    /// <summary>The largest number of attached clients. Default 8.</summary>
    public int MaxClients { get; init; } = 8;

    /// <summary>The Windows display language reported for "follow Windows". Default <c>en</c>.</summary>
    public string WindowsLanguage { get; init; } = "en";

    /// <summary>The proxy Windows is configured with; <see langword="null"/> for a direct connection.</summary>
    public ProxyEndpoint? SystemProxy { get; init; }

    /// <summary>Whether a proxy check succeeds. Default true.</summary>
    public bool ProxyReachable { get; init; } = true;

    /// <summary>Optional gate before a cached-file list is read. Tests can control when a request returns.</summary>
    public Func<Guid, CancellationToken, ValueTask>? BeforeCacheList { get; init; }

    /// <summary>The browsers the machine has.</summary>
    public IReadOnlyList<InstalledBrowser> Browsers { get; init; } =
    [
        new InstalledBrowser { Id = "default-browser", Name = "Default browser", ExecutablePath = @"C:\Browser\browser.exe", IsSystemDefault = true, SupportsPrivateWindow = true },
    ];

    /// <summary>The answer of every update check.</summary>
    public UpdateCheckResult UpdateCheck { get; init; } = new() { CurrentVersion = FakeDrivioEngine.ProductVersion, IsUpToDate = true, LatestVersion = FakeDrivioEngine.ProductVersion };

    /// <summary>The language files the machine has, by absolute path: the number of texts each supplies; a negative number marks a file that is not a language file.</summary>
    public IReadOnlyDictionary<string, int> LanguageFiles { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Letters that something else holds, with what it is.</summary>
    public IReadOnlyDictionary<char, DriveLetterUse> OccupiedLetters { get; init; } = new Dictionary<char, DriveLetterUse> { ['C'] = DriveLetterUse.LocalDrive };
}

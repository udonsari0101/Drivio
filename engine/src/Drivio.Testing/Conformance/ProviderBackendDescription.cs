using System.Collections.Frozen;
using Drivio.Core.Storage;

namespace Drivio.Testing.Conformance;

/// <summary>
/// Provokes one failure for the conformance suite: arranges whatever the backend needs and makes the call
/// that is expected to fail with a <see cref="StorageException"/> of the scenario's kind. A scenario cleans
/// up after itself (a fault it switched on is switched off again), also when the call did not fail.
/// </summary>
/// <param name="provider">The connected provider under test.</param>
/// <param name="workFolder">An empty folder the scenario may use freely.</param>
/// <param name="cancellationToken">The time limit of the test.</param>
/// <returns>A task that faults with the storage failure.</returns>
public delegate Task ProviderErrorScenario(IStorageProvider provider, StorageItem workFolder, CancellationToken cancellationToken);

/// <summary>
/// What a provider test project tells the <see cref="ProviderConformanceSuite"/> about its backend: what
/// the connected provider is expected to support, and how heavy the heavy tests may be.
/// </summary>
/// <remarks>
/// The capabilities are stated here, independently of what the provider reports, on purpose: a provider
/// that forgot a flag would otherwise skip the tests of that flag and look fine.
/// </remarks>
public sealed record ProviderBackendDescription
{
    /// <summary>The size of the large upload of the shared suite: 100 MiB.</summary>
    public const long DefaultLargeFileSize = 100L << 20;

    /// <summary>The number of entries of the large folder of the shared suite: 5,000.</summary>
    public const int DefaultLargeFolderEntryCount = 5_000;

    /// <summary>The failure kinds every writable provider can raise through the plain seam, and which the suite provokes itself.</summary>
    public static IReadOnlySet<StorageErrorKind> CommonErrorKinds { get; } = new[]
    {
        StorageErrorKind.NotFound,
        StorageErrorKind.AlreadyExists,
        StorageErrorKind.AccessDenied,
        StorageErrorKind.Conflict,
        StorageErrorKind.NotEmpty,
        StorageErrorKind.WrongItemType,
    }.ToFrozenSet();

    /// <summary>The capability flags the connected provider must report.</summary>
    public required ProviderCapabilities Capabilities { get; init; }

    /// <summary>
    /// True (the default) when the provider must report exactly <see cref="Capabilities"/>; false when it
    /// must report at least those (for backends whose abilities vary with the server at hand).
    /// </summary>
    public bool CapabilitiesAreExact { get; init; } = true;

    /// <summary>The size of the large upload in bytes. Default <see cref="DefaultLargeFileSize"/>.</summary>
    public long LargeFileSize { get; init; } = DefaultLargeFileSize;

    /// <summary>The number of entries of the large folder. Default <see cref="DefaultLargeFolderEntryCount"/>.</summary>
    public int LargeFolderEntryCount { get; init; } = DefaultLargeFolderEntryCount;

    /// <summary>
    /// The failure kinds the provider can raise. For each of them the suite needs a scenario - one of its
    /// own or one from <see cref="ProviderConformanceSuite.ConfigureErrorScenarios"/> - and fails without
    /// one; kinds outside this set are skipped visibly when no scenario exists. Default
    /// <see cref="CommonErrorKinds"/>.
    /// </summary>
    public IReadOnlySet<StorageErrorKind> ErrorKinds { get; init; } = CommonErrorKinds;

    /// <summary>The longest one test may take. Default five minutes.</summary>
    public TimeSpan TestTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// True when the suite may empty the trash. Default false: on a real account that would destroy more
    /// than the suite created.
    /// </summary>
    public bool MayEmptyTrash { get; init; }

    /// <summary>
    /// Finds the folder below which the suite creates its work folders, for a store whose root is a synthetic
    /// top level that takes no new children (for example a root that lists the account's areas). Called with
    /// the connected provider and its root; returns a writable folder. <see langword="null"/> (the default)
    /// uses the root itself.
    /// </summary>
    public Func<IStorageProvider, StorageItem, CancellationToken, Task<StorageItem>>? WorkRoot { get; init; }
}

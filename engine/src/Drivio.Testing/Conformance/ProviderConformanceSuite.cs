using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Drivio.Core.Storage;
using Xunit;

namespace Drivio.Testing.Conformance;

/// <summary>
/// The shared provider conformance suite (AT-PROV): one abstract xUnit test class that every provider test
/// project derives from. The derived class supplies a provider for its backend and a description of what
/// that backend supports; the suite runs the same checks against all of them.
/// </summary>
/// <remarks>
/// <para>
/// Each test connects a provider from <see cref="CreateProviderAsync"/>, creates a folder of its own below the
/// provider's root and works only in there; the folder is deleted again when the test ends, by a fresh
/// provider, also when the test failed. A test whose capability the backend lacks is reported as skipped
/// with the reason - never as passed.
/// </para>
/// <para>
/// Covered: connect; list (paging, empty folder, a large folder); stat; ranged read at start, middle and
/// end; upload of 0 bytes, 1 KiB and a large file (through sessions where supported); create folder;
/// rename; move; server-side copy where supported; delete of a file and of a non-empty folder; space and
/// account; modification-time round trips; every <see cref="StorageErrorKind"/> the backend can raise;
/// cancellation of each call; and a check for every feature interface and every optional member.
/// </para>
/// </remarks>
public abstract partial class ProviderConformanceSuite : IAsyncLifetime
{
    private readonly List<IStorageProvider> _providers = [];
    private readonly List<ItemId> _workFolders = [];
    private readonly object _gate = new();
    private CancellationTokenSource? _timeout;
    private ProviderBackendDescription? _backend;
    private int _nameCounter;

    /// <summary>What the backend under test supports. Read once per test.</summary>
    protected abstract ProviderBackendDescription Backend { get; }

    /// <summary>The token that ends the running test after <see cref="ProviderBackendDescription.TestTimeout"/>.</summary>
    protected CancellationToken Cancellation =>
        _timeout?.Token ?? throw new InvalidOperationException("The test has not been initialised yet.");

    /// <summary>The description of the running test's backend.</summary>
    protected ProviderBackendDescription Description =>
        _backend ?? throw new InvalidOperationException("The test has not been initialised yet.");

    /// <summary>
    /// Creates a provider for the backend under test, connected or not (the suite connects it; a connect is
    /// idempotent). Every call gives a new instance on the same remote store; the suite disposes it.
    /// </summary>
    /// <param name="cancellationToken">The time limit of the test.</param>
    /// <returns>The provider.</returns>
    protected abstract ValueTask<IStorageProvider> CreateProviderAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Adds or replaces the scenarios that provoke failures of particular kinds. The suite has scenarios of
    /// its own for the kinds every writable store can raise through the plain seam; a backend that declares
    /// more kinds in <see cref="ProviderBackendDescription.ErrorKinds"/> supplies a scenario for each of
    /// them here (by test-server configuration, by fault injection or by a recorded exchange).
    /// </summary>
    /// <param name="scenarios">The scenarios by kind, pre-filled with the suite's own.</param>
    protected virtual void ConfigureErrorScenarios(IDictionary<StorageErrorKind, ProviderErrorScenario> scenarios)
    {
    }

    /// <inheritdoc />
    public Task InitializeAsync()
    {
        ProviderBackendDescription backend = Backend ?? throw new InvalidOperationException("Backend returned null.");
        _backend = backend;
        _timeout = new CancellationTokenSource(backend.TestTimeout);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        var failures = new List<Exception>();
        ItemId[] folders;
        IStorageProvider[] providers;
        lock (_gate)
        {
            folders = [.. _workFolders];
            providers = [.. _providers];
            _workFolders.Clear();
            _providers.Clear();
        }

        if (folders.Length > 0)
        {
            try
            {
                await DeleteWorkFoldersAsync(folders).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is StorageException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                failures.Add(new InvalidOperationException("The test's work folder could not be deleted: " + exception.Message, exception));
            }
        }

        foreach (IStorageProvider provider in providers)
        {
            try
            {
                await provider.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is StorageException or ObjectDisposedException or InvalidOperationException)
            {
                failures.Add(exception);
            }
        }

        _timeout?.Dispose();
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("Cleaning up after the test failed.", failures);
        }
    }

    // ------------------------------------------------------------------ helpers for tests

    /// <summary>Creates a provider, connects it and keeps it for disposal at the end of the test.</summary>
    /// <returns>The connected provider.</returns>
    protected async Task<IStorageProvider> ConnectProviderAsync()
    {
        IStorageProvider provider = await CreateProviderAsync(Cancellation).ConfigureAwait(false);
        Assert.NotNull(provider);
        lock (_gate)
        {
            _providers.Add(provider);
        }

        await provider.ConnectAsync(Cancellation).ConfigureAwait(false);
        return provider;
    }

    /// <summary>
    /// Connects a provider and creates the test's own empty folder below its root, or below the folder
    /// <see cref="ProviderBackendDescription.WorkRoot"/> names. Skips the test when the backend is read-only:
    /// the suite needs a folder it may change.
    /// </summary>
    /// <returns>The provider, the root and the work folder.</returns>
    protected async Task<ConformanceWorkspace> StartAsync()
    {
        TestSkip.Unless(Description.Capabilities.HasFlag(ProviderCapabilities.Write), "The backend is read-only; the suite needs a folder it may change.");
        IStorageProvider provider = await ConnectProviderAsync().ConfigureAwait(false);
        StorageItem root = await provider.GetRootAsync(Cancellation).ConfigureAwait(false);
        StorageItem parent = Description.WorkRoot is { } workRoot ? await workRoot(provider, root, Cancellation).ConfigureAwait(false) : root;
        StorageItem folder = await provider.CreateFolderAsync(parent.Id, UniqueName("conformance"), Cancellation).ConfigureAwait(false);
        lock (_gate)
        {
            _workFolders.Add(folder.Id);
        }

        return new ConformanceWorkspace(provider, root, folder);
    }

    /// <summary>A name no other test uses: the prefix, a counter and a random part.</summary>
    /// <param name="prefix">Lower-case letters and digits.</param>
    /// <returns>The name.</returns>
    protected string UniqueName(string prefix) =>
        string.Create(CultureInfo.InvariantCulture, $"rmt-{prefix}-{Interlocked.Increment(ref _nameCounter)}-{Guid.NewGuid().ToString("N")[..8]}");

    /// <summary>Skips the test unless the backend has every flag in <paramref name="capabilities"/>.</summary>
    /// <param name="capabilities">The flags the test needs.</param>
    protected void RequireCapability(ProviderCapabilities capabilities) =>
        TestSkip.Unless(
            (Description.Capabilities & capabilities) == capabilities,
            $"The backend does not support {(capabilities & ~Description.Capabilities)}.");

    /// <summary>Uploads bytes as a new child, replacing a file of the same name.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="parent">The folder.</param>
    /// <param name="name">The file name.</param>
    /// <param name="content">The bytes.</param>
    /// <param name="options">Upload options; <see langword="null"/> for the defaults.</param>
    /// <returns>The file as the store reports it.</returns>
    protected async Task<StorageItem> UploadBytesAsync(IStorageProvider provider, ItemId parent, string name, byte[] content, UploadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(content);
        using var stream = new MemoryStream(content, writable: false);
        return await provider.UploadAsync(UploadTarget.NewChild(parent, name), stream, content.LongLength, options, null, Cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads generated content (<see cref="ConformanceContent"/>) of any length: through an upload session
    /// when the length exceeds the one-shot limit or <paramref name="useSession"/> asks for it, else in one call.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <param name="target">Where the content goes.</param>
    /// <param name="length">The length in bytes.</param>
    /// <param name="seed">The content's seed.</param>
    /// <param name="useSession">Force a session (needs <see cref="ProviderCapabilities.UploadSessions"/>).</param>
    /// <returns>The file as the store reports it.</returns>
    protected async Task<StorageItem> UploadGeneratedAsync(IStorageProvider provider, UploadTarget target, long length, int seed, bool useSession = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(target);
        ProviderLimits limits = provider.Info.Limits;
        bool tooLargeForOneCall = limits.MaxSimpleUploadSize is { } maxSimple && length > maxSimple;
        if (useSession || (tooLargeForOneCall && provider.Can(ProviderCapabilities.UploadSessions)))
        {
            IUploadSession session = await provider.BeginUploadAsync(target, length, null, Cancellation).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                long wanted = limits.PreferredPartSize ?? Math.Max(limits.MinPartSize, 1L << 20);
                foreach (UploadPart part in UploadPlan.Create(length, wanted, limits, session.PartSize))
                {
                    using Stream partContent = ConformanceContent.OpenRead(part.Length, seed, part.Offset);
                    await session.WritePartAsync(part.Offset, partContent, part.Length, part.IsLast, null, Cancellation).ConfigureAwait(false);
                }

                Assert.Equal(length, session.CommittedBytes);
                return await session.CompleteAsync(Cancellation).ConfigureAwait(false);
            }
        }

        using Stream content = ConformanceContent.OpenRead(length, seed);
        return await provider.UploadAsync(target, content, length, null, null, Cancellation).ConfigureAwait(false);
    }

    /// <summary>Reads a range of a file into an array.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="file">The file.</param>
    /// <param name="offset">First byte.</param>
    /// <param name="length">Number of bytes; <see langword="null"/> to the end.</param>
    /// <param name="options">Read options.</param>
    /// <returns>The bytes the stream delivered.</returns>
    protected async Task<byte[]> ReadBytesAsync(IStorageProvider provider, ItemId file, long offset = 0, long? length = null, ReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Stream stream = await provider.OpenReadAsync(file, offset, length, options, Cancellation).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, Cancellation).ConfigureAwait(false);
            return buffer.ToArray();
        }
    }

    /// <summary>Reads a whole file and returns its length and SHA-256 digest, without holding it in memory.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="file">The file.</param>
    /// <returns>Length and digest.</returns>
    protected async Task<(long Length, byte[] Hash)> ReadHashAsync(IStorageProvider provider, ItemId file)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Stream stream = await provider.OpenReadAsync(file, 0, null, new ReadOptions { Sequential = true }, Cancellation).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, Cancellation).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }

            return (total, hash.GetHashAndReset());
        }
    }

    /// <summary>Collects every entry of a folder, following all pages.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="folder">The folder.</param>
    /// <param name="options">List options.</param>
    /// <returns>The entries in the order they came.</returns>
    protected async Task<List<StorageItem>> ListAllAsync(IStorageProvider provider, ItemId folder, ListOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var items = new List<StorageItem>();
        await foreach (ItemPage page in provider.ListChildrenAsync(folder, options, Cancellation).ConfigureAwait(false))
        {
            items.AddRange(page.Items);
        }

        return items;
    }

    /// <summary>Runs an action that must fail with a storage failure of one kind.</summary>
    /// <param name="kind">The expected kind.</param>
    /// <param name="action">The action.</param>
    /// <returns>The failure.</returns>
    protected static async Task<StorageException> ExpectFailureAsync(StorageErrorKind kind, Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        StorageException exception = await Assert.ThrowsAnyAsync<StorageException>(action).ConfigureAwait(false);
        Assert.True(exception.Kind == kind, $"Expected a failure of kind {kind}, got {exception.Kind}: {exception.Message}");
        return exception;
    }

    /// <summary>Runs an action that must end with <see cref="OperationCanceledException"/>.</summary>
    /// <param name="action">The action.</param>
    /// <returns>A task.</returns>
    protected static Task ExpectCanceledAsync(Func<Task> action) => Assert.ThrowsAnyAsync<OperationCanceledException>(action);

    /// <summary>Asserts that two times are equal at the backend's timestamp resolution.</summary>
    /// <param name="expected">The time that was written.</param>
    /// <param name="actual">The time the store reports.</param>
    /// <param name="resolution">The resolution.</param>
    protected static void AssertSameTime(DateTimeOffset expected, DateTimeOffset? actual, TimeSpan resolution)
    {
        Assert.NotNull(actual);
        TimeSpan difference = (actual.Value - expected).Duration();
        TimeSpan tolerance = resolution > TimeSpan.Zero ? resolution : TimeSpan.FromTicks(1);
        Assert.True(difference < tolerance, $"Expected {expected:O}, the store reports {actual.Value:O} (resolution {resolution}).");
    }

    private async Task DeleteWorkFoldersAsync(IEnumerable<ItemId> folders)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        IStorageProvider cleaner = await CreateProviderAsync(cleanup.Token).ConfigureAwait(false);
        await using (cleaner.ConfigureAwait(false))
        {
            await cleaner.ConnectAsync(cleanup.Token).ConfigureAwait(false);
            DeleteMode mode = cleaner.Can(ProviderCapabilities.Trash | ProviderCapabilities.PermanentDelete) ? DeleteMode.Permanent : DeleteMode.Default;
            foreach (ItemId folder in folders)
            {
                await cleaner.DeleteAsync(folder, new DeleteOptions { Recursive = true, Mode = mode }, cleanup.Token).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>What a conformance test works with.</summary>
/// <param name="Provider">The connected provider.</param>
/// <param name="Root">The provider's root.</param>
/// <param name="Folder">The test's own empty folder below the root.</param>
public sealed record ConformanceWorkspace(IStorageProvider Provider, StorageItem Root, StorageItem Folder);

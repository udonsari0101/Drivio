using System.Collections.Concurrent;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

/// <summary>
/// An <see cref="IProviderFactory"/> whose providers are in-memory: every drive gets an
/// <see cref="InMemoryStore"/> of its own, kept for the lifetime of the factory, so that a drive finds its
/// content again when it reconnects.
/// </summary>
/// <remarks>
/// Created without arguments the factory serves its own storage kind, <see cref="Descriptor"/>, which is
/// not part of the catalogue (register it with a registry that allows kinds outside the catalogue). Created
/// with a family key of the catalogue it stands in for that family and serves the catalogue's descriptors
/// unchanged - what engine tests use to run a real storage kind's form against memory.
/// </remarks>
public sealed class InMemoryProviderFactory : IProviderFactory
{
    /// <summary>The family key of the factory's own storage kind.</summary>
    public const string MemoryFamily = "memory";

    private readonly ConcurrentDictionary<Guid, InMemoryStore> _stores = new();
    private readonly ConcurrentQueue<InMemoryStorageProvider> _created = new();
    private readonly InMemoryPersonality _personality;
    private readonly TimeProvider? _clock;
    private int _connectionCount;

    /// <summary>Creates the factory.</summary>
    /// <param name="family">The family to serve; <see langword="null"/> for <see cref="MemoryFamily"/>.</param>
    /// <param name="personality">The shape of every store; <see langword="null"/> for <see cref="InMemoryPersonality.Full"/>.</param>
    /// <param name="clock">The clock of every store; <see langword="null"/> for the system clock.</param>
    public InMemoryProviderFactory(string? family = null, InMemoryPersonality? personality = null, TimeProvider? clock = null)
    {
        Family = family ?? MemoryFamily;
        _personality = personality ?? InMemoryPersonality.Full;
        _clock = clock;
    }

    /// <summary>The descriptor of the factory's own storage kind: one optional text field, the root path.</summary>
    public static ProviderDescriptor Descriptor { get; } = new()
    {
        Key = MemoryFamily,
        Family = MemoryFamily,
        DisplayName = "In-memory storage",
        Category = ProviderCategory.Nas,
        Visibility = ProviderVisibility.Hidden,
        Auth = ProviderAuthStyles.Anonymous,
        TypicalCapabilities = InMemoryPersonality.Full.GetCapabilities(),
        Fields = [new ProviderField { Key = "path", LabelKey = "test.field.path", Group = ProviderFieldGroup.Location, DefaultValue = "/" }],
    };

    /// <inheritdoc />
    public string Family { get; }

    /// <inheritdoc />
    public IReadOnlyList<ProviderDescriptor> Descriptors =>
        Family == MemoryFamily ? [Descriptor] : StorageCatalog.GetImplementableByFamily(Family);

    /// <summary>Every provider the factory created so far, oldest first.</summary>
    public IReadOnlyList<InMemoryStorageProvider> Created => [.. _created];

    /// <summary>Optional account sequence for testing identity changes across connections.</summary>
    public Func<int, AccountInfo>? AccountForConnection { get; set; }

    /// <summary>Returns the store of a drive, creating it when the drive has none yet.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The store.</returns>
    public InMemoryStore GetStore(Guid driveId) => _stores.GetOrAdd(driveId, _ => new InMemoryStore(_personality, _clock));

    /// <inheritdoc />
    public IStorageProvider Create(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        InMemoryStorageProvider provider = GetStore(context.DriveId).CreateProvider(new InMemoryProviderOptions
        {
            Family = Family,
            StorageKey = context.StorageKey,
            RootPath = Family == MemoryFamily ? context.GetString("path", "/") : "/",
            Prompt = context.Prompt,
            Account = AccountForConnection?.Invoke(Interlocked.Increment(ref _connectionCount))
                ?? new AccountInfo { Id = "account-1", DisplayName = "user@example.test", Email = "user@example.test" },
        });
        _created.Enqueue(provider);
        return provider;
    }

    /// <summary>Offers the top-level folders of the drive's store as the entries of any remote-choice field.</summary>
    /// <inheritdoc />
    public Task<RemoteChoiceList> ListChoicesAsync(ProviderContext context, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ListChoices(GetStore(context.DriveId), request?.SearchText));
    }

    /// <summary>Lists the sub-folders of a folder of the drive's store.</summary>
    /// <inheritdoc />
    public Task<RemoteFolderPage> BrowseAsync(ProviderContext context, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Browse(GetStore(context.DriveId), request));
    }

    /// <summary>Accepts a path, or an address whose path names a folder of the drive's store.</summary>
    /// <inheritdoc />
    public Task<RemoteFolderLink> ResolveFolderLinkAsync(ProviderContext context, string fieldKey, string link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ResolveLink(GetStore(context.DriveId), fieldKey, link));
    }

    internal static RemoteChoiceList ListChoices(InMemoryStore store, string? searchText)
    {
        var choices = new List<RemoteChoice>();
        foreach (string name in store.ListNames("/"))
        {
            if (store.GetItem("/" + name) is { IsFolder: true }
                && (string.IsNullOrEmpty(searchText) || name.Contains(searchText, StringComparison.OrdinalIgnoreCase)))
            {
                choices.Add(new RemoteChoice { Value = name, Label = name });
            }
        }

        return new RemoteChoiceList(choices);
    }

    internal static RemoteFolderPage Browse(InMemoryStore store, RemoteFolderRequest request)
    {
        string path = request.Folder?.Id ?? "/";
        if (store.GetItem(path) is not { IsFolder: true })
        {
            throw StorageException.NotFound(StoragePath.Parse(path));
        }

        var folders = new List<RemoteFolderEntry>();
        foreach (string name in store.ListNames(path))
        {
            string childPath = StoragePath.Parse(path).Child(name).Value;
            if (store.GetItem(childPath) is { IsFolder: true } child)
            {
                folders.Add(new RemoteFolderEntry
                {
                    Link = new RemoteFolderLink { Id = childPath, Name = name, Source = request.Source },
                    ModifiedUtc = child.ModifiedUtc,
                });
            }
        }

        return new RemoteFolderPage(folders);
    }

    internal static RemoteFolderLink ResolveLink(InMemoryStore store, string fieldKey, string link)
    {
        ArgumentNullException.ThrowIfNull(link);
        string text = link.Trim();
        string path = Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https"
            ? Uri.UnescapeDataString(uri.AbsolutePath)
            : text;
        StoragePath parsed = StoragePath.Parse(path);
        if (text.Length == 0 || store.GetItem(parsed.Value) is not { IsFolder: true })
        {
            throw StorageException.InvalidConfiguration(fieldKey, "the text is not a link to a folder of this storage");
        }

        return new RemoteFolderLink { Id = parsed.Value, Name = parsed.Name, WebUrl = uri?.Scheme is "http" or "https" ? text : null };
    }
}

using System.Collections.Frozen;

namespace Drivio.Core.Providers;

/// <summary>
/// The provider factories of a process: which provider families have a real implementation in this build,
/// and which storage kinds of the catalogue they serve. The engine resolves the factory of a drive from it;
/// the capability profile learns from it which storage kinds can actually be used.
/// </summary>
/// <remarks>
/// <para><b>Who fills it.</b> One composition root that references every provider package builds the
/// registry once at start (<see cref="ProviderRegistryBuilder"/>). Provider packages do not register
/// themselves and share no file with each other.</para>
/// <para><b>Who reads it.</b> Only the process that hosts the engine loads provider packages. The user
/// interface never holds a registry: it reads descriptors from <see cref="StorageCatalog"/> and learns which
/// of them are implemented from the machine facts the engine reports
/// (<c>MachineFacts.ImplementedStorageKeys</c>, filled from <see cref="StorageKeys"/>).</para>
/// <para><b>Catalogue and registry.</b> The catalogue lists what exists; the registry tells what this build
/// can connect. A factory serves the catalogue's own descriptors of its family, unchanged, or a subset of
/// them - never a variant of a descriptor, because the form is rendered from the catalogue in a process
/// that does not see the factory.</para>
/// <para><b>Threading.</b> A registry is immutable; every member is thread-safe and performs no I/O.
/// Lookups are ordinal and case-sensitive and never throw for unknown or <c>null</c> keys.</para>
/// </remarks>
public interface IProviderRegistry
{
    /// <summary>Every registered factory, in the order of <see cref="Families"/>.</summary>
    IReadOnlyList<IProviderFactory> Factories { get; }

    /// <summary>The keys of the provider families that have a factory (see <see cref="ProviderFamilies"/>), in ordinal order.</summary>
    IReadOnlyList<string> Families { get; }

    /// <summary>
    /// The keys of the storage kinds that can be connected in this build: every descriptor of every
    /// registered factory. Catalogue entries come first, in catalogue order; kinds outside the catalogue
    /// (tests only) follow in ordinal order.
    /// </summary>
    IReadOnlyList<string> StorageKeys { get; }

    /// <summary>The factory of a provider family.</summary>
    /// <param name="family">A key of <see cref="ProviderFamilies"/>; <c>null</c> gives <c>null</c>.</param>
    /// <returns>The factory, or <c>null</c> when the family has none in this build.</returns>
    IProviderFactory? FindFactory(string? family);

    /// <summary>The factory that builds providers for a storage kind.</summary>
    /// <param name="storageKey">A storage key (<see cref="ProviderDescriptor.Key"/>); <c>null</c> gives <c>null</c>.</param>
    /// <returns>The factory, or <c>null</c> when no registered factory serves the kind - also when the factory of its family is registered but leaves this kind out.</returns>
    IProviderFactory? FindFactoryFor(string? storageKey);

    /// <summary>The descriptor of a storage kind that can be connected in this build.</summary>
    /// <param name="storageKey">A storage key; <c>null</c> gives <c>null</c>.</param>
    /// <returns>
    /// The descriptor the serving factory declares - for a catalogue kind the catalogue's own entry - or
    /// <c>null</c> when no registered factory serves the kind. Use <see cref="StorageCatalog.Find"/> for the
    /// descriptor of a kind whether or not it is implemented.
    /// </returns>
    ProviderDescriptor? FindDescriptor(string? storageKey);

    /// <summary>Tells whether a provider family has a factory in this build.</summary>
    /// <param name="family">A key of <see cref="ProviderFamilies"/>; <c>null</c> gives <c>false</c>.</param>
    bool IsFamilyImplemented(string? family) => FindFactory(family) is not null;

    /// <summary>Tells whether a storage kind can be connected in this build.</summary>
    /// <param name="storageKey">A storage key; <c>null</c> gives <c>false</c>.</param>
    bool IsImplemented(string? storageKey) => FindFactoryFor(storageKey) is not null;
}

/// <summary>
/// The immutable <see cref="IProviderRegistry"/>: a checked set of factories with its lookup tables. Pure;
/// no I/O; safe for concurrent use.
/// </summary>
public sealed class ProviderRegistry : IProviderRegistry
{
    private readonly FrozenDictionary<string, Lazy<IProviderFactory>> _byFamily;
    private readonly FrozenDictionary<string, (Lazy<IProviderFactory> Factory, ProviderDescriptor Descriptor)> _byStorageKey;

    private sealed record Registration(string Family, IReadOnlyList<ProviderDescriptor> Descriptors, Lazy<IProviderFactory> Factory);
    private readonly Lazy<IReadOnlyList<IProviderFactory>> _factories;

    /// <summary>Registers complete catalogue families and initializes each factory on first use.</summary>
    public static ProviderRegistry FromCatalogFamilies(IEnumerable<(string Family, Func<IProviderFactory> Create)> families) =>
        new(families.Select(package =>
        {
            var descriptors = StorageCatalog.GetImplementableByFamily(package.Family);
            return new Registration(package.Family, descriptors, new(() =>
            {
                var factory = package.Create();
                if (factory.Family != package.Family || !factory.Descriptors.SequenceEqual(descriptors))
                    throw new InvalidOperationException($"The provider package '{package.Family}' differs from its catalogue registration.");
                return factory;
            }));
        }), false);

    /// <summary>Creates a registry of factories that serve catalogue kinds.</summary>
    /// <param name="factories">The factories; must not be <c>null</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="factories"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">A rule of <see cref="ProviderRegistry(IEnumerable{IProviderFactory}, bool)"/> is violated.</exception>
    public ProviderRegistry(IEnumerable<IProviderFactory> factories)
        : this(factories, allowKindsOutsideCatalog: false)
    {
    }

    /// <summary>Creates a registry and checks its factories.</summary>
    /// <remarks>
    /// Rules, each violation an <see cref="ArgumentException"/> that names the family:
    /// <list type="bullet">
    /// <item><description>no factory is <c>null</c>; its <see cref="IProviderFactory.Family"/> is not empty;</description></item>
    /// <item><description>a family has at most one factory;</description></item>
    /// <item><description>every descriptor of a factory names that factory's family
    /// (<see cref="ProviderDescriptor.Family"/>) and is implementable;</description></item>
    /// <item><description>a storage key is served by one factory only, and only once;</description></item>
    /// <item><description>a descriptor is the catalogue's own entry for its key
    /// (<see cref="StorageCatalog.Find"/>), not a copy and not a variant - unless
    /// <paramref name="allowKindsOutsideCatalog"/> is set, which additionally admits descriptors whose key
    /// the catalogue does not contain.</description></item>
    /// </list>
    /// A factory without descriptors is accepted: its family counts as implemented and serves no kind.
    /// </remarks>
    /// <param name="factories">The factories; must not be <c>null</c>.</param>
    /// <param name="allowKindsOutsideCatalog">
    /// Admit storage kinds the catalogue does not list. For test kits that register a made-up kind; the
    /// product's composition root passes <c>false</c>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="factories"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">A rule above is violated.</exception>
    public ProviderRegistry(IEnumerable<IProviderFactory> factories, bool allowKindsOutsideCatalog)
        : this(Registrations(factories), allowKindsOutsideCatalog)
    {
    }

    private static IEnumerable<Registration> Registrations(IEnumerable<IProviderFactory> factories)
    {
        ArgumentNullException.ThrowIfNull(factories);
        foreach (var factory in factories)
        {
            if (factory is null) throw new ArgumentException("A provider factory is null.", nameof(factories));
            yield return new(factory.Family, factory.Descriptors, new(() => factory));
        }
    }

    private ProviderRegistry(IEnumerable<Registration> factories, bool allowKindsOutsideCatalog)
    {
        var byFamily = new Dictionary<string, Lazy<IProviderFactory>>(StringComparer.Ordinal);
        var byStorageKey = new Dictionary<string, (Lazy<IProviderFactory> Factory, ProviderDescriptor Descriptor)>(StringComparer.Ordinal);

        foreach (Registration registration in factories)
        {
            string family = registration.Family;
            if (string.IsNullOrWhiteSpace(family))
            {
                throw new ArgumentException("The provider factory names no family.", nameof(factories));
            }

            if (!byFamily.TryAdd(family, registration.Factory))
            {
                throw new ArgumentException($"The provider family '{family}' has more than one factory.", nameof(factories));
            }

            foreach (ProviderDescriptor descriptor in registration.Descriptors)
            {
                if (descriptor is null)
                {
                    throw new ArgumentException($"The factory of family '{family}' declares a null descriptor.", nameof(factories));
                }

                if (!string.Equals(descriptor.Family, family, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"The factory of family '{family}' declares the storage kind '{descriptor.Key}' of family '{descriptor.Family}'.",
                        nameof(factories));
                }

                if (!descriptor.IsImplementable)
                {
                    throw new ArgumentException(
                        $"The factory of family '{family}' declares the storage kind '{descriptor.Key}', which is marked as not implementable.",
                        nameof(factories));
                }

                ProviderDescriptor? listed = StorageCatalog.Find(descriptor.Key);
                if (listed is null ? !allowKindsOutsideCatalog : !ReferenceEquals(listed, descriptor))
                {
                    throw new ArgumentException(
                        listed is null
                            ? $"The factory of family '{family}' declares the storage kind '{descriptor.Key}', which the catalogue does not list."
                            : $"The factory of family '{family}' declares a changed descriptor for the storage kind '{descriptor.Key}'; factories serve the catalogue's entries unchanged.",
                        nameof(factories));
                }

                if (!byStorageKey.TryAdd(descriptor.Key, (registration.Factory, descriptor)))
                {
                    throw new ArgumentException($"The storage kind '{descriptor.Key}' is served more than once.", nameof(factories));
                }
            }
        }

        _byFamily = byFamily.ToFrozenDictionary(StringComparer.Ordinal);
        _byStorageKey = byStorageKey.ToFrozenDictionary(StringComparer.Ordinal);

        string[] families = [.. byFamily.Keys.Order(StringComparer.Ordinal)];
        Families = Array.AsReadOnly(families);
        _factories = new(() => Array.AsReadOnly(Array.ConvertAll(families, family => _byFamily[family].Value)));

        var storageKeys = new List<string>(byStorageKey.Count);
        foreach (ProviderDescriptor entry in StorageCatalog.All)
        {
            if (byStorageKey.ContainsKey(entry.Key))
            {
                storageKeys.Add(entry.Key);
            }
        }

        storageKeys.AddRange(byStorageKey.Keys.Where(key => StorageCatalog.Find(key) is null).Order(StringComparer.Ordinal));
        StorageKeys = storageKeys.AsReadOnly();
    }

    /// <summary>A registry without factories: no family is implemented, no storage kind can be connected.</summary>
    public static ProviderRegistry Empty { get; } = new([]);

    /// <inheritdoc />
    public IReadOnlyList<IProviderFactory> Factories => _factories.Value;

    /// <inheritdoc />
    public IReadOnlyList<string> Families { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> StorageKeys { get; }

    /// <inheritdoc />
    public IProviderFactory? FindFactory(string? family) =>
        family is not null && _byFamily.TryGetValue(family, out var factory) ? factory.Value : null;

    /// <inheritdoc />
    public IProviderFactory? FindFactoryFor(string? storageKey) =>
        storageKey is not null && _byStorageKey.TryGetValue(storageKey, out var entry) ? entry.Factory.Value : null;

    /// <inheritdoc />
    public ProviderDescriptor? FindDescriptor(string? storageKey) =>
        storageKey is not null && _byStorageKey.TryGetValue(storageKey, out var entry) ? entry.Descriptor : null;

    /// <inheritdoc />
    public bool IsFamilyImplemented(string? family) => family is not null && _byFamily.ContainsKey(family);

    /// <inheritdoc />
    public bool IsImplemented(string? storageKey) => storageKey is not null && _byStorageKey.ContainsKey(storageKey);
}

/// <summary>
/// Collects provider factories and builds the <see cref="ProviderRegistry"/>. Used once by the composition
/// root of the process that hosts the engine, and by tests. Not thread-safe; the registry it builds is.
/// </summary>
public sealed class ProviderRegistryBuilder
{
    private readonly List<IProviderFactory> _factories = [];

    /// <summary>
    /// Whether <see cref="Build"/> admits storage kinds the catalogue does not list (see
    /// <see cref="ProviderRegistry(IEnumerable{IProviderFactory}, bool)"/>). Default <c>false</c>; test
    /// kits switch it on.
    /// </summary>
    public bool AllowKindsOutsideCatalog { get; set; }

    /// <summary>The factories added so far, in the order they were added.</summary>
    public IReadOnlyList<IProviderFactory> Factories => _factories;

    /// <summary>Adds a factory.</summary>
    /// <param name="factory">The factory; must not be <c>null</c>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">A factory of the same family was already added.</exception>
    public ProviderRegistryBuilder Add(IProviderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Contains(factory.Family))
        {
            throw new ArgumentException($"The provider family '{factory.Family}' has more than one factory.", nameof(factory));
        }

        _factories.Add(factory);
        return this;
    }

    /// <summary>Adds several factories.</summary>
    /// <param name="factories">The factories; must not be <c>null</c>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factories"/> or one of its elements is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Two factories serve the same family.</exception>
    public ProviderRegistryBuilder AddRange(IEnumerable<IProviderFactory> factories)
    {
        ArgumentNullException.ThrowIfNull(factories);
        foreach (IProviderFactory factory in factories)
        {
            Add(factory);
        }

        return this;
    }

    /// <summary>Tells whether a factory of a family was added.</summary>
    /// <param name="family">A key of <see cref="ProviderFamilies"/>; <c>null</c> gives <c>false</c>.</param>
    public bool Contains(string? family)
    {
        foreach (IProviderFactory factory in _factories)
        {
            if (string.Equals(factory.Family, family, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds the registry from the factories added so far. The builder can be used further; a later <see cref="Build"/> gives a new registry.</summary>
    /// <returns>The registry.</returns>
    /// <exception cref="ArgumentException">A rule of <see cref="ProviderRegistry(IEnumerable{IProviderFactory}, bool)"/> is violated.</exception>
    public ProviderRegistry Build() => new(_factories, AllowKindsOutsideCatalog);
}

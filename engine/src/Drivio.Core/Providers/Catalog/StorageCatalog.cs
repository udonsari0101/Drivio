using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Drivio.Core.Providers;

/// <summary>
/// The storage catalogue: one <see cref="ProviderDescriptor"/> for every kind of storage the product knows,
/// including the kinds the gallery does not offer. This is the single table behind the "add drive" gallery,
/// the add / edit form and the provider factories.
/// </summary>
/// <remarks>
/// <para>
/// Pure data, built once and immutable; every member is thread-safe. Lookups by key are ordinal and
/// case-sensitive. The catalogue lists what exists; whether a kind can actually be mounted in this build is
/// decided by whether a registered factory serves it (<see cref="IProviderRegistry.IsImplemented"/>, and,
/// for the user interface, the list of implemented storage keys in the machine facts the engine reports).
/// </para>
/// <para>
/// Content: 75 entries - Personal 15 (10 in the gallery), Business 15 (10), Enterprise 34 (28) and NAS 11
/// (8). Four of the NAS gallery entries and two hidden ones are vendor presets of the WebDAV entry.
/// </para>
/// </remarks>
public static class StorageCatalog
{
    private static readonly ProviderDescriptor[] Entries = Build();

    private static readonly FrozenDictionary<string, ProviderDescriptor> ByKey =
        Entries.ToFrozenDictionary(entry => entry.Key, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, IReadOnlyList<ProviderDescriptor>> ByFamily = Entries
        .GroupBy(entry => entry.Family, StringComparer.Ordinal)
        .ToFrozenDictionary(group => group.Key, group => (IReadOnlyList<ProviderDescriptor>)[.. group], StringComparer.Ordinal);

    private static readonly ProviderApplicationDescriptor[] ApplicationEntries = [.. CatalogData.Applications()];

    /// <summary>
    /// Every entry: grouped by tab in the order Personal, Business, Enterprise, NAS; within a tab the gallery
    /// entries come first in gallery order, followed by the entries the gallery does not offer.
    /// </summary>
    public static IReadOnlyList<ProviderDescriptor> All { get; } = Array.AsReadOnly(Entries);

    /// <summary>The keys of all provider families that have at least one entry, in ordinal order.</summary>
    public static IReadOnlyList<string> Families { get; } = [.. ByFamily.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The application registrations that storage kinds refer to through <see cref="ProviderDescriptor.Application"/>.</summary>
    public static IReadOnlyList<ProviderApplicationDescriptor> Applications { get; } = Array.AsReadOnly(ApplicationEntries);

    /// <summary>The entry with the given key, or <c>null</c> when the catalogue has none.</summary>
    public static ProviderDescriptor? Find(string? key) =>
        key is not null && ByKey.TryGetValue(key, out ProviderDescriptor? descriptor) ? descriptor : null;

    /// <summary>Looks up an entry by key without throwing.</summary>
    public static bool TryGet(string? key, [NotNullWhen(true)] out ProviderDescriptor? descriptor)
    {
        descriptor = Find(key);
        return descriptor is not null;
    }

    /// <summary>The entry with the given key.</summary>
    /// <exception cref="KeyNotFoundException">The catalogue has no entry with that key.</exception>
    public static ProviderDescriptor Get(string key) =>
        Find(key) ?? throw new KeyNotFoundException($"The storage catalogue has no entry '{key}'.");

    /// <summary>All entries served by a provider family, in catalogue order; empty for an unknown family.</summary>
    public static IReadOnlyList<ProviderDescriptor> GetByFamily(string family) =>
        ByFamily.TryGetValue(family, out IReadOnlyList<ProviderDescriptor>? entries) ? entries : [];

    /// <summary>
    /// The entries of a family a factory can build providers for: everything of <see cref="GetByFamily"/>
    /// except the entries with <see cref="ProviderDescriptor.IsImplementable"/> <c>false</c>.
    /// </summary>
    public static IReadOnlyList<ProviderDescriptor> GetImplementableByFamily(string family) =>
        [.. GetByFamily(family).Where(entry => entry.IsImplementable)];

    /// <summary>All entries of a tab, whatever their visibility: the gallery entries in gallery order, then the others in catalogue order.</summary>
    public static IReadOnlyList<ProviderDescriptor> GetByCategory(ProviderCategory category) =>
        [.. Entries.Where(entry => entry.Category == category)];

    /// <summary>
    /// The tiles of one gallery tab, in the order they are shown: the entries of the tab with
    /// <see cref="ProviderDescriptor.IsInGallery"/>, ascending by <see cref="ProviderDescriptor.GalleryOrder"/>.
    /// The application removes the entries that no registered factory serves: those whose key is not among
    /// the implemented storage keys of the machine facts (<c>MachineFacts.ImplementedStorageKeys</c>).
    /// </summary>
    public static IReadOnlyList<ProviderDescriptor> GetGallery(ProviderCategory category) =>
        [.. Entries.Where(entry => entry.Category == category && entry.IsInGallery).OrderBy(entry => entry.GalleryOrder)];

    /// <summary>The application registration with the given key, or <c>null</c>.</summary>
    public static ProviderApplicationDescriptor? FindApplication(string? key)
    {
        if (key is null)
        {
            return null;
        }

        foreach (ProviderApplicationDescriptor application in ApplicationEntries)
        {
            if (string.Equals(application.Key, key, StringComparison.Ordinal))
            {
                return application;
            }
        }

        return null;
    }

    /// <summary>The storage kinds that need the given application registration, in catalogue order.</summary>
    public static IReadOnlyList<ProviderDescriptor> GetByApplication(string applicationKey) =>
        [.. Entries.Where(entry => string.Equals(entry.Application, applicationKey, StringComparison.Ordinal))];

    private static ProviderDescriptor[] Build()
    {
        ProviderDescriptor[] entries =
        [
            .. InTabOrder(CatalogData.Personal()),
            .. InTabOrder(CatalogData.Business()),
            .. InTabOrder(CatalogData.Enterprise()),
            .. InTabOrder(CatalogData.Nas()),
        ];

        // The catalogue is hand-written data: fail at first use, not at some later lookup, when it is inconsistent.
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var slots = new HashSet<(ProviderCategory Category, int Order)>();
        foreach (ProviderDescriptor entry in entries)
        {
            if (!keys.Add(entry.Key))
            {
                throw new InvalidOperationException($"Duplicate storage key '{entry.Key}' in the catalogue.");
            }

            bool shown = entry.Visibility == ProviderVisibility.Shown;
            if (shown != entry.GalleryOrder.HasValue)
            {
                throw new InvalidOperationException($"Storage '{entry.Key}': a gallery order is given exactly for shown entries.");
            }

            if (entry.GalleryOrder is { } order && !slots.Add((entry.Category, order)))
            {
                throw new InvalidOperationException($"Storage '{entry.Key}': gallery position {order} is used twice in its tab.");
            }

            var fieldKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (ProviderField field in entry.Fields)
            {
                if (!fieldKeys.Add(field.Key))
                {
                    throw new InvalidOperationException($"Storage '{entry.Key}': duplicate field '{field.Key}'.");
                }

                if (field.Kind == ProviderFieldKind.Choice)
                {
                    var choiceValues = new HashSet<string>(StringComparer.Ordinal);
                    foreach (ProviderFieldChoice choice in field.Choices)
                    {
                        if (!choiceValues.Add(choice.Value))
                        {
                            throw new InvalidOperationException(
                                $"Storage '{entry.Key}', field '{field.Key}': choice value '{choice.Value}' is listed twice.");
                        }
                    }

                    if (field.DefaultValue is { } defaultChoice && !choiceValues.Contains(defaultChoice))
                    {
                        throw new InvalidOperationException(
                            $"Storage '{entry.Key}', field '{field.Key}': the default '{defaultChoice}' is not one of the choices.");
                    }
                }
            }
        }

        foreach (ProviderDescriptor entry in entries)
        {
            if (entry.SupersededBy is { } successor && !keys.Contains(successor))
            {
                throw new InvalidOperationException($"Storage '{entry.Key}' is superseded by unknown entry '{successor}'.");
            }
        }

        return entries;
    }

    private static IEnumerable<ProviderDescriptor> InTabOrder(IEnumerable<ProviderDescriptor> tab)
    {
        ProviderDescriptor[] all = [.. tab];
        return all.Where(entry => entry.GalleryOrder.HasValue).OrderBy(entry => entry.GalleryOrder)
            .Concat(all.Where(entry => !entry.GalleryOrder.HasValue));
    }
}

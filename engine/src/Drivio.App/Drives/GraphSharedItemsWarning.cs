using Drivio.Core.Providers;

namespace Drivio.App.Drives;

/// <summary>Identifies the Microsoft shared-items listings whose source API may return incomplete results.</summary>
internal static class GraphSharedItemsWarning
{
    /// <summary>Whether a drive form points its root at the affected shared-items listing.</summary>
    public static bool IsSharedRoot(ProviderDescriptor? descriptor, string? location) =>
        descriptor?.Family == ProviderFamilies.MicrosoftGraph
        && (string.Equals(location, SubKindKeys.Shared, StringComparison.Ordinal)
            || string.Equals(descriptor.Preset.GetValue(PresetKeys.FixedSubKind), SubKindKeys.Shared, StringComparison.Ordinal));

    /// <summary>Whether a folder picker is reading the affected shared-items listing.</summary>
    public static bool IsSharedSource(string storageKey, string? source) =>
        string.Equals(source, SubKindKeys.Shared, StringComparison.Ordinal)
        && StorageCatalog.Find(storageKey)?.Family == ProviderFamilies.MicrosoftGraph;
}

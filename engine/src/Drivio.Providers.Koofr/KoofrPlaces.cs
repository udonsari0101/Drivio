using System.Collections.Frozen;
using System.Text;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;

namespace Drivio.Providers.Koofr;

/// <summary>One place of the account (a Koofr mount) as the drive shows it.</summary>
/// <param name="Mount">The mount as the service reported it.</param>
/// <param name="Id">The mount id.</param>
/// <param name="DisplayName">The folder name of the place in the drive's virtual root, unique within the account (without regard to case).</param>
/// <param name="Writable">Whether the account may change the place's content.</param>
/// <param name="Permissions">What the account may do inside the place; <c>null</c> when the service did not say.</param>
/// <param name="RootFlags">The flags of the place's root folder.</param>
internal sealed record KoofrPlace(KoofrMount Mount, string Id, string DisplayName, bool Writable, ItemPermissions? Permissions, ItemFlags RootFlags)
{
    /// <summary>Whether this is the account's own storage.</summary>
    public bool IsPrimary => Mount.IsPrimary;

    /// <summary>The flags of every item inside the place.</summary>
    public ItemFlags ItemFlags => Writable ? ItemFlags.None : ItemFlags.ReadOnly;

    /// <summary>The container id of the place's items: <c>null</c> for the account's own storage.</summary>
    public string? ContainerId => IsPrimary ? null : Id;
}

/// <summary>
/// The places of the account, as last fetched: ordered (the account's own storage first, then by name) and
/// with folder names that are unique without regard to case. Immutable snapshots; thread-safe.
/// </summary>
internal sealed class KoofrPlaces
{
    private KoofrPlaces(IReadOnlyList<KoofrPlace> ordered, DateTimeOffset fetchedUtc)
    {
        Ordered = ordered;
        FetchedUtc = fetchedUtc;
        ById = ordered.ToFrozenDictionary(place => place.Id, StringComparer.Ordinal);
        Primary = ordered.FirstOrDefault(place => place.IsPrimary);
    }

    /// <summary>No place known yet.</summary>
    public static KoofrPlaces Empty { get; } = new([], DateTimeOffset.MinValue);

    /// <summary>The places in display order.</summary>
    public IReadOnlyList<KoofrPlace> Ordered { get; }

    /// <summary>The places by mount id.</summary>
    public FrozenDictionary<string, KoofrPlace> ById { get; }

    /// <summary>The account's own storage, when the account has one.</summary>
    public KoofrPlace? Primary { get; }

    /// <summary>When the list was fetched.</summary>
    public DateTimeOffset FetchedUtc { get; }

    /// <summary>The place with a folder name, compared without regard to case; <c>null</c> when none has it.</summary>
    /// <param name="name">The folder name.</param>
    public KoofrPlace? FindByName(string name)
    {
        foreach (KoofrPlace place in Ordered)
        {
            if (string.Equals(place.DisplayName, name, StringComparison.OrdinalIgnoreCase))
            {
                return place;
            }
        }

        return null;
    }

    /// <summary>Builds the snapshot of a fetched list.</summary>
    /// <param name="mounts">The mounts the service reported.</param>
    /// <param name="fetchedUtc">When they were fetched.</param>
    public static KoofrPlaces From(IEnumerable<KoofrMount> mounts, DateTimeOffset fetchedUtc)
    {
        List<KoofrMount> sorted = mounts
            .Where(mount => KoofrHandle.IsValidMountId(mount.Id))
            .DistinctBy(mount => mount.Id, StringComparer.Ordinal)
            .OrderByDescending(mount => mount.IsPrimary)
            .ThenBy(mount => mount.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mount => mount.Id, StringComparer.Ordinal)
            .ToList();

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var places = new List<KoofrPlace>(sorted.Count);
        foreach (KoofrMount mount in sorted)
        {
            string id = mount.Id!;
            string baseName = Sanitize(mount.Name, id);
            string name = baseName;
            for (int suffix = 2; !taken.Add(name); suffix++)
            {
                name = $"{baseName} ({suffix})";
            }

            bool writable = IsAllowed(mount.Permissions, "WRITE") ?? true;
            ItemFlags flags = writable ? ItemFlags.None : ItemFlags.ReadOnly;
            if (mount.IsShared)
            {
                flags |= ItemFlags.Shared | ItemFlags.ShareRoot;
                if (IsAllowed(mount.Permissions, "OWNER") == false)
                {
                    flags |= ItemFlags.SharedWithMe;
                }
            }

            places.Add(new KoofrPlace(mount, id, name, writable, MapPermissions(mount.Permissions), flags));
        }

        return new KoofrPlaces(places, fetchedUtc);
    }

    /// <summary>A copy of this snapshot with one mount replaced (or added) by a fresher report of it.</summary>
    /// <param name="mount">The fresh report.</param>
    /// <param name="fetchedUtc">When it was fetched.</param>
    public KoofrPlaces With(KoofrMount mount, DateTimeOffset fetchedUtc)
    {
        IEnumerable<KoofrMount> others = Ordered.Select(place => place.Mount).Where(other => !string.Equals(other.Id, mount.Id, StringComparison.Ordinal));
        return From(others.Append(mount), fetchedUtc < FetchedUtc ? fetchedUtc : FetchedUtc);
    }

    /// <summary>A copy of this snapshot without a mount the service no longer knows.</summary>
    /// <param name="mountId">The mount id.</param>
    public KoofrPlaces Without(string mountId) =>
        From(Ordered.Select(place => place.Mount).Where(other => !string.Equals(other.Id, mountId, StringComparison.Ordinal)), FetchedUtc);

    /// <summary>What the account may do inside a place, from the mount's permission map.</summary>
    /// <param name="permissions">The map (<c>READ</c>, <c>WRITE</c>, <c>CREATE_LINK</c>, ...); <c>null</c> when not reported.</param>
    internal static ItemPermissions? MapPermissions(IReadOnlyDictionary<string, bool>? permissions)
    {
        if (permissions is null)
        {
            return null;
        }

        ItemPermissions result = ItemPermissions.None;
        if (IsAllowed(permissions, "READ") ?? false)
        {
            result |= ItemPermissions.Read | ItemPermissions.ListChildren | ItemPermissions.Copy | ItemPermissions.ReadRevisions;
        }

        if (IsAllowed(permissions, "WRITE") ?? false)
        {
            result |= ItemPermissions.Write | ItemPermissions.AddChildren | ItemPermissions.Rename | ItemPermissions.Move | ItemPermissions.Delete;
        }

        if (IsAllowed(permissions, "CREATE_LINK") ?? false)
        {
            result |= ItemPermissions.Share;
        }

        return result;
    }

    /// <summary>The value of one permission, the key compared without regard to case; <c>null</c> when the map is missing or lacks the key.</summary>
    internal static bool? IsAllowed(IReadOnlyDictionary<string, bool>? permissions, string key)
    {
        if (permissions is null)
        {
            return null;
        }

        foreach (KeyValuePair<string, bool> pair in permissions)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return permissions.Count == 0 ? null : false;
    }

    /// <summary>A usable folder name for a place: no separators or control characters, never empty.</summary>
    private static string Sanitize(string? name, string id)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Place " + (id.Length > 8 ? id[..8] : id);
        }

        var builder = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            builder.Append(c is '/' or '\\' || char.IsControl(c) ? '_' : c);
        }

        string result = builder.ToString();
        return result is "." or ".." ? "_" + result : result;
    }
}

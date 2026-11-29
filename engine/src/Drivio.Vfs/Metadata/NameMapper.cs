using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Vfs.Metadata;

/// <summary>One remote child of a folder that needs a Windows name.</summary>
/// <param name="Item">The remote item.</param>
/// <param name="RemoteName">The name the storage has, or the name the item is presented under before collision handling (link files add an extension).</param>
internal readonly record struct NameCandidate(StorageItem Item, string RemoteName);

/// <summary>
/// Presents the remote children of one folder under Windows names: names Windows cannot represent are
/// percent-encoded or hidden (<see cref="IllegalNameHandling"/>), and items that end up with the same Windows
/// name are told apart with counters (decision D-14: <c>" (2)"</c> for identical remote names, <c>"~2"</c> for
/// names that differ only in letter case or became equal through encoding). Pure.
/// </summary>
internal static class NameMapper
{
    /// <summary>Assigns Windows names to the remote children of one folder.</summary>
    /// <param name="candidates">The remote children.</param>
    /// <param name="reservedNames">Names held by local items of the folder (new files, local-only files); they win every collision.</param>
    /// <param name="options">The volume's name options.</param>
    /// <param name="comparer">The volume's name comparison.</param>
    /// <returns>Per candidate (same order) the Windows name, or <see langword="null"/> when the item is left out.</returns>
    public static string?[] Assign(
        IReadOnlyList<NameCandidate> candidates,
        IEnumerable<string> reservedNames,
        NameOptions options,
        StringComparer comparer)
    {
        var result = new string?[candidates.Count];
        var bases = new string?[candidates.Count];
        var taken = new HashSet<string>(reservedNames, comparer);
        var reserved = new HashSet<string>(taken, comparer);

        for (int i = 0; i < candidates.Count; i++)
        {
            string remote = candidates[i].RemoteName;
            if (string.IsNullOrEmpty(remote))
                continue;

            string? windowsName = WindowsNames.IsValid(remote)
                ? remote
                : options.IllegalNames == IllegalNameHandling.Hide ? null : WindowsNames.Encode(remote);
            if (windowsName is null || windowsName.Length > EngineLimits.MaxComponentLength)
                continue;

            bases[i] = windowsName;
            taken.Add(windowsName);
        }

        var groups = new Dictionary<string, List<int>>(comparer);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (bases[i] is not { } name)
                continue;
            if (!groups.TryGetValue(name, out List<int>? members))
            {
                members = [];
                groups.Add(name, members);
            }

            members.Add(i);
        }

        foreach (KeyValuePair<string, List<int>> group in groups.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            List<int> members = group.Value;
            members.Sort((a, b) => CompareStableOrder(candidates[a].Item, candidates[b].Item));

            int first = members[0];
            int position = 1;
            int startIndex = 0;
            if (!reserved.Contains(bases[first]!))
            {
                result[first] = bases[first];
                startIndex = 1;
            }

            for (int m = startIndex; m < members.Count; m++)
            {
                int index = members[m];
                if (options.Collisions == NameCollisionHandling.ShowFirstOnly)
                    continue;

                bool identical = string.Equals(candidates[index].RemoteName, candidates[first].RemoteName, StringComparison.Ordinal);
                string own = bases[index]!;
                string? assigned = null;
                for (int attempt = 0; attempt < 10_000; attempt++)
                {
                    position++;
                    string name = identical
                        ? WindowsNames.GetDuplicateName(bases[first]!, position)
                        : WindowsNames.GetCaseCollisionName(own, position);
                    if (name.Length > EngineLimits.MaxComponentLength)
                        break;
                    if (taken.Add(name))
                    {
                        assigned = name;
                        break;
                    }
                }

                result[index] = assigned;
            }
        }

        return result;
    }

    /// <summary>The storage's own stable order inside a collision group: oldest creation first, then lowest id.</summary>
    public static int CompareStableOrder(StorageItem a, StorageItem b)
    {
        DateTimeOffset createdA = a.CreatedUtc ?? a.ModifiedUtc ?? DateTimeOffset.MinValue;
        DateTimeOffset createdB = b.CreatedUtc ?? b.ModifiedUtc ?? DateTimeOffset.MinValue;
        int byTime = createdA.CompareTo(createdB);
        return byTime != 0 ? byTime : string.CompareOrdinal(a.Id.Value, b.Id.Value);
    }
}

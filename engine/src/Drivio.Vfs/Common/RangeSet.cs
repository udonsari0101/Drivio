namespace Drivio.Vfs.Common;

/// <summary>
/// A set of disjoint, non-adjacent half-open byte ranges <c>[start, end)</c>, kept sorted. Not thread-safe;
/// the owner serialises access.
/// </summary>
internal sealed class RangeSet
{
    private readonly List<(long Start, long End)> _ranges = [];

    public int Count => _ranges.Count;

    public IReadOnlyList<(long Start, long End)> Ranges => _ranges;

    public long TotalLength
    {
        get
        {
            long total = 0;
            foreach ((long start, long end) in _ranges)
                total += end - start;
            return total;
        }
    }

    public static RangeSet FromPairs(IEnumerable<long[]>? pairs)
    {
        var set = new RangeSet();
        if (pairs is null)
            return set;
        foreach (long[] pair in pairs)
        {
            if (pair is { Length: 2 } && pair[1] > pair[0] && pair[0] >= 0)
                set.Add(pair[0], pair[1]);
        }

        return set;
    }

    public List<long[]> ToPairs() => _ranges.Select(r => new[] { r.Start, r.End }).ToList();

    public RangeSet Clone()
    {
        var copy = new RangeSet();
        copy._ranges.AddRange(_ranges);
        return copy;
    }

    public void Clear() => _ranges.Clear();

    /// <summary>Adds <c>[start, end)</c>, merging with overlapping or adjacent ranges.</summary>
    public void Add(long start, long end)
    {
        if (end <= start)
            return;

        int index = 0;
        while (index < _ranges.Count && _ranges[index].End < start)
            index++;

        long newStart = start;
        long newEnd = end;
        int removeFrom = index;
        while (index < _ranges.Count && _ranges[index].Start <= end)
        {
            newStart = Math.Min(newStart, _ranges[index].Start);
            newEnd = Math.Max(newEnd, _ranges[index].End);
            index++;
        }

        _ranges.RemoveRange(removeFrom, index - removeFrom);
        _ranges.Insert(removeFrom, (newStart, newEnd));
    }

    /// <summary>Removes everything at or beyond <paramref name="length"/>.</summary>
    public void Truncate(long length)
    {
        for (int i = _ranges.Count - 1; i >= 0; i--)
        {
            (long start, long end) = _ranges[i];
            if (start >= length)
                _ranges.RemoveAt(i);
            else if (end > length)
                _ranges[i] = (start, length);
        }
    }

    /// <summary>True when every byte of <c>[start, end)</c> is in the set.</summary>
    public bool Contains(long start, long end)
    {
        if (end <= start)
            return true;
        foreach ((long s, long e) in _ranges)
        {
            if (s <= start && e >= end)
                return true;
            if (s > start)
                return false;
        }

        return false;
    }

    /// <summary>The parts of <c>[start, end)</c> that are not in the set, in ascending order.</summary>
    public List<(long Start, long End)> GetMissing(long start, long end)
    {
        var missing = new List<(long Start, long End)>();
        long cursor = start;
        foreach ((long s, long e) in _ranges)
        {
            if (e <= cursor)
                continue;
            if (s >= end)
                break;
            if (s > cursor)
                missing.Add((cursor, Math.Min(s, end)));
            cursor = Math.Max(cursor, e);
            if (cursor >= end)
                break;
        }

        if (cursor < end)
            missing.Add((cursor, end));
        return missing;
    }
}

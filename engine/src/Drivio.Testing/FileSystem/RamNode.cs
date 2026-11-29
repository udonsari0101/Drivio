using Drivio.Core.FileSystem;

namespace Drivio.Testing.FileSystem;

/// <summary>One file or folder of a <see cref="RamVirtualVolume"/>. Every member is used under the volume's lock.</summary>
internal sealed class RamNode
{
    private readonly RamVirtualVolume _volume;
    private readonly Dictionary<string, RamNode> _children;
    private readonly List<RamFile> _activeHandles = [];

    public RamNode(RamVirtualVolume volume, string name, bool isDirectory, ulong index, DateTimeOffset now)
    {
        _volume = volume;
        _children = new Dictionary<string, RamNode>(volume.Comparer);
        Name = name;
        IsDirectory = isDirectory;
        Index = index;
        CreationTime = LastAccessTime = LastWriteTime = ChangeTime = now;
    }

    public string Name { get; set; }

    public bool IsDirectory { get; }

    public ulong Index { get; }

    public RamNode? Parent { get; private set; }

    public byte[] Data { get; private set; } = [];

    public long Length { get; private set; }

    public long Reserved { get; set; }

    public NodeAttributes Attributes { get; set; }

    public DateTimeOffset CreationTime { get; set; }

    public DateTimeOffset LastAccessTime { get; set; }

    public DateTimeOffset LastWriteTime { get; set; }

    public DateTimeOffset ChangeTime { get; set; }

    public bool DeletePending { get; set; }

    public bool Deleted { get; private set; }

    public bool LockedByOther { get; set; }

    /// <summary>Handles that were opened and not yet cleaned up: the holders of share access.</summary>
    public IReadOnlyList<RamFile> ActiveHandles => _activeHandles;

    public string Path
    {
        get
        {
            if (Parent is null)
            {
                return VfsPath.Root;
            }

            var names = new Stack<string>();
            for (RamNode current = this; current.Parent is not null; current = current.Parent)
            {
                names.Push(current.Name);
            }

            return VfsPath.Root + string.Join(VfsPath.Separator, names);
        }
    }

    public int ChildCount => _children.Count;

    public RamNode? Find(string name) => _children.GetValueOrDefault(name);

    public IEnumerable<RamNode> SortedChildren()
    {
        StringComparer comparer = _volume.Comparer;
        return _children.Values.OrderBy(child => child.Name, Comparer<string>.Create((a, b) => CompareNames(comparer, a, b)));
    }

    public static int CompareNames(StringComparer comparer, string a, string b)
    {
        int result = comparer.Compare(a, b);
        return result != 0 ? result : string.CompareOrdinal(a, b);
    }

    public void Attach(RamNode child)
    {
        child.Parent = this;
        _children[child.Name] = child;
    }

    public void Detach(RamNode child)
    {
        _children.Remove(child.Name);
        child.Parent = null;
    }

    /// <summary>Renames in place: the dictionary key follows the new spelling.</summary>
    public void Rename(RamNode child, string newName)
    {
        _children.Remove(child.Name);
        child.Name = newName;
        _children[newName] = child;
    }

    public bool IsSameOrBelow(RamNode ancestor)
    {
        for (RamNode? current = this; current is not null; current = current.Parent)
        {
            if (current == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    public bool HasActiveHandlesBelow()
    {
        if (_activeHandles.Count > 0)
        {
            return true;
        }

        foreach (RamNode child in _children.Values)
        {
            if (child.HasActiveHandlesBelow())
            {
                return true;
            }
        }

        return false;
    }

    public void Opened(RamFile handle) => _activeHandles.Add(handle);

    public void CleanedUp(RamFile handle) => _activeHandles.Remove(handle);

    public void MarkDeleted()
    {
        Deleted = true;
        DeletePending = false;
        foreach (RamNode child in _children.Values)
        {
            child.MarkDeleted();
        }
    }

    public long TotalBytes()
    {
        long total = Length;
        foreach (RamNode child in _children.Values)
        {
            total += child.TotalBytes();
        }

        return total;
    }

    public void SetContent(byte[] content)
    {
        Data = (byte[])content.Clone();
        Length = content.LongLength;
    }

    /// <summary>Sets the length: truncates, or extends with zeros.</summary>
    public void SetLength(long length)
    {
        EnsureCapacity(length);
        if (length > Length)
        {
            Array.Clear(Data, (int)Length, (int)(length - Length));
        }
        else
        {
            Array.Clear(Data, (int)length, (int)(Math.Min(Data.LongLength, Length) - length));
        }

        Length = length;
    }

    /// <summary>Writes bytes at an offset, extending the file (with zeros in a gap) as needed.</summary>
    public void Write(ReadOnlySpan<byte> data, long offset)
    {
        long end = offset + data.Length;
        if (end > Length)
        {
            SetLength(end);
        }

        data.CopyTo(Data.AsSpan((int)offset));
    }

    public int Read(Span<byte> buffer, long offset)
    {
        int count = (int)Math.Min(buffer.Length, Length - offset);
        Data.AsSpan((int)offset, count).CopyTo(buffer);
        return count;
    }

    public void Truncate(DateTimeOffset now, NodeAttributes attributes, bool replaceAttributes)
    {
        SetLength(0);
        attributes &= ~NodeAttributes.Directory;
        Attributes = (replaceAttributes ? attributes : Attributes | attributes) | NodeAttributes.Archive;
        LastWriteTime = ChangeTime = LastAccessTime = now;
    }

    public void Touch(DateTimeOffset now, bool write)
    {
        ChangeTime = now;
        if (write)
        {
            LastWriteTime = now;
        }
    }

    public NodeInfo ToInfo()
    {
        int unit = _volume.Facts.AllocationUnitSize;
        return new NodeInfo
        {
            Attributes = IsDirectory ? Attributes | NodeAttributes.Directory : Attributes & ~NodeAttributes.Directory,
            Size = IsDirectory ? 0 : Length,
            AllocationSize = IsDirectory ? 0 : NodeInfo.RoundUpToAllocationUnit(Math.Max(Length, Reserved), unit),
            CreationTime = CreationTime,
            LastAccessTime = LastAccessTime,
            LastWriteTime = LastWriteTime,
            ChangeTime = ChangeTime,
            IndexNumber = Index,
            Flags = (DeletePending ? NodeFlags.DeletePending : NodeFlags.None) | (LockedByOther ? NodeFlags.LockedByOther : NodeFlags.None),
        };
    }

    private void EnsureCapacity(long length)
    {
        if (length > Array.MaxLength)
        {
            throw new InvalidOperationException("The RAM volume holds files of at most 2 GiB.");
        }

        if (Data.LongLength < length)
        {
            byte[] grown = new byte[Math.Max(length, Math.Min(Array.MaxLength, Math.Max(4096, Data.LongLength * 2)))];
            Data.AsSpan(0, (int)Length).CopyTo(grown);
            Data = grown;
        }
    }
}

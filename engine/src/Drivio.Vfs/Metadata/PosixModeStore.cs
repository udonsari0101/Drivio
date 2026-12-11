using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Metadata;

/// <summary>Stores permissions set through a POSIX mount, independently of the folder listing cache.</summary>
internal sealed class PosixModeStore
{
    private sealed record Document(string Identity, Dictionary<string, int> Modes);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();
    private readonly string _file;
    private readonly string _identity;
    private readonly bool _caseSensitive;
    private readonly ILogger _logger;
    private ImmutableDictionary<string, int> _modes;

    public PosixModeStore(string directory, Guid driveId, ItemId root, bool caseSensitive, ILogger logger)
    {
        _file = Path.Combine(directory, "posix-modes.json");
        _identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{driveId:D}:{root.Value}")));
        _caseSensitive = caseSensitive;
        _logger = logger;
        _modes = ImmutableDictionary.Create<string, int>(VfsPath.GetComparer(caseSensitive));
        if (File.Exists(_file) && AtomicFile.ReadJson<Document>(_file, Json) is { Modes: { } entries } document
            && document.Identity == _identity)
        {
            foreach ((string path, int mode) in entries)
                if (mode is >= 0 and <= 0x1ff && VfsPath.IsWellFormed(path))
                    _modes = _modes.SetItem(path, mode);
        }
    }

    public bool HasOverrides => !Volatile.Read(ref _modes).IsEmpty;

    public int? Get(string path) =>
        Volatile.Read(ref _modes).TryGetValue(path, out int mode) ? mode : null;

    public void Set(string path, int mode)
    {
        lock (_gate)
        {
            var next = _modes.SetItem(path, mode);
            if (ReferenceEquals(next, _modes))
                return;

            Save(next);
            Volatile.Write(ref _modes, next);
        }
    }

    public void ChangePath(string oldPath, string? newPath)
    {
        if (!HasOverrides)
            return;
        lock (_gate)
        {
            var next = _modes;
            foreach ((string path, _) in _modes)
            {
                if (VfsPath.IsSameOrDescendant(path, oldPath, _caseSensitive)
                    || (newPath is not null && VfsPath.IsSameOrDescendant(path, newPath, _caseSensitive)))
                    next = next.Remove(path);
            }

            if (newPath is not null)
            {
                foreach ((string path, int mode) in _modes)
                    if (VfsPath.IsSameOrDescendant(path, oldPath, _caseSensitive))
                        next = next.SetItem(newPath + path[oldPath.Length..], mode);
            }

            if (ReferenceEquals(next, _modes))
                return;

            Volatile.Write(ref _modes, next);
            try
            {
                Save(next);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(error, "The local POSIX permissions could not be updated after a namespace change.");
            }
        }
    }

    private void Save(ImmutableDictionary<string, int> modes) =>
        AtomicFile.WriteJson(_file, new Document(_identity, new Dictionary<string, int>(modes)), Json);
}

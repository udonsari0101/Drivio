using Microsoft.Win32.SafeHandles;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Content;

/// <summary>A one-open, disk-backed snapshot of an exported cloud-native document.</summary>
internal sealed class NativeExportFile : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _path;
    private int _disposed;

    public NativeExportFile(string path, FileStream stream)
    {
        _path = path;
        _stream = stream;
        Length = stream.Length;
    }

    public long Length { get; }

    public SafeFileHandle Handle => _stream.SafeFileHandle;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stream.Dispose();
        AtomicFile.TryDelete(_path);
    }
}

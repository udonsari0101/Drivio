using Drivio.Engine.Platform;

namespace Drivio.Engine.Stores;

/// <summary>
/// Reading and atomically replacing small documents: the new content goes to a temporary file beside the
/// target and is flushed to the disk; the document in force becomes the last good copy; the temporary file
/// is renamed over the target. A process that dies at any point leaves the old or the new document.
/// </summary>
internal static class AtomicFile
{
    /// <summary>The largest document read, in bytes (64 MiB). Larger files are treated as unreadable.</summary>
    public const int MaxDocumentBytes = 64 * 1024 * 1024;

    /// <summary>Reads a whole file.</summary>
    /// <returns>The content, or <see langword="null"/> when the file does not exist.</returns>
    /// <exception cref="IOException">The file cannot be read or is larger than <paramref name="maxBytes"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be read.</exception>
    public static async Task<byte[]?> ReadAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (FileErrors.IsNotFound(exception))
        {
            return null;
        }

        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > maxBytes)
            {
                throw new IOException($"The file is larger than {maxBytes} bytes.");
            }

            byte[] buffer = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer;
        }
    }

    /// <summary>Reads a whole file synchronously.</summary>
    /// <returns>The content, or <see langword="null"/> when the file does not exist.</returns>
    public static byte[]? Read(string path, int maxBytes)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        }
        catch (Exception exception) when (FileErrors.IsNotFound(exception))
        {
            return null;
        }

        using (stream)
        {
            if (stream.Length > maxBytes)
            {
                throw new IOException($"The file is larger than {maxBytes} bytes.");
            }

            byte[] buffer = new byte[(int)stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }
    }

    /// <summary>Replaces a document atomically.</summary>
    /// <param name="target">The document.</param>
    /// <param name="temporary">The temporary file beside it; a left-over file of that name is overwritten.</param>
    /// <param name="backup">The last good copy; <see langword="null"/> keeps none.</param>
    /// <param name="content">The new content.</param>
    /// <param name="keepCurrentAsBackup">True when the document in force is usable and is to become the last good copy; false leaves the last good copy as it is.</param>
    /// <param name="cancellationToken">Cancels the call before the target is replaced; the temporary file is removed.</param>
    public static async Task WriteAsync(
        string target, string temporary, string? backup, ReadOnlyMemory<byte> content, bool keepCurrentAsBackup, CancellationToken cancellationToken)
    {
        try
        {
            var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Replace(target, temporary, backup, keepCurrentAsBackup);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Replaces a document atomically, synchronously, without a last good copy.</summary>
    public static void Write(string target, string temporary, ReadOnlySpan<byte> content)
    {
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Deletes a file; a file that is already gone is fine, any other failure is ignored as well (the caller only cleans up).</summary>
    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            return false;
        }
    }

    private static void Replace(string target, string temporary, string? backup, bool keepCurrentAsBackup)
    {
        if (backup is null || !keepCurrentAsBackup || !File.Exists(target))
        {
            File.Move(temporary, target, overwrite: true);
            return;
        }

        try
        {
            // One call: the document in force becomes the backup, the new one takes its place.
            File.Replace(temporary, target, backup, ignoreMetadataErrors: true);
        }
        catch (IOException) when (File.Exists(temporary) && File.Exists(target))
        {
            // File systems without the replace primitive: copy the document in force, then rename.
            File.Copy(target, backup, overwrite: true);
            File.Move(temporary, target, overwrite: true);
        }
    }
}

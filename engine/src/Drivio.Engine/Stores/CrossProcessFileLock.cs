using Drivio.Engine.Platform;

namespace Drivio.Engine.Stores;

/// <summary>
/// A lock shared by every process of the same user that writes a configuration document: an exclusively
/// opened lock file beside the document, deleted when the lock is released. A process that dies releases
/// it with its handle.
/// </summary>
internal sealed class CrossProcessFileLock : IDisposable
{
    /// <summary>The suffix of the lock file appended to the document's path.</summary>
    public const string Suffix = ".lock";

    private readonly FileStream _stream;

    private CrossProcessFileLock(FileStream stream)
    {
        _stream = stream;
    }

    /// <summary>Takes the lock of a document.</summary>
    /// <param name="documentPath">The document; its folder must exist.</param>
    /// <param name="timeout">How long to wait for another holder.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The lock, or <see langword="null"/> when it could not be taken in time.</returns>
    public static async Task<CrossProcessFileLock?> AcquireAsync(string documentPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        string path = documentPath + Suffix;
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        int delay = 5;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                return new CrossProcessFileLock(stream);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && !FileErrors.IsNotFound(exception))
            {
                // Held by another process, or being deleted by its last holder.
            }

            if (Environment.TickCount64 >= deadline)
            {
                return null;
            }

            await Task.Delay(delay + Random.Shared.Next(delay), cancellationToken).ConfigureAwait(false);
            delay = Math.Min(delay * 2, 100);
        }
    }

    /// <summary>Releases the lock and deletes the lock file.</summary>
    public void Dispose() => _stream.Dispose();
}

using System.Text.Json;

namespace Drivio.Vfs.Common;

/// <summary>Writes small state files so that a crash leaves the old or the new content, never half of one.</summary>
/// <remarks>
/// Thread-safe: every write goes through its own temporary file (<c>&lt;name&gt;.&lt;random&gt;.tmp</c> next to the
/// target), so two writers of the same file never meet on the temporary file; the last replace wins. Callers that
/// need a defined order between writers of one file serialise them themselves. The final replace is retried for a
/// moment when another program (a virus scanner, the indexer) briefly holds the target or the temporary file.
/// </remarks>
internal static class AtomicFile
{
    /// <summary>The extension of temporary files; leftovers of a crash are deleted by <see cref="DeleteLeftovers"/>.</summary>
    public const string TemporaryExtension = ".tmp";

    /// <summary>
    /// How often the final replace is tried. Several writers of one file (and a scanner opening the new file)
    /// can keep the target "pending delete" for a few milliseconds each; the attempts span about a second.
    /// </summary>
    private const int ReplaceAttempts = 50;

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions options)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, options);
        WriteAllBytes(path, bytes);
    }

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N")[..12] + TemporaryExtension;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            Replace(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static T? ReadJson<T>(string path, JsonSerializerOptions options)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), options);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Deletes the temporary files an interrupted write left in a folder.</summary>
    /// <param name="directory">The folder.</param>
    /// <returns>The number of files deleted.</returns>
    public static int DeleteLeftovers(string directory)
    {
        int deleted = 0;
        try
        {
            foreach (string leftover in Directory.EnumerateFiles(directory, "*" + TemporaryExtension))
            {
                if (TryDelete(leftover))
                    deleted++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder is gone or unreadable; nothing to clean.
        }

        return deleted;
    }

    private static void Replace(string source, string destination)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < ReplaceAttempts && IsTransient(ex))
            {
                // A short, growing pause with jitter, so that writers that collided do not retry in step.
                Thread.Sleep(Math.Min(2 * attempt, 25) + Random.Shared.Next(0, 5));
            }
        }
    }

    /// <summary>Sharing and lock violations, and the access refusal Windows reports while a replaced file is still open for deletion.</summary>
    private static bool IsTransient(Exception exception) => exception switch
    {
        UnauthorizedAccessException => true,
        IOException io => (io.HResult & 0xFFFF) is 32 or 33,
        _ => false,
    };
}

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The sizes the provider transfers with. <see cref="Default"/> follows the service's documentation; tests
/// use smaller values so that sessions and batches are exercised with small files.
/// </summary>
internal sealed record DropboxTuning
{
    /// <summary>The values of the service.</summary>
    public static DropboxTuning Default { get; } = new();

    /// <summary>Largest body of one content request (<c>files/upload</c>, every upload-session request).</summary>
    public long MaxRequestBody { get; init; } = DropboxConstants.MaxRequestBodySize;

    /// <summary>The part size the provider asks callers of upload sessions to use.</summary>
    public long PreferredPartSize { get; init; } = DropboxConstants.PreferredPartSize;

    /// <summary>The chunk an upload of unknown length is cut into (read into memory, one chunk at a time).</summary>
    public int StreamChunkSize { get; init; } = 8 * 1024 * 1024;

    /// <summary>Largest number of entries of one batch request.</summary>
    public int MaxBatchEntries { get; init; } = DropboxConstants.MaxBatchEntries;
}

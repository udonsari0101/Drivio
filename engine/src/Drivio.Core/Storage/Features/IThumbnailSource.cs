namespace Drivio.Core.Storage;

/// <summary>A thumbnail or preview image rendered by the service.</summary>
/// <remarks>The caller owns <see cref="Content"/> and disposes it (or this object) promptly.</remarks>
public sealed class ThumbnailContent : IAsyncDisposable
{
    /// <summary>Wraps an image stream.</summary>
    /// <param name="content">Forward-only stream of the encoded image.</param>
    /// <param name="mimeType">MIME type of the image, for example <c>image/jpeg</c>.</param>
    /// <param name="length">Size of the image in bytes when known.</param>
    public ThumbnailContent(Stream content, string mimeType, long? length = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrEmpty(mimeType);
        Content = content;
        MimeType = mimeType;
        Length = length;
    }

    /// <summary>The encoded image.</summary>
    public Stream Content { get; }

    /// <summary>MIME type of the image.</summary>
    public string MimeType { get; }

    /// <summary>Size in bytes; <c>null</c> when unknown.</summary>
    public long? Length { get; }

    /// <summary>Disposes <see cref="Content"/>.</summary>
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>The size of thumbnail wanted.</summary>
/// <param name="MaxWidth">Largest width in pixels; greater than zero.</param>
/// <param name="MaxHeight">Largest height in pixels; greater than zero.</param>
/// <remarks>The service picks its closest rendition that is not smaller than the box where it has one, else its largest; the image is never upscaled locally.</remarks>
public sealed record ThumbnailRequest(int MaxWidth, int MaxHeight);

/// <summary>
/// Thumbnails and previews rendered by the service, so that the shell can show them without downloading the
/// file. Feature of providers with <see cref="ProviderCapabilities.Thumbnails"/>; obtained through
/// <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// Items for which the service has a rendition carry <see cref="ItemFlags.HasThumbnail"/> when the listing
/// tells. Whether thumbnails are used at all is the per-drive "file preview" option, decided by the engine.
/// </remarks>
public interface IThumbnailSource : IStorageFeature
{
    /// <summary>Largest edge, in pixels, the service renders; <c>null</c> when unknown.</summary>
    int? MaxPixelSize { get; }

    /// <summary>
    /// Opens the service's rendition of an item.
    /// </summary>
    /// <returns>The image, or <c>null</c> when the service has no rendition for this item (never a "not found" failure for that case).</returns>
    /// <param name="item">Handle of the file.</param>
    /// <param name="request">Wanted size.</param>
    /// <param name="cancellationToken">Cancels opening the stream.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the item itself is gone, or a connection-level kind.</exception>
    Task<ThumbnailContent?> OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken);
}

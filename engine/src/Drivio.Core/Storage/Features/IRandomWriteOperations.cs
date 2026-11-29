namespace Drivio.Core.Storage;

/// <summary>
/// In-place changes of an existing remote file: rewriting a range, appending, and changing the length, each
/// without sending the rest of the content again. Gates: <see cref="ProviderCapabilities.RandomWrite"/> for
/// <see cref="WriteAtAsync"/> and <see cref="SetLengthAsync"/>, <see cref="ProviderCapabilities.Append"/> for
/// <see cref="AppendAsync"/>. Obtained through <see cref="IStorageProvider.GetFeature{TFeature}"/>; returned
/// when at least one of the two flags is set, and a member whose flag is absent fails with
/// <see cref="StorageErrorKind.NotSupported"/>.
/// </summary>
/// <remarks>
/// <para><b>Use.</b> The virtual file system uses these members to save a change of a large file that
/// touched a few ranges, instead of uploading the whole staged file. It decides per change; a whole-file
/// upload through <see cref="IStorageProvider.UploadAsync"/> or an upload session is always correct.</para>
/// <para><b>No atomicity.</b> A call that fails part-way may leave the file partly changed: the store has no
/// transaction around an in-place write. The caller keeps its staged copy until the call succeeded and then
/// compares the returned <see cref="StorageItem.Size"/> with what it expects; on any doubt it falls back to a
/// whole-file upload. Readers of the remote file may see a change half done.</para>
/// <para><b>No precondition.</b> The members take no version condition. A caller that must not overwrite a
/// remote change reads the item (<see cref="IStorageProvider.TryGetItemAsync"/>) first and compares
/// <see cref="StorageItem.Version"/>; the remaining race is that of any store without
/// <see cref="ProviderCapabilities.ConditionalWrite"/>.</para>
/// <para><b>Result.</b> Each member returns the item as the store reports it afterwards: new size, new
/// version, new modification time. Threading, cancellation and failure rules are those of
/// <see cref="IStorageProvider"/>; cancellation may leave the range partly written.</para>
/// </remarks>
public interface IRandomWriteOperations : IStorageFeature
{
    /// <summary>
    /// Writes <paramref name="length"/> bytes of <paramref name="content"/> into the file, starting at
    /// <paramref name="offset"/>, overwriting what is there. Writing beyond the end extends the file; a gap
    /// between the old end and <paramref name="offset"/> reads as zero bytes. Gate:
    /// <see cref="ProviderCapabilities.RandomWrite"/>.
    /// </summary>
    /// <param name="file">Handle of an existing file.</param>
    /// <param name="offset">Zero-based position of the first byte to write; not negative.</param>
    /// <param name="content">The bytes, read from its current position; not disposed by the provider.</param>
    /// <param name="length">How many bytes to take from <paramref name="content"/>; not negative.</param>
    /// <param name="progress">Receives the number of bytes sent so far; <c>null</c> for none.</param>
    /// <param name="cancellationToken">Cancels the write; the range may then be partly written.</param>
    /// <returns>The file as reported after the write.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> or <paramref name="length"/> is negative.</exception>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> without the capability; <see cref="StorageErrorKind.NotFound"/>,
    /// <see cref="StorageErrorKind.Locked"/>, <see cref="StorageErrorKind.ReadOnly"/>,
    /// <see cref="StorageErrorKind.QuotaExceeded"/>, <see cref="StorageErrorKind.TooLarge"/>, or a
    /// connection-level kind.
    /// </exception>
    Task<StorageItem> WriteAtAsync(ItemId file, long offset, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Appends the bytes of <paramref name="content"/> to the end of the file. Gate:
    /// <see cref="ProviderCapabilities.Append"/>.
    /// </summary>
    /// <param name="file">Handle of an existing file.</param>
    /// <param name="content">The bytes, read from its current position to its end or for <paramref name="length"/> bytes; not disposed by the provider.</param>
    /// <param name="length">How many bytes to append; <c>null</c> to read <paramref name="content"/> to its end.</param>
    /// <param name="progress">Receives the number of bytes sent so far; <c>null</c> for none.</param>
    /// <param name="cancellationToken">Cancels the append; part of the bytes may then be appended.</param>
    /// <returns>The file as reported after the append.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="StorageException">As for <see cref="WriteAtAsync"/>.</exception>
    Task<StorageItem> AppendAsync(ItemId file, Stream content, long? length, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the length of the file: a shorter length cuts the end off, a longer one adds zero bytes. Gate:
    /// <see cref="ProviderCapabilities.RandomWrite"/>.
    /// </summary>
    /// <param name="file">Handle of an existing file.</param>
    /// <param name="length">The new length in bytes; not negative.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The file as reported afterwards.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="StorageException">As for <see cref="WriteAtAsync"/>.</exception>
    Task<StorageItem> SetLengthAsync(ItemId file, long length, CancellationToken cancellationToken);
}

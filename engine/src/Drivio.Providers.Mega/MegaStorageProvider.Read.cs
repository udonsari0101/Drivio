using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

internal sealed partial class MegaStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// The download address comes from <c>g</c> and is reused for a while; the storage server is asked for
    /// the encrypted bytes from the 16-byte block that contains <paramref name="offset"/>, and the stream
    /// decrypts them (AES-CTR). A read of the whole file from its start also checks the content against the
    /// MAC in the file key and fails with <see cref="StorageErrorKind.Integrity"/> at the end when it does
    /// not match. <see cref="ReadOptions.IfVersion"/> needs no check: a file's content never changes under its handle.
    /// </remarks>
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The length must not be negative.");
        }

        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ReadOptions.Default;
        if (options.ExportMimeType is not null)
        {
            throw StorageException.NotSupported("exporting a file of this storage");
        }

        MegaNode node = RequireVisible(connection.Tree, file);
        if (!node.IsFile)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        long end = length is { } count ? Math.Min(node.Size, offset + Math.Min(count, long.MaxValue - offset)) : node.Size;
        if (offset >= node.Size || end <= offset)
        {
            return new MemoryStream([], writable: false);
        }

        return await OpenContentAsync(connection, node, offset, end, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the decrypted bytes <c>[offset, end)</c> of a file.</summary>
    internal async Task<Stream> OpenContentAsync(MegaConnection connection, MegaNode node, long offset, long end, CancellationToken cancellationToken)
    {
        long aligned = offset - (offset % 16);
        bool whole = offset == 0 && end == node.Size;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Uri address = await GetDownloadAddressAsync(connection, node, refresh: attempt > 0, cancellationToken).ConfigureAwait(false);
            HttpResponseMessage? response = await connection.Api.OpenContentAsync(address, aligned, end - 1, node.Handle, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                connection.ForgetDownloadAddress(node.Handle);
                continue;
            }

            try
            {
                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new MegaReadStream(response, body, node, aligned, (int)(offset - aligned), end - offset, whole, _logger);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        throw new StorageException(StorageErrorKind.Transient, "MEGA download: the storage server refused two fresh addresses.") { ItemId = new ItemId(node.Handle) };
    }

    /// <summary>A download address of a file (<c>g</c>), from the cache unless a fresh one is wanted.</summary>
    private async Task<Uri> GetDownloadAddressAsync(MegaConnection connection, MegaNode node, bool refresh, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        if (!refresh && connection.GetDownloadAddress(node.Handle, now) is { } cached)
        {
            return cached;
        }

        Uri address = await connection.Api.CommandAsync(
            new JsonObject { ["a"] = "g", ["g"] = 1, ["n"] = node.Handle, ["ssl"] = 2 },
            MegaErrorContext.Download,
            result =>
            {
                JsonElement? url = MegaJson.Get(result, "g");
                string? text = url switch
                {
                    { ValueKind: JsonValueKind.String } single => single.GetString(),
                    { ValueKind: JsonValueKind.Array } list when list.GetArrayLength() == 1 => list[0].GetString(),
                    { ValueKind: JsonValueKind.Array } => throw new StorageException(
                        StorageErrorKind.NotSupported,
                        "MEGA g: the file is stored in parts across several servers, which this provider does not read.")
                    {
                        ItemId = new ItemId(node.Handle),
                        ProviderCode = "raid",
                    },
                    _ => null,
                };

                return Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed) && parsed.Scheme is "http" or "https"
                    ? parsed
                    : throw MegaApi.InvalidAnswer("g");
            },
            cancellationToken,
            node.Handle).ConfigureAwait(false);

        connection.SetDownloadAddress(node.Handle, address, now + MegaConstants.DownloadUrlLifetime);
        return address;
    }

    /// <summary>
    /// Computes the CRC part of the fingerprint of a file that has none, from its content: the whole
    /// content for small files, the sampled blocks otherwise.
    /// </summary>
    private async Task<byte[]> ComputeCrcAsync(MegaNode node, CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        IReadOnlyList<(long Offset, int Length)> ranges = MegaFingerprint.SampleRanges(node.Size);
        var samples = new Dictionary<long, byte[]>();
        foreach ((long offset, int count) in ranges)
        {
            if (samples.ContainsKey(offset))
            {
                continue;
            }

            Stream stream = await OpenContentAsync(connection, node, offset, offset + count, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[count];
                await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
                samples[offset] = buffer;
            }
        }

        return MegaFingerprint.ComputeCrc(node.Size, (offset, count) => samples[offset].AsSpan(0, count));
    }
}

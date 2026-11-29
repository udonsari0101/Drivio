using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// The content digest Mail.ru Cloud keys file content by (20 bytes, written as 40 hexadecimal digits).
/// </summary>
/// <remarks>
/// <para>
/// Content of at most 20 bytes is its own digest: the bytes, right-padded with zero bytes to 20. Longer
/// content is digested with SHA-1 over the ASCII text <c>mrCloud</c>, the content, and the content's length
/// as a decimal number without padding.
/// </para>
/// <para>
/// Source: the service publishes no specification. The algorithm is the one the open-source rclone client
/// documents for this service ("mailru hash", rclone documentation and its <c>mrhash</c> package, with test
/// vectors that this package's tests repeat). Because the digest is not a standard primitive, items report it
/// as <see cref="Drivio.Core.Storage.HashAlgorithms.ServiceSpecific"/>.
/// </para>
/// <para>Not thread-safe; one instance digests one stream.</para>
/// </remarks>
internal sealed class MailRuHash : IDisposable
{
    /// <summary>Length of the digest in bytes.</summary>
    public const int Size = 20;

    /// <summary>The digest of empty content: 40 zeros.</summary>
    public static readonly string Empty = new('0', Size * 2);

    private static readonly byte[] Prefix = Encoding.ASCII.GetBytes("mrCloud");

    private readonly IncrementalHash _sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
    private readonly byte[] _small = new byte[Size];
    private long _total;

    /// <summary>Starts a digest.</summary>
    public MailRuHash() => _sha1.AppendData(Prefix);

    /// <summary>The number of content bytes digested so far.</summary>
    public long Length => _total;

    /// <summary>Adds content.</summary>
    /// <param name="data">The next bytes of the content.</param>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (_total < Size)
        {
            int copy = (int)Math.Min(Size - _total, data.Length);
            data[..copy].CopyTo(_small.AsSpan((int)_total));
        }

        _sha1.AppendData(data);
        _total += data.Length;
    }

    /// <summary>The digest of the content appended so far, as 40 upper-case hexadecimal digits. Can be called once.</summary>
    public string Finish()
    {
        if (_total <= Size)
        {
            return Convert.ToHexString(_small);
        }

        _sha1.AppendData(Encoding.ASCII.GetBytes(_total.ToString(CultureInfo.InvariantCulture)));
        return Convert.ToHexString(_sha1.GetHashAndReset());
    }

    /// <summary>The digest of a complete content.</summary>
    /// <param name="content">The content.</param>
    /// <returns>40 upper-case hexadecimal digits.</returns>
    public static string Compute(ReadOnlySpan<byte> content)
    {
        using var hash = new MailRuHash();
        hash.Append(content);
        return hash.Finish();
    }

    /// <summary>
    /// Digests exactly <paramref name="length"/> bytes of a seekable stream from its current position and puts
    /// the position back where it was.
    /// </summary>
    /// <param name="stream">A seekable stream.</param>
    /// <param name="length">How many bytes to digest.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <returns>The digest, or <c>null</c> when the stream ended before <paramref name="length"/> bytes.</returns>
    public static async Task<string?> ComputeAsync(Stream stream, long length, CancellationToken cancellationToken)
    {
        long start = stream.Position;
        using var hash = new MailRuHash();
        byte[] buffer = new byte[81920];
        long remaining = length;
        try
        {
            while (remaining > 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                hash.Append(buffer.AsSpan(0, read));
                remaining -= read;
            }

            return hash.Finish();
        }
        finally
        {
            stream.Position = start;
        }
    }

    /// <summary>Whether a text is a digest in the service's notation (40 hexadecimal digits, any case).</summary>
    /// <param name="text">The text.</param>
    public static bool IsValid(string? text)
    {
        if (text is not { Length: Size * 2 })
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public void Dispose() => _sha1.Dispose();
}

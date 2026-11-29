using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>
/// What an FTP upload session needs to be re-attached: where the parts are collected, where the file goes,
/// and the options of the upload. Serialised into <see cref="IUploadSession.ResumeToken"/>; holds no secret.
/// </summary>
internal sealed record FtpUploadTicket
{
    private const string Prefix = "ftp-upload-1.";

    /// <summary>The hidden file below the drive's root that collects the parts.</summary>
    public required string Temporary { get; init; }

    /// <summary>The file below the drive's root that the upload replaces or creates.</summary>
    public required string Target { get; init; }

    /// <summary>Whether <see cref="Target"/> is an existing file whose content is replaced (as opposed to a new child).</summary>
    public bool ReplacesExisting { get; init; }

    /// <summary>The conflict rule for a new child.</summary>
    public ConflictPolicy Conflict { get; init; }

    /// <summary>The total length, when it was known; -1 otherwise.</summary>
    public long TotalLength { get; init; } = -1;

    /// <summary>The modification time to set, as UTC ticks; 0 for none.</summary>
    public long ModifiedTicks { get; init; }

    /// <summary>The creation time to set, as UTC ticks; 0 for none.</summary>
    public long CreatedTicks { get; init; }

    /// <summary>Encodes the ticket as a resume token.</summary>
    public string ToToken()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", Temporary);
            writer.WriteString("p", Target);
            writer.WriteBoolean("x", ReplacesExisting);
            writer.WriteNumber("c", (int)Conflict);
            writer.WriteNumber("l", TotalLength);
            writer.WriteNumber("m", ModifiedTicks);
            writer.WriteNumber("r", CreatedTicks);
            writer.WriteEndObject();
        }

        return Prefix + Base64Url.EncodeToString(buffer.ToArray());
    }

    /// <summary>Decodes a resume token; <c>null</c> when it is not one of this provider's tokens.</summary>
    public static FtpUploadTicket? FromToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            byte[] json = Base64Url.DecodeFromChars(token.AsSpan(Prefix.Length));
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            string? temporary = root.GetProperty("t").GetString();
            string? target = root.GetProperty("p").GetString();
            if (string.IsNullOrEmpty(temporary) || string.IsNullOrEmpty(target) || temporary[0] != '/' || target[0] != '/')
            {
                return null;
            }

            int conflict = root.GetProperty("c").GetInt32();
            return new FtpUploadTicket
            {
                Temporary = temporary,
                Target = target,
                ReplacesExisting = root.GetProperty("x").GetBoolean(),
                Conflict = Enum.IsDefined((ConflictPolicy)conflict) ? (ConflictPolicy)conflict : ConflictPolicy.Replace,
                TotalLength = root.GetProperty("l").GetInt64(),
                ModifiedTicks = root.GetProperty("m").GetInt64(),
                CreatedTicks = root.GetProperty("r").GetInt64(),
            };
        }
        catch (Exception exception) when (exception is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The modification time to set, or <c>null</c>.</summary>
    public DateTimeOffset? Modified => ModifiedTicks > 0 ? new DateTimeOffset(ModifiedTicks, TimeSpan.Zero) : null;

    /// <summary>The creation time to set, or <c>null</c>.</summary>
    public DateTimeOffset? Created => CreatedTicks > 0 ? new DateTimeOffset(CreatedTicks, TimeSpan.Zero) : null;
}

/// <summary>
/// An upload in parts: the parts are appended (<c>APPE</c>) to a hidden file next to the target, which is
/// renamed over the target on <see cref="CompleteAsync"/>. The hidden file is the session's state on the
/// server, so the session continues after a dropped connection (the committed length is read back with
/// <c>SIZE</c>) and after a restart of the process (through <see cref="ResumeToken"/>).
/// </summary>
/// <remarks>
/// Parts are sent one at a time in ascending order. A part may be sent again after a failure: bytes the
/// server already has are skipped, the rest is appended.
/// </remarks>
internal sealed class FtpUploadSession : IUploadSession
{
    private readonly FtpStorageProvider _provider;
    private readonly FtpUploadTicket _ticket;
    private long _committed;
    private bool _uncertain;
    private bool _finished;
    private int _busy;

    internal FtpUploadSession(FtpStorageProvider provider, FtpUploadTicket ticket, long committed)
    {
        _provider = provider;
        _ticket = ticket;
        _committed = committed;
        ResumeToken = ticket.ToToken();
    }

    /// <inheritdoc />
    public string? ResumeToken { get; }

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    /// <summary>The ticket of the session.</summary>
    internal FtpUploadTicket Ticket => _ticket;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        cancellationToken.ThrowIfCancellationRequested();
        using Busy busy = Enter();
        if (_uncertain)
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        long committed = CommittedBytes;
        if (offset > committed)
        {
            throw new StorageException(
                StorageErrorKind.Conflict,
                string.Create(CultureInfo.InvariantCulture, $"The part at {offset} does not follow the {committed} bytes the server has."));
        }

        long skip = committed - offset;
        if (skip >= length && !(length == 0 && committed == 0))
        {
            return;
        }

        await SkipAsync(content, skip, cancellationToken).ConfigureAwait(false);
        try
        {
            await _provider.WriteSessionPartAsync(_ticket, content, length - skip, append: committed > 0, progress, skip, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _committed, offset + length);
        }
        catch (StorageException exception) when (exception.Data.Contains("ftp.refusedBeforeData"))
        {
            throw;
        }
        catch
        {
            _uncertain = true;
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Busy busy = Enter();
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return CommittedBytes;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Busy busy = Enter();
        if (_uncertain)
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_ticket.TotalLength >= 0 && CommittedBytes != _ticket.TotalLength)
        {
            throw StorageException.Integrity(string.Create(CultureInfo.InvariantCulture, $"{CommittedBytes} of {_ticket.TotalLength} bytes were sent"));
        }

        try
        {
            StorageItem item = await _provider.CompleteSessionAsync(_ticket, CommittedBytes, cancellationToken).ConfigureAwait(false);
            _finished = true;
            return item;
        }
        catch (StorageException exception) when (!exception.IsTransient && exception.Kind != StorageErrorKind.Integrity)
        {
            _finished = true;
            await _provider.AbortSessionAsync(_ticket, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (_finished)
        {
            return;
        }

        using Busy busy = Enter();
        await _provider.AbortSessionAsync(_ticket, cancellationToken).ConfigureAwait(false);
        _finished = true;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        long? size = await _provider.QuerySessionLengthAsync(_ticket, cancellationToken).ConfigureAwait(false);
        if (size is null)
        {
            if (CommittedBytes > 0)
            {
                _finished = true;
                throw StorageException.SessionExpired();
            }

            size = 0;
        }

        Interlocked.Exchange(ref _committed, size.Value);
        _uncertain = false;
    }

    private static async Task SkipAsync(Stream content, long count, CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return;
        }

        if (content.CanSeek)
        {
            content.Seek(count, SeekOrigin.Current);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (count > 0)
            {
                int read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw StorageException.Integrity("the part ended before the bytes the server already has");
                }

                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Busy Enter()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The upload session is finished.");
        }

        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            throw new InvalidOperationException("The upload session is already in use; its calls must not overlap.");
        }

        return new Busy(this);
    }

    private readonly struct Busy(FtpUploadSession session) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref session._busy, 0);
    }
}

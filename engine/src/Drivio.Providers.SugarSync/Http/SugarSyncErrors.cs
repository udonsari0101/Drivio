using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync.Http;

/// <summary>What a failed request was about, for the parts of the mapping that depend on it.</summary>
internal enum SugarSyncErrorContext
{
    /// <summary>Reading or deleting an existing resource: 400 means the resource address is not (any more) valid.</summary>
    Item = 0,

    /// <summary>A request that carries a new display name (create, rename, copy): 400 means the name was refused.</summary>
    Name = 1,

    /// <summary>A request that carries content: 400 has no narrower meaning.</summary>
    Content = 2,
}

/// <summary>
/// Turns failed answers of the service into <see cref="StorageException"/>s.
/// </summary>
/// <remarks>
/// The service documents 400 (bad request), 401 (authorization required, also for an expired access token),
/// 403 (forbidden), 404 (not found) and 5xx (server error). The shared HTTP table of the contracts
/// (<see cref="StorageErrorKindExtensions.FromHttpStatus"/>) is refined where the service gives a status a narrower
/// meaning: 400 by what the request was about (<see cref="SugarSyncErrorContext"/>), 403 on a change inside a
/// read-only received share as <see cref="StorageErrorKind.ReadOnly"/>, and 502 as a passing failure.
/// </remarks>
internal static class SugarSyncErrors
{
    private const int MaxBodyBytes = 8192;

    /// <summary>Builds the failure of an answer and disposes nothing.</summary>
    /// <param name="response">The failed answer; its body is read (bounded).</param>
    /// <param name="operation">Short description without names or secrets.</param>
    /// <param name="item">The item the request was about.</param>
    /// <param name="context">What the request was about.</param>
    /// <param name="readOnlyShare">The request changes something inside a read-only received share.</param>
    /// <param name="clock">The clock for a dated <c>Retry-After</c>.</param>
    /// <param name="cancellationToken">Cancels reading the body.</param>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        ItemId? item,
        SugarSyncErrorContext context,
        bool readOnlyShare,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        string? body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return FromStatus((int)response.StatusCode, operation, item, context, readOnlyShare, RetryAfter(response, clock), SugarSyncXml.ErrorMessage(body, SugarSyncConstants.MaxProviderMessageLength));
    }

    /// <summary>The mapping itself, without I/O.</summary>
    public static StorageException FromStatus(
        int status,
        string operation,
        ItemId? item,
        SugarSyncErrorContext context,
        bool readOnlyShare,
        TimeSpan? retryAfter,
        string? providerMessage)
    {
        StorageErrorKind kind = status switch
        {
            400 => context switch
            {
                SugarSyncErrorContext.Item => StorageErrorKind.NotFound,
                SugarSyncErrorContext.Name => StorageErrorKind.InvalidName,
                _ => StorageErrorKind.Unknown,
            },
            403 when readOnlyShare => StorageErrorKind.ReadOnly,
            502 => StorageErrorKind.Transient,
            _ => StorageErrorKindExtensions.FromHttpStatus(status, retryAfter is not null),
        };

        if (kind == StorageErrorKind.Unknown && status is >= 500 and <= 599)
        {
            kind = StorageErrorKind.Transient;
        }

        return new StorageException(kind, string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {status}."))
        {
            ProviderCode = status.ToString(CultureInfo.InvariantCulture),
            ProviderMessage = providerMessage,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
        };
    }

    /// <summary>Reads at most a few kilobytes of an error body as text; <c>null</c> when there is none or it cannot be read.</summary>
    public static async Task<string?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null || response.Content.Headers.ContentLength == 0)
        {
            return null;
        }

        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[MaxBodyBytes];
                int total = 0;
                int read;
                while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                }

                return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is StorageException or HttpRequestException or IOException or OperationCanceledException)
        {
            // The status says what went wrong; the body is only detail.
            return null;
        }
    }

    /// <summary>Parses <c>Retry-After</c>: seconds, or a date measured against the answer's own <c>Date</c>.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header.Date is { } date)
        {
            TimeSpan wait = date - (response.Headers.Date ?? clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }
}

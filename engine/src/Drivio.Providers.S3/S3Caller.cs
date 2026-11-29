using Amazon.S3;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Runs requests of the client library for a provider or a form request: the "no progress" time limit, the
/// protocol's own repeats and the mapping of failures.
/// </summary>
/// <remarks>
/// The only repeats are the ones the protocol asks for: once after the server rejected the clock of this
/// computer (the client library records the server's time from every answer, so the repeat is signed with
/// the corrected clock), and once after the service named another region for the bucket.
/// </remarks>
internal sealed class S3Caller
{
    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly Func<bool>? _isDisposed;

    public S3Caller(ProviderContext context, ILogger logger, Func<bool>? isDisposed = null)
    {
        _context = context;
        _logger = logger;
        _clock = context.Clock;
        _isDisposed = isDisposed;
    }

    public TimeProvider Clock => _clock;

    public ILogger Logger => _logger;

    public ProviderContext Context => _context;

    /// <summary>Runs one request.</summary>
    /// <param name="session">The session to use.</param>
    /// <param name="operation">Short description for messages; no keys, no secrets.</param>
    /// <param name="call">The request. Receives the client of the current region and the request's time limit; called again for a repeat.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <param name="item">The item concerned, for the failure.</param>
    /// <param name="errorContext">How to read error codes that depend on context.</param>
    /// <param name="repeatable">Whether the request may be sent a second time (a body that cannot be rewound may not).</param>
    /// <param name="followRegion">Whether a region named by the service may redirect the session.</param>
    public async Task<T> CallAsync<T>(
        S3Session session,
        string operation,
        Func<AmazonS3Client, RequestWatch, Task<T>> call,
        CancellationToken cancellationToken,
        ItemId? item = null,
        S3ErrorContext errorContext = S3ErrorContext.Item,
        bool repeatable = true,
        bool followRegion = true)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var watch = new RequestWatch(session.Settings.RequestTimeout, _clock, cancellationToken);
            var facts = new ResponseFacts();
            S3Transport.Facts.Value = facts;
            try
            {
                return await call(session.Client, watch).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (watch.TimedOut)
            {
                throw StorageException.Timeout(operation, exception);
            }
            catch (ObjectDisposedException exception) when (_isDisposed?.Invoke() ?? false)
            {
                throw new ObjectDisposedException(nameof(S3StorageProvider), exception);
            }
            catch (Exception exception) when (repeatable && attempt == 0 && S3Errors.IsClockSkew(exception))
            {
                S3Log.ClockSkewRetry(_logger);
            }
            catch (Exception exception) when (repeatable && followRegion && attempt == 0
                && S3Errors.IsWrongRegion(exception, facts.BucketRegion, out string? region) && region is not null && TrySwitchRegion(session, region))
            {
                // Repeated in the bucket's region.
            }
            catch (Exception exception)
            {
                throw Attach(S3Errors.Map(exception, operation, item, errorContext, session.Bucket), facts);
            }
            finally
            {
                S3Transport.Facts.Value = null;
            }
        }
    }

    /// <summary>Keeps the region the service named with a failure, for callers that search for the bucket's region.</summary>
    private static StorageException Attach(StorageException exception, ResponseFacts facts)
    {
        if (facts.BucketRegion is { Length: > 0 } region)
        {
            exception.Data[BucketRegionKey] = region;
        }

        return exception;
    }

    /// <summary>The key under which a failure's <see cref="Exception.Data"/> carries the region the service named.</summary>
    public const string BucketRegionKey = "s3.bucketRegion";

    /// <summary>The region the service named with a failure (header or error text), when it did.</summary>
    public static string? NamedRegion(StorageException exception) =>
        exception.Data[BucketRegionKey] as string
        ?? (S3Errors.IsWrongRegion(exception, null, out string? region) ? region : null);

    /// <summary>Points the session at the region the service named, remembering it with the drive.</summary>
    public bool TrySwitchRegion(S3Session session, string region)
    {
        string previous = session.Region;
        if (!session.SwitchRegion(region))
        {
            return false;
        }

        S3Log.RegionCorrected(_logger, previous, region);
        _context.Remember(FieldKeys.Region, region);
        return true;
    }
}

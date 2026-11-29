using System.Collections.Concurrent;

namespace Drivio.Providers.YandexDisk.Api;

/// <summary>A download address of one file together with what the file was when the address was issued.</summary>
/// <param name="Address">The download address.</param>
/// <param name="Size">The file's length at that moment.</param>
/// <param name="Version">The file's version at that moment (<see cref="Drivio.Core.Storage.StorageItem.Version"/>).</param>
/// <param name="ExpiresUtc">When the address is no longer reused.</param>
internal sealed record DownloadLink(Uri Address, long? Size, string? Version, DateTimeOffset ExpiresUtc);

/// <summary>
/// Reuses the download address of a file for the ranged reads that follow each other within a short time, so
/// that a file read in many ranges (and in parallel) costs one address request instead of one per range.
/// Requests for the same file share one fetch. Every local change of a file or of a folder above it drops
/// the addresses below it. Thread-safe.
/// </summary>
internal sealed class DownloadLinkCache
{
    private readonly ConcurrentDictionary<string, Task<DownloadLink>> _links = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lifetime;

    public DownloadLinkCache(TimeProvider clock, TimeSpan lifetime)
    {
        _clock = clock;
        _lifetime = lifetime;
    }

    /// <summary>How long an address is reused.</summary>
    public TimeSpan Lifetime => _lifetime;

    /// <summary>
    /// Returns the address of a file: a fresh cached one, a fetch that is already running, or a new fetch. A
    /// failed fetch is not kept.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="fetch">Fetches a new address; runs without the caller's token so that callers sharing it are not cancelled by one of them.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public async Task<DownloadLink> GetAsync(string path, Func<Task<DownloadLink>> fetch, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_links.TryGetValue(path, out Task<DownloadLink>? existing))
            {
                if (!existing.IsCompleted)
                {
                    // Shares the running fetch, its result and its failure (the caller that started it removes a failure).
                    return await existing.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (existing.IsCompletedSuccessfully && existing.Result.ExpiresUtc > _clock.GetUtcNow())
                {
                    return existing.Result;
                }

                _links.TryRemove(new KeyValuePair<string, Task<DownloadLink>>(path, existing));
                continue;
            }

            Task<DownloadLink> started = Task.Run(fetch, CancellationToken.None);
            if (!_links.TryAdd(path, started))
            {
                // Another caller started one at the same moment; ours still finishes and is observed below.
                _ = started.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                continue;
            }

            try
            {
                return await started.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _links.TryRemove(new KeyValuePair<string, Task<DownloadLink>>(path, started));
                throw;
            }
            catch (OperationCanceledException)
            {
                // The caller stopped waiting; the fetch continues for others and its failure is observed.
                _ = started.ContinueWith(
                    task =>
                    {
                        _ = task.Exception;
                        _links.TryRemove(new KeyValuePair<string, Task<DownloadLink>>(path, task));
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                throw;
            }
        }
    }

    /// <summary>The expiry of an address issued now.</summary>
    public DateTimeOffset NewExpiry() => _clock.GetUtcNow() + _lifetime;

    /// <summary>Drops the address of one file when it is still the given one (an address the server refused).</summary>
    public void Drop(string path, DownloadLink link)
    {
        if (_links.TryGetValue(path, out Task<DownloadLink>? existing) && existing.IsCompletedSuccessfully && ReferenceEquals(existing.Result, link))
        {
            _links.TryRemove(new KeyValuePair<string, Task<DownloadLink>>(path, existing));
        }
    }

    /// <summary>Drops the addresses of a path and of everything below it.</summary>
    public void Invalidate(string path)
    {
        if (_links.IsEmpty)
        {
            return;
        }

        foreach (string key in _links.Keys)
        {
            if (YandexPath.IsSelfOrBelow(path, key))
            {
                _links.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Drops every address.</summary>
    public void Clear() => _links.Clear();
}

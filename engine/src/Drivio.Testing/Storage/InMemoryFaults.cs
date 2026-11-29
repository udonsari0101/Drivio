using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

/// <summary>The remote requests of the in-memory provider, as fault injection names them.</summary>
public enum StorageOperation
{
    /// <summary>Every request.</summary>
    Any = 0,

    /// <summary><see cref="IStorageProvider.ConnectAsync"/>.</summary>
    Connect,

    /// <summary><see cref="IStorageProvider.GetRootAsync"/>.</summary>
    GetRoot,

    /// <summary><see cref="IStorageProvider.TryGetItemAsync"/>.</summary>
    GetItem,

    /// <summary><see cref="IStorageProvider.TryGetChildAsync"/>.</summary>
    GetChild,

    /// <summary>One page request of <see cref="IStorageProvider.ListChildrenAsync"/>.</summary>
    List,

    /// <summary><see cref="IStorageProvider.OpenReadAsync"/> (opening the stream).</summary>
    OpenRead,

    /// <summary>One read from a content stream.</summary>
    Read,

    /// <summary><see cref="IStorageProvider.UploadAsync"/>.</summary>
    Upload,

    /// <summary><see cref="IStorageProvider.CreateFolderAsync"/>.</summary>
    CreateFolder,

    /// <summary><see cref="IStorageProvider.MoveAsync"/>.</summary>
    Move,

    /// <summary><see cref="IStorageProvider.DeleteAsync"/>.</summary>
    Delete,

    /// <summary><see cref="IStorageProvider.BeginUploadAsync"/>.</summary>
    BeginUpload,

    /// <summary><see cref="IStorageProvider.ResumeUploadAsync"/>.</summary>
    ResumeUpload,

    /// <summary><see cref="IUploadSession.WritePartAsync"/>.</summary>
    WritePart,

    /// <summary><see cref="IUploadSession.QueryCommittedAsync"/>.</summary>
    QueryCommitted,

    /// <summary><see cref="IUploadSession.CompleteAsync"/>.</summary>
    CompleteUpload,

    /// <summary><see cref="IUploadSession.AbortAsync"/>.</summary>
    AbortUpload,

    /// <summary><see cref="IStorageProvider.CopyAsync"/>.</summary>
    Copy,

    /// <summary><see cref="IStorageProvider.SetTimesAsync"/>.</summary>
    SetTimes,

    /// <summary><see cref="IStorageProvider.GetSpaceAsync"/>.</summary>
    GetSpace,

    /// <summary><see cref="IStorageProvider.GetAccountAsync"/>.</summary>
    GetAccount,

    /// <summary>The three members of <see cref="IChangeFeed"/>.</summary>
    Changes,

    /// <summary><see cref="IStorageProvider.RefreshSessionAsync"/>.</summary>
    RefreshSession,

    /// <summary>The members of <see cref="ITrashOperations"/>.</summary>
    Trash,

    /// <summary>The members of <see cref="IRevisionOperations"/>.</summary>
    Revisions,

    /// <summary>The members of <see cref="IShareLinkOperations"/>.</summary>
    ShareLinks,

    /// <summary>The members of <see cref="IFileLockOperations"/>.</summary>
    Locks,

    /// <summary>The members of <see cref="ICheckOutOperations"/>.</summary>
    CheckOut,

    /// <summary>The members of <see cref="IBulkOperations"/>.</summary>
    Bulk,

    /// <summary><see cref="IThumbnailSource.OpenThumbnailAsync"/>.</summary>
    Thumbnail,

    /// <summary>The members of <see cref="ICustomCommands"/>.</summary>
    Commands,
}

/// <summary>
/// Fault injection for an <see cref="InMemoryStore"/> and the providers on it: latency, failures by request
/// and count, throttling, connections that drop in the middle of a transfer, sessions that expire, an
/// unreachable or signed-out service. Thread-safe and deterministic: a rule fires by call count, never by chance.
/// </summary>
public sealed class InMemoryFaults
{
    private readonly object _gate = new();
    private readonly List<Rule> _rules = [];
    private readonly List<DropRule> _drops = [];
    private readonly Dictionary<StorageOperation, long> _calls = [];
    private readonly HashSet<int> _unreachableAddresses = [];
    private StorageException? _standing;

    /// <summary>The time every request takes before it does anything. Waited on the store's clock, so a test clock must be advanced. Default none.</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>The time every read from a content stream takes. Default none.</summary>
    public TimeSpan ReadLatency { get; set; }

    /// <summary>While true every request fails with <see cref="StorageErrorKind.Offline"/>, the connect included.</summary>
    public bool IsOffline { get; set; }

    /// <summary>While true every request except the connect fails with <see cref="StorageErrorKind.AuthenticationRequired"/>, and so does <see cref="IStorageProvider.RefreshSessionAsync"/>: the tokens were revoked.</summary>
    public bool IsSignedOut { get; set; }

    /// <summary>Makes the next <paramref name="count"/> requests of one kind fail.</summary>
    /// <param name="operation">The request; <see cref="StorageOperation.Any"/> for all.</param>
    /// <param name="kind">The failure.</param>
    /// <param name="count">How many requests fail; at least 1.</param>
    /// <param name="skip">How many matching requests pass first.</param>
    /// <param name="retryAfter">The wait the failure names, for <see cref="StorageErrorKind.Throttled"/> and the like.</param>
    public void FailNext(StorageOperation operation, StorageErrorKind kind, int count = 1, int skip = 0, TimeSpan? retryAfter = null) =>
        FailNext(operation, () => Create(kind, retryAfter), count, skip);

    /// <summary>Makes the next <paramref name="count"/> requests of one kind fail with an exception the test builds.</summary>
    /// <param name="operation">The request; <see cref="StorageOperation.Any"/> for all.</param>
    /// <param name="failure">Builds the exception for each failing request.</param>
    /// <param name="count">How many requests fail; at least 1.</param>
    /// <param name="skip">How many matching requests pass first.</param>
    public void FailNext(StorageOperation operation, Func<Exception> failure, int count = 1, int skip = 0)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        lock (_gate)
        {
            _rules.Add(new Rule(operation, failure) { Remaining = count, Skip = skip });
        }
    }

    /// <summary>Makes the next <paramref name="count"/> requests of one kind fail as throttled.</summary>
    /// <param name="operation">The request; <see cref="StorageOperation.Any"/> for all.</param>
    /// <param name="retryAfter">The wait the service asks for; <see langword="null"/> when it names none.</param>
    /// <param name="count">How many requests are throttled.</param>
    public void Throttle(StorageOperation operation, TimeSpan? retryAfter, int count = 1) =>
        FailNext(operation, StorageErrorKind.Throttled, count, 0, retryAfter);

    /// <summary>Makes every request fail with one failure until <see cref="Clear"/> or <see cref="FailAlways"/> with <see langword="null"/>.</summary>
    /// <param name="failure">The failure; <see langword="null"/> ends it.</param>
    public void FailAlways(StorageException? failure)
    {
        lock (_gate)
        {
            _standing = failure;
        }
    }

    /// <summary>
    /// Drops the connection in the middle of a transfer: the next download stream fails after it delivered
    /// <paramref name="afterBytes"/> bytes, or the next upload (one-shot or one session part) fails after
    /// the service took that many bytes.
    /// </summary>
    /// <param name="operation"><see cref="StorageOperation.Read"/>, <see cref="StorageOperation.Upload"/> or <see cref="StorageOperation.WritePart"/>.</param>
    /// <param name="afterBytes">Bytes transferred before the drop; not negative.</param>
    /// <param name="count">How many transfers are dropped.</param>
    /// <param name="keepPartial">
    /// For <see cref="StorageOperation.WritePart"/> on a sequential session: the service keeps the bytes it
    /// received (rounded down to the part alignment), which <see cref="IUploadSession.QueryCommittedAsync"/>
    /// then reveals. Otherwise nothing of the broken transfer is kept.
    /// </param>
    public void DropConnection(StorageOperation operation, long afterBytes, int count = 1, bool keepPartial = false)
    {
        if (operation is not (StorageOperation.Read or StorageOperation.Upload or StorageOperation.WritePart))
        {
            throw new ArgumentException("Only reads, uploads and session parts transfer content.", nameof(operation));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(afterBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        lock (_gate)
        {
            _drops.Add(new DropRule(operation, afterBytes, keepPartial) { Remaining = count });
        }
    }

    /// <summary>Makes one of the provider's configured addresses unreachable (or reachable again) at connect time.</summary>
    /// <param name="addressIndex">0 for the primary address, n for the n-th alternate.</param>
    /// <param name="unreachable">True to block it.</param>
    public void SetAddressUnreachable(int addressIndex, bool unreachable = true)
    {
        lock (_gate)
        {
            if (unreachable)
            {
                _unreachableAddresses.Add(addressIndex);
            }
            else
            {
                _unreachableAddresses.Remove(addressIndex);
            }
        }
    }

    /// <summary>Removes every rule and standing failure and resets the switches; the call counters stay.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _rules.Clear();
            _drops.Clear();
            _unreachableAddresses.Clear();
            _standing = null;
        }

        Latency = TimeSpan.Zero;
        ReadLatency = TimeSpan.Zero;
        IsOffline = false;
        IsSignedOut = false;
    }

    /// <summary>How many requests of one kind were made so far, failed ones included.</summary>
    /// <param name="operation">The request; <see cref="StorageOperation.Any"/> for the total.</param>
    /// <returns>The count.</returns>
    public long GetCallCount(StorageOperation operation)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(operation);
        }
    }

    /// <summary>Sets every call counter back to zero.</summary>
    public void ResetCallCounts()
    {
        lock (_gate)
        {
            _calls.Clear();
        }
    }

    internal bool IsAddressUnreachable(int index)
    {
        lock (_gate)
        {
            return _unreachableAddresses.Contains(index);
        }
    }

    /// <summary>Counts the request and returns the failure it is to end with, if any.</summary>
    internal Exception? Next(StorageOperation operation)
    {
        lock (_gate)
        {
            _calls[operation] = _calls.GetValueOrDefault(operation) + 1;
            _calls[StorageOperation.Any] = _calls.GetValueOrDefault(StorageOperation.Any) + 1;

            if (IsOffline)
            {
                return StorageException.Offline("the in-memory service is switched offline");
            }

            if (IsSignedOut && operation != StorageOperation.Connect)
            {
                return StorageException.AuthenticationRequired("the in-memory service revoked the session");
            }

            if (_standing is not null)
            {
                return _standing;
            }

            for (int i = 0; i < _rules.Count; i++)
            {
                Rule rule = _rules[i];
                if (rule.Operation != StorageOperation.Any && rule.Operation != operation)
                {
                    continue;
                }

                if (rule.Skip > 0)
                {
                    rule.Skip--;
                    continue;
                }

                if (--rule.Remaining == 0)
                {
                    _rules.RemoveAt(i);
                }

                return rule.Failure();
            }

            return null;
        }
    }

    /// <summary>Takes the drop rule for the transfer that starts now, if one waits.</summary>
    internal (long AfterBytes, bool KeepPartial)? TakeDrop(StorageOperation operation)
    {
        lock (_gate)
        {
            for (int i = 0; i < _drops.Count; i++)
            {
                DropRule rule = _drops[i];
                if (rule.Operation != operation)
                {
                    continue;
                }

                if (--rule.Remaining == 0)
                {
                    _drops.RemoveAt(i);
                }

                return (rule.AfterBytes, rule.KeepPartial);
            }

            return null;
        }
    }

    internal static StorageException Dropped() =>
        StorageException.Offline("the connection was dropped in the middle of the transfer", new IOException("Connection reset."));

    private static StorageException Create(StorageErrorKind kind, TimeSpan? retryAfter) => kind switch
    {
        StorageErrorKind.Throttled => StorageException.Throttled(retryAfter, "injected"),
        _ => new StorageException(kind, $"Injected failure: {kind}.") { RetryAfter = retryAfter, ProviderCode = "injected" },
    };

    private sealed class Rule(StorageOperation operation, Func<Exception> failure)
    {
        public StorageOperation Operation { get; } = operation;

        public Func<Exception> Failure { get; } = failure;

        public int Remaining { get; set; }

        public int Skip { get; set; }
    }

    private sealed class DropRule(StorageOperation operation, long afterBytes, bool keepPartial)
    {
        public StorageOperation Operation { get; } = operation;

        public long AfterBytes { get; } = afterBytes;

        public bool KeepPartial { get; } = keepPartial;

        public int Remaining { get; set; }
    }
}

using Drivio.Core.Engine;

namespace Drivio.Providers.OAuth.Loopback;

/// <summary>How the wait for a browser sign-in ended.</summary>
public enum BrowserSignInOutcome
{
    /// <summary>The browser came back with the redirect.</summary>
    Completed = 0,

    /// <summary>The user cancelled the wait (<see cref="BrowserSignInWait.Cancel"/>).</summary>
    Cancelled = 1,

    /// <summary>The time limit passed.</summary>
    TimedOut = 2,

    /// <summary>The sign-in failed: the page could not be opened, the callback did not belong to this sign-in, the listener failed.</summary>
    Failed = 3,

    /// <summary>The operation that asked for the sign-in was cancelled; nobody needs the answer any more.</summary>
    Withdrawn = 4,
}

/// <summary>
/// The running wait of one browser sign-in, handed to the <see cref="ISignInBrowserLauncher"/>: it shows when
/// the wait ends, lets the user give more time or give up, and tells how it ended.
/// </summary>
/// <remarks>
/// The engine's interaction layer keeps its "waiting for sign-in" interaction alive until
/// <see cref="Completion"/> finishes, sets the interaction's expiry from <see cref="ExpiresUtc"/>, calls
/// <see cref="TryExtend"/> for the user's "more time" and <see cref="Cancel"/> for the user's "cancel".
/// Thread-safe.
/// </remarks>
public sealed class BrowserSignInWait
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _cancelled = new();
    private readonly CancellationTokenSource _deadline;
    private readonly TaskCompletionSource<BrowserSignInOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DateTimeOffset _latest;
    private DateTimeOffset _expires;
    private bool _ended;

    /// <summary>Starts a wait.</summary>
    /// <param name="clock">The clock of the time limit.</param>
    /// <param name="timeout">The initial time limit; positive.</param>
    public BrowserSignInWait(TimeProvider clock, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _clock = clock;
        StartedUtc = clock.GetUtcNow();
        _expires = StartedUtc + timeout;
        _latest = StartedUtc + (timeout > InteractionLimits.MaxBrowserSignInWait ? timeout : InteractionLimits.MaxBrowserSignInWait);
        _deadline = new CancellationTokenSource(timeout, clock);
    }

    /// <summary>When the wait started (UTC).</summary>
    public DateTimeOffset StartedUtc { get; }

    /// <summary>When the wait gives up unless extended (UTC).</summary>
    public DateTimeOffset ExpiresUtc
    {
        get
        {
            lock (_gate)
            {
                return _expires;
            }
        }
    }

    /// <summary>Finishes with the outcome when the wait has ended, whatever the reason.</summary>
    public Task<BrowserSignInOutcome> Completion => _completion.Task;

    /// <summary>Signalled when the user cancelled.</summary>
    internal CancellationToken CancelledToken => _cancelled.Token;

    /// <summary>Signalled when the time limit passed.</summary>
    internal CancellationToken DeadlineToken => _deadline.Token;

    /// <summary>
    /// Gives the user more time: the wait then ends no earlier than <paramref name="extension"/> from now,
    /// capped at <see cref="InteractionLimits.MaxExtension"/> per call and at
    /// <see cref="InteractionLimits.MaxBrowserSignInWait"/> since the start. Never shortens the wait.
    /// </summary>
    /// <param name="extension">The time wanted from now.</param>
    /// <param name="expiresUtc">The expiry after the call.</param>
    /// <returns><c>false</c> when the wait has already ended or its time limit has passed.</returns>
    public bool TryExtend(TimeSpan extension, out DateTimeOffset expiresUtc)
    {
        lock (_gate)
        {
            expiresUtc = _expires;
            if (_ended || _deadline.IsCancellationRequested)
            {
                return false;
            }

            DateTimeOffset now = _clock.GetUtcNow();
            TimeSpan wanted = extension < TimeSpan.Zero ? TimeSpan.Zero : extension > InteractionLimits.MaxExtension ? InteractionLimits.MaxExtension : extension;
            DateTimeOffset candidate = now + wanted;
            if (candidate > _latest)
            {
                candidate = _latest;
            }

            if (candidate > _expires)
            {
                _expires = candidate;
                _deadline.CancelAfter(candidate - now);
            }

            expiresUtc = _expires;
            return true;
        }
    }

    /// <summary>Gives up: the sign-in fails with <c>AuthenticationCanceled</c> and its listener is released. Does nothing after the end.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }
        }

        // Outside the lock: cancellation runs the waiting sign-in's continuations.
        _cancelled.Cancel();
    }

    /// <summary>Ends the wait with its outcome and releases its timer. Called once by the authorizer.</summary>
    internal void Complete(BrowserSignInOutcome outcome)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            _deadline.Dispose();
        }

        _completion.TrySetResult(outcome);
    }
}

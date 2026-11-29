using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;

namespace Drivio.Engine.Runtime;

/// <summary>Why an interaction ended, from the point of view of the operation that asked.</summary>
internal enum InteractionEndReason
{
    /// <summary>A handler carried it out; the response holds the answer.</summary>
    Answered = 0,

    /// <summary>The user cancelled it (closed the window, pressed cancel, or cancelled the waiting sign-in).</summary>
    UserCancelled = 1,

    /// <summary>Nobody answered in time.</summary>
    TimedOut = 2,

    /// <summary>The operation that asked was cancelled.</summary>
    OperationCancelled = 3,

    /// <summary>The application is locked; questions are not asked.</summary>
    Locked = 4,

    /// <summary>No client can show anything (no handler, or every handler said it cannot).</summary>
    NoHandler = 5,

    /// <summary>A handler tried and failed for a technical reason.</summary>
    Failed = 6,

    /// <summary>The engine is stopping.</summary>
    ShuttingDown = 7,
}

/// <summary>How an interaction ended.</summary>
/// <param name="Reason">Why it ended.</param>
/// <param name="Response">The handler's response, when there was one.</param>
internal sealed record InteractionEnd(InteractionEndReason Reason, InteractionResponse? Response = null);

/// <summary>
/// The interaction broker of the engine: raises requests to the registered handlers of the clients, one
/// handler at a time - the handler of the client whose call raised the request first
/// (<see cref="EngineCallContext.ClientId"/>), then the one registered last - enforces time limits and the
/// application lock, and announces every state change to every client.
/// </summary>
/// <remarks>
/// A registration belongs to the client of the call that made it (<see cref="EngineCallContext.ClientId"/>;
/// <see langword="null"/> for a host's multiplexing handler, which serves several clients itself). A handler is
/// called under <see cref="EngineCallContext.Enter"/> of the client that raised the request, so that such a
/// multiplexing handler can route it on; <see cref="InteractionStatus.HandlerClientId"/> names the client of the
/// registration handling the request.
/// </remarks>
internal sealed class InteractionBroker : IInteractionBroker, IDisposable
{
    private readonly object _gate = new();
    private readonly List<Registration> _handlers = [];
    private readonly Dictionary<Guid, Pending> _pending = [];
    private readonly TimeProvider _time;
    private readonly LockGate _lockGate;
    private readonly ILogger _logger;
    private long _registrationCounter;
    private int _handlerCount;
    private int _pendingCount;
    private bool _stopped;
    private object? _soleClient;

    public InteractionBroker(TimeProvider time, LockGate lockGate, ILogger<InteractionBroker> logger)
    {
        _time = time;
        _lockGate = lockGate;
        _logger = logger;
        _lockGate.Changed += OnLockChanged;
    }

    public event EventHandler<EngineEventArgs<InteractionStatus>>? InteractionChanged;

    /// <summary>
    /// Names the only client attached to the engine, or <see langword="null"/> when none or several are
    /// (kept by the lifetime). A registration made outside a client's call - the handler of an in-process user
    /// interface, the multiplexing handler of the control-channel server - then belongs to that client: with a
    /// single client attached nobody else can be handling the request.
    /// </summary>
    /// <param name="clientId">The only attached client; <see langword="null"/> for none or several.</param>
    public void SetSoleClient(Guid? clientId) => Volatile.Write(ref _soleClient, clientId is { } id ? id : null);

    /// <summary>True while at least one handler is registered. Never blocks.</summary>
    public bool HasHandler => Volatile.Read(ref _handlerCount) > 0;

    /// <summary>The number of interactions that have not ended. Never blocks.</summary>
    public int PendingCount => Volatile.Read(ref _pendingCount);

    public ValueTask<IAsyncDisposable> RegisterHandlerAsync(IInteractionHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();

        Guid? clientId = EngineCallContext.ClientId;
        var registration = new Registration(this, handler, Interlocked.Increment(ref _registrationCounter), clientId);
        List<Pending> waiting;
        List<Registration> replaced;
        lock (_gate)
        {
            // A client registers at most one handler: registering again replaces the earlier one.
            replaced = clientId is null ? [] : [.. _handlers.Where(existing => existing.ClientId == clientId)];
            _handlers.Add(registration);
            Volatile.Write(ref _handlerCount, _handlers.Count);
            waiting = [.. _pending.Values.Where(pending => pending.Handler is null && pending.State == InteractionState.Pending)];
        }

        _logger.LogInformation("An interaction handler was registered.");
        foreach (Registration earlier in replaced)
        {
            earlier.Release();
        }

        foreach (Pending pending in waiting)
        {
            Dispatch(pending);
        }

        return ValueTask.FromResult<IAsyncDisposable>(registration);
    }

    public ValueTask<IReadOnlyList<InteractionStatus>> GetPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<InteractionStatus> list = [.. _pending.Values.OrderBy(pending => pending.Request.CreatedUtc).Select(pending => StatusOf(pending))];
            return ValueTask.FromResult(list);
        }
    }

    public ValueTask<EngineResult> CancelAsync(Guid interactionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Pending? pending;
        lock (_gate)
        {
            _pending.TryGetValue(interactionId, out pending);
        }

        if (pending is not null)
        {
            Finish(pending, InteractionState.Cancelled, new InteractionEnd(InteractionEndReason.UserCancelled));
        }

        return ValueTask.FromResult(EngineResult.Success);
    }

    public ValueTask<EngineResult<InteractionStatus>> ExtendAsync(Guid interactionId, TimeSpan extension, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_lockGate.Check(GuardedOperation.AnswerPrompt) is { } refused)
        {
            return ValueTask.FromResult(EngineResult<InteractionStatus>.Failure(refused));
        }

        lock (_gate)
        {
            if (!_pending.TryGetValue(interactionId, out Pending? pending) || pending.State != InteractionState.WaitingForBrowser)
            {
                return ValueTask.FromResult(EngineResult<InteractionStatus>.Failure(
                    EngineError.Create(EngineErrorKind.NotSupported, "Only a waiting browser sign-in can be extended.")));
            }

            TimeSpan added = extension < TimeSpan.Zero ? TimeSpan.Zero : extension > InteractionLimits.MaxExtension ? InteractionLimits.MaxExtension : extension;
            DateTimeOffset now = _time.GetUtcNow();
            DateTimeOffset limit = pending.Request.CreatedUtc + InteractionLimits.MaxBrowserSignInWait;
            DateTimeOffset current = pending.Request.ExpiresUtc ?? now;
            DateTimeOffset wanted = now + added > current ? now + added : current;
            DateTimeOffset expires = wanted > limit ? limit : wanted;

            pending.Request = pending.Request with { ExpiresUtc = expires };
            pending.ArmExpiry(_time, expires - now, () => OnExpired(pending));
            InteractionStatus status = StatusOf(pending);
            RaiseLocked(status);
            return ValueTask.FromResult(EngineResult<InteractionStatus>.Success(status));
        }
    }

    /// <summary>Raises a question (any kind but a browser sign-in) and waits until it ends.</summary>
    /// <param name="request">The request; its id, creation and expiry are filled in here.</param>
    /// <param name="timeout">The time limit.</param>
    /// <param name="cancellationToken">Withdraws the interaction.</param>
    /// <returns>How it ended.</returns>
    public async Task<InteractionEnd> AskAsync(InteractionRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Pending? pending = Start(request, timeout, out InteractionEnd? refusal);
        if (pending is null)
        {
            return refusal!;
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((Tuple<InteractionBroker, Pending>)state!).Item1.Finish(
                ((Tuple<InteractionBroker, Pending>)state!).Item2, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.OperationCancelled)),
            Tuple.Create(this, pending));
        return await pending.Final.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Raises a browser sign-in: the handler opens the page, after which the interaction stays in
    /// <see cref="InteractionState.WaitingForBrowser"/> until <see cref="BrowserInteraction.Complete"/> or
    /// until it ends in another way.
    /// </summary>
    public BrowserInteraction? StartBrowser(InteractionRequest request, TimeSpan timeout, CancellationToken cancellationToken, out InteractionEnd? refusal)
    {
        Pending? pending = Start(request, timeout, out refusal);
        if (pending is null)
        {
            return null;
        }

        CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((Tuple<InteractionBroker, Pending>)state!).Item1.Finish(
                ((Tuple<InteractionBroker, Pending>)state!).Item2, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.OperationCancelled)),
            Tuple.Create(this, pending));
        return new BrowserInteraction(this, pending, registration);
    }

    /// <summary>
    /// Ends the handler registrations of a client that has gone (<see cref="IEngineClientTracking.DetachAsync"/>):
    /// interactions it was handling go back to waiting for another handler. Registrations without a client
    /// (a host's multiplexing handler) are not affected.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <returns>The number of registrations ended.</returns>
    public int DetachClient(Guid clientId)
    {
        List<Registration> owned;
        lock (_gate)
        {
            owned = [.. _handlers.Where(registration => registration.ClientId == clientId)];
        }

        foreach (Registration registration in owned)
        {
            registration.Release();
        }

        return owned.Count;
    }

    /// <summary>Withdraws every interaction of a drive (its connect was cancelled).</summary>
    public void WithdrawForDrive(Guid driveId)
    {
        List<Pending> affected;
        lock (_gate)
        {
            affected = [.. _pending.Values.Where(pending => pending.Request.DriveId == driveId)];
        }

        foreach (Pending pending in affected)
        {
            Finish(pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.OperationCancelled));
        }
    }

    /// <summary>Withdraws everything and refuses new requests: the engine is stopping.</summary>
    public void Stop()
    {
        List<Pending> all;
        lock (_gate)
        {
            _stopped = true;
            all = [.. _pending.Values];
        }

        foreach (Pending pending in all)
        {
            Finish(pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.ShuttingDown));
        }
    }

    public void Dispose()
    {
        _lockGate.Changed -= OnLockChanged;
        Stop();
    }

    private Pending? Start(InteractionRequest request, TimeSpan timeout, out InteractionEnd? refusal)
    {
        ArgumentNullException.ThrowIfNull(request);
        refusal = null;
        if (_lockGate.IsLocked)
        {
            refusal = new InteractionEnd(InteractionEndReason.Locked);
            return null;
        }

        DateTimeOffset now = _time.GetUtcNow();
        var pending = new Pending(
            request with
            {
                Id = request.Id == Guid.Empty ? Guid.NewGuid() : request.Id,
                CreatedUtc = now,
                ExpiresUtc = timeout == Timeout.InfiniteTimeSpan ? null : now + timeout,
            },
            EngineCallContext.ClientId);

        lock (_gate)
        {
            if (_stopped)
            {
                refusal = new InteractionEnd(InteractionEndReason.ShuttingDown);
                return null;
            }

            if (_handlers.Count == 0)
            {
                refusal = new InteractionEnd(InteractionEndReason.NoHandler);
                return null;
            }

            _pending.Add(pending.Request.Id, pending);
            Volatile.Write(ref _pendingCount, _pending.Count);
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                pending.ArmExpiry(_time, timeout, () => OnExpired(pending));
            }

            RaiseLocked(StatusOf(pending));
        }

        _logger.LogInformation("Interaction {Id} ({Kind}) raised for drive {DriveId}.", pending.Request.Id, pending.Request.Kind, pending.Request.DriveId);
        Dispatch(pending);
        return pending;
    }

    private void Dispatch(Pending pending)
    {
        Registration? handler;
        CancellationToken token;
        InteractionRequest request;
        lock (_gate)
        {
            if (pending.IsFinished || pending.Handler is not null)
            {
                return;
            }

            handler = ChooseHandlerLocked(pending);
            if (handler is null)
            {
                if (_handlers.Count > 0)
                {
                    // Every registered handler said it cannot do this.
                    pending.LastUnavailable ??= InteractionResponse.Unavailable(pending.Request.Id);
                }
                else
                {
                    // The handler went away; wait for another one until the time limit.
                    return;
                }
            }
            else
            {
                pending.Handler = handler;
                pending.HandlerCancellation?.Dispose();
                pending.HandlerCancellation = new CancellationTokenSource();
                RaiseLocked(StatusOf(pending));
            }

            token = pending.HandlerCancellation?.Token ?? CancellationToken.None;
            request = pending.Request;
        }

        if (handler is null)
        {
            Finish(pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.NoHandler, pending.LastUnavailable));
            return;
        }

        _ = RunHandlerAsync(pending, handler, request, token);
    }

    private InteractionStatus StatusOf(Pending pending) => pending.ToStatus((Guid?)Volatile.Read(ref _soleClient));

    private Registration? ChooseHandlerLocked(Pending pending)
    {
        if (pending.RaisedBy is { } raiser)
        {
            for (int index = _handlers.Count - 1; index >= 0; index--)
            {
                Registration candidate = _handlers[index];
                if (candidate.ClientId == raiser && !pending.Tried.Contains(candidate.Number))
                {
                    return candidate;
                }
            }
        }

        return _handlers.LastOrDefault(registration => !pending.Tried.Contains(registration.Number));
    }

    private async Task RunHandlerAsync(Pending pending, Registration handler, InteractionRequest request, CancellationToken token)
    {
        InteractionResponse response;
        try
        {
            // The handler runs on a flow of its own that carries the client that raised the request - not the
            // client whose call happened to dispatch it (a registration, another handler's answer).
            Task<InteractionResponse> handled;
            Guid? raiser = pending.RaisedBy;
            using (ExecutionContext.SuppressFlow())
            {
                handled = Task.Run(
                    async () =>
                    {
                        using IDisposable? scope = raiser is { } client ? EngineCallContext.Enter(client) : null;
                        return await InteractionDispatcher.DispatchAsync(handler.Handler, request, token).ConfigureAwait(false);
                    },
                    CancellationToken.None);
            }

            response = await handled.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Interaction {Id} could not be handed to its handler.", request.Id);
            response = new InteractionResponse { Id = request.Id, Outcome = InteractionOutcome.Failed, FailureKey = EngineStringKeys.Interactions.Failed };
        }

        OnHandlerAnswered(pending, handler, response);
    }

    private void OnHandlerAnswered(Pending pending, Registration handler, InteractionResponse response)
    {
        lock (_gate)
        {
            if (pending.IsFinished || !ReferenceEquals(pending.Handler, handler))
            {
                // Withdrawn meanwhile, or the handler was replaced because its client went away.
                return;
            }
        }

        if (_lockGate.IsLocked)
        {
            Finish(pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.Locked));
            return;
        }

        switch (response.Outcome)
        {
            case InteractionOutcome.Completed when pending.Request.Kind == InteractionKind.BrowserSignIn:
                lock (_gate)
                {
                    if (pending.IsFinished)
                    {
                        return;
                    }

                    pending.State = InteractionState.WaitingForBrowser;
                    RaiseLocked(StatusOf(pending));
                }

                pending.BrowserOpened.TrySetResult(response);
                break;

            case InteractionOutcome.Completed:
                Finish(pending, InteractionState.Completed, new InteractionEnd(InteractionEndReason.Answered, response));
                break;

            case InteractionOutcome.Cancelled:
                Finish(pending, InteractionState.Cancelled, new InteractionEnd(InteractionEndReason.UserCancelled, response));
                break;

            case InteractionOutcome.Unavailable:
                lock (_gate)
                {
                    pending.Tried.Add(handler.Number);
                    pending.Handler = null;
                    pending.LastUnavailable = response;
                    pending.State = InteractionState.Pending;
                }

                Dispatch(pending);
                break;

            default:
                Finish(pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.Failed, response));
                break;
        }
    }

    internal void CompleteBrowser(Pending pending) =>
        Finish(pending, InteractionState.Completed, new InteractionEnd(InteractionEndReason.Answered));

    internal void Finish(Pending pending, InteractionState state, InteractionEnd end)
    {
        lock (_gate)
        {
            if (pending.IsFinished)
            {
                return;
            }

            pending.State = state;
            pending.IsFinished = true;
            pending.DisarmExpiry();
            _pending.Remove(pending.Request.Id);
            Volatile.Write(ref _pendingCount, _pending.Count);
            RaiseLocked(StatusOf(pending));
        }

        try
        {
            pending.HandlerCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        pending.HandlerCancellation?.Dispose();
        _logger.LogInformation("Interaction {Id} ended: {State} ({Reason}).", pending.Request.Id, state, end.Reason);
        pending.BrowserOpened.TrySetResult(end.Response ?? new InteractionResponse { Id = pending.Request.Id, Outcome = InteractionOutcome.Cancelled });
        pending.Final.TrySetResult(end);
    }

    private void OnExpired(Pending pending) =>
        Finish(pending, InteractionState.TimedOut, new InteractionEnd(InteractionEndReason.TimedOut));

    private void Unregister(Registration registration)
    {
        List<Pending> orphaned;
        List<CancellationTokenSource> withdrawn = [];
        lock (_gate)
        {
            if (!_handlers.Remove(registration))
            {
                return;
            }

            Volatile.Write(ref _handlerCount, _handlers.Count);

            // The handler is detached before its dialog is withdrawn, so that the answer the withdrawal
            // produces (a cancellation) is recognised as coming from a handler that no longer counts.
            orphaned = [.. _pending.Values.Where(pending => ReferenceEquals(pending.Handler, registration))];
            foreach (Pending pending in orphaned)
            {
                if (pending.HandlerCancellation is { } cancellation)
                {
                    withdrawn.Add(cancellation);
                }

                pending.Handler = null;
                pending.Tried.Add(registration.Number);
                if (pending.State == InteractionState.WaitingForBrowser)
                {
                    // The browser is open already; the engine keeps waiting for its redirect.
                    continue;
                }

                pending.State = InteractionState.Pending;
                RaiseLocked(StatusOf(pending));
            }
        }

        // Outside the lock: cancellation runs the handler's continuations, which may call back into the broker.
        foreach (CancellationTokenSource cancellation in withdrawn)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The interaction moved on to another handler meanwhile; nothing is left to withdraw.
            }
        }

        _logger.LogInformation("An interaction handler was removed.");
        foreach (Pending pending in orphaned.Where(pending => pending.State == InteractionState.Pending))
        {
            Dispatch(pending);
        }
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e)
    {
        if (e.Current.IsLocked)
        {
            List<Pending> all;
            lock (_gate)
            {
                all = [.. _pending.Values];
            }

            foreach (Pending pending in all)
            {
                Finish(pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.Locked));
            }
        }
    }

    private void RaiseLocked(InteractionStatus status)
    {
        EventHandler<EngineEventArgs<InteractionStatus>>? handler = InteractionChanged;
        if (handler is null)
        {
            return;
        }

        var args = new EngineEventArgs<InteractionStatus>(status);
        foreach (EventHandler<EngineEventArgs<InteractionStatus>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<InteractionStatus>>>())
        {
            try
            {
                single(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "An interaction handler of the changed event failed.");
            }
        }
    }

    internal sealed class Pending
    {
        public Pending(InteractionRequest request, Guid? raisedBy)
        {
            Request = request;
            RaisedBy = raisedBy;
        }

        public InteractionRequest Request { get; set; }

        /// <summary>The client whose call raised the request; <see langword="null"/> for work of the engine itself.</summary>
        public Guid? RaisedBy { get; }

        public InteractionState State { get; set; } = InteractionState.Pending;

        public Registration? Handler { get; set; }

        public HashSet<long> Tried { get; } = [];

        public CancellationTokenSource? HandlerCancellation { get; set; }

        public InteractionResponse? LastUnavailable { get; set; }

        public bool IsFinished { get; set; }

        public TaskCompletionSource<InteractionEnd> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<InteractionResponse> BrowserOpened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private ITimer? Expiry { get; set; }

        public InteractionStatus ToStatus(Guid? soleClient) => new(Request, State, Handler is null ? null : Handler.ClientId ?? soleClient);

        public void ArmExpiry(TimeProvider time, TimeSpan dueTime, Action onExpired)
        {
            Expiry?.Dispose();
            Expiry = time.CreateTimer(_ => onExpired(), null, dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime, Timeout.InfiniteTimeSpan);
        }

        public void DisarmExpiry()
        {
            Expiry?.Dispose();
            Expiry = null;
        }
    }

    internal sealed class Registration : IAsyncDisposable
    {
        private readonly InteractionBroker _broker;
        private int _disposed;

        public Registration(InteractionBroker broker, IInteractionHandler handler, long number, Guid? clientId)
        {
            _broker = broker;
            Handler = handler;
            Number = number;
            ClientId = clientId;
        }

        public IInteractionHandler Handler { get; }

        public long Number { get; }

        /// <summary>The client that registered; <see langword="null"/> for a registration made outside a client's call.</summary>
        public Guid? ClientId { get; }

        public ValueTask DisposeAsync()
        {
            Release();
            return ValueTask.CompletedTask;
        }

        /// <summary>Ends the registration (once).</summary>
        public void Release()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _broker.Unregister(this);
            }
        }
    }
}

/// <summary>A browser sign-in that is under way: the page is being opened, then the engine waits for the redirect.</summary>
internal sealed class BrowserInteraction : IDisposable
{
    private readonly InteractionBroker _broker;
    private readonly InteractionBroker.Pending _pending;
    private readonly CancellationTokenRegistration _registration;

    public BrowserInteraction(InteractionBroker broker, InteractionBroker.Pending pending, CancellationTokenRegistration registration)
    {
        _broker = broker;
        _pending = pending;
        _registration = registration;
    }

    /// <summary>The interaction's id.</summary>
    public Guid Id => _pending.Request.Id;

    /// <summary>Completes when the handler reported whether the page could be opened (or the interaction ended first).</summary>
    public Task<InteractionResponse> Opened => _pending.BrowserOpened.Task;

    /// <summary>Completes when the interaction ended.</summary>
    public Task<InteractionEnd> Ended => _pending.Final.Task;

    /// <summary>The redirect arrived: the sign-in is complete.</summary>
    public void Complete() => _broker.CompleteBrowser(_pending);

    /// <summary>The sign-in failed in the engine (listener error): the interaction is withdrawn.</summary>
    public void Abort() => _broker.Finish(_pending, InteractionState.Withdrawn, new InteractionEnd(InteractionEndReason.Failed));

    public void Dispose()
    {
        _registration.Dispose();
        Abort();
    }
}

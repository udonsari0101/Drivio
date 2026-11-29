using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>What the engine asks to be done in front of the user, routed to the registered handlers.</summary>
    internal sealed class InteractionBroker(FakeDrivioEngine engine) : IInteractionBroker
    {
        private readonly List<Registration> _handlers = [];
        private readonly Dictionary<Guid, Pending> _pending = [];

        public event EventHandler<EngineEventArgs<InteractionStatus>>? InteractionChanged;

        internal FakeDrivioEngine Engine => engine;

        internal bool HasHandler
        {
            get
            {
                lock (engine.Gate)
                {
                    return _handlers.Count > 0;
                }
            }
        }

        internal int PendingCount
        {
            get
            {
                lock (engine.Gate)
                {
                    return _pending.Count;
                }
            }
        }

        public ValueTask<IAsyncDisposable> RegisterHandlerAsync(IInteractionHandler handler, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(handler);
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                var registration = new Registration(this, handler);
                _handlers.Add(registration);
                engine.LifetimeImpl.HandlersChanged();
                return ValueTask.FromResult<IAsyncDisposable>(registration);
            }
        }

        public ValueTask<IReadOnlyList<InteractionStatus>> GetPendingAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult<IReadOnlyList<InteractionStatus>>(
                    [.. _pending.Values.OrderBy(pending => pending.Request.CreatedUtc).Select(pending => pending.Status)]);
            }
        }

        public ValueTask<EngineResult> CancelAsync(Guid interactionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (_pending.TryGetValue(interactionId, out Pending? pending))
                {
                    End(pending, InteractionState.Cancelled);
                }
            }

            return ValueTask.FromResult(EngineResult.Success);
        }

        public ValueTask<EngineResult<InteractionStatus>> ExtendAsync(Guid interactionId, TimeSpan extension, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.AnswerPrompt) is { } locked)
                {
                    return ValueTask.FromResult(EngineResult<InteractionStatus>.Failure(locked));
                }

                if (!_pending.TryGetValue(interactionId, out Pending? pending) || pending.Status.State != InteractionState.WaitingForBrowser)
                {
                    return ValueTask.FromResult(EngineResult<InteractionStatus>.Failure(
                        EngineError.Create(EngineErrorKind.NotSupported, "Only a waiting browser sign-in can be extended.")));
                }

                TimeSpan added = extension > InteractionLimits.MaxExtension ? InteractionLimits.MaxExtension : extension < TimeSpan.Zero ? TimeSpan.Zero : extension;
                DateTimeOffset latest = pending.Request.CreatedUtc + InteractionLimits.MaxBrowserSignInWait;
                DateTimeOffset expires = engine.Now + added;
                if (expires > latest)
                {
                    expires = latest;
                }

                if (pending.Request.ExpiresUtc is { } current && current > expires)
                {
                    expires = current;
                }

                pending.Request = pending.Request with { ExpiresUtc = expires };
                Arm(pending);
                Announce(pending, InteractionState.WaitingForBrowser);
                return ValueTask.FromResult(EngineResult<InteractionStatus>.Success(pending.Status));
            }
        }

        // ------------------------------------------------------------------ for the engine

        /// <summary>Runs a browser sign-in for a drive or draft; <see langword="null"/> when the user signed in.</summary>
        internal async Task<EngineError?> BrowserSignInAsync(Guid driveId, string driveName, ProviderDescriptor descriptor, CancellationToken cancellationToken)
        {
            var request = new InteractionRequest
            {
                Id = Guid.NewGuid(),
                Kind = InteractionKind.BrowserSignIn,
                DriveId = driveId,
                DriveName = driveName,
                StorageKey = descriptor.Key,
                CreatedUtc = engine.Now,
                ExpiresUtc = engine.Now + DriveStateMachine.SignInTimeout,
                BrowserSignIn = new BrowserSignInRequest
                {
                    AuthorizationUri = new Uri("https://signin.invalid/authorize?state=" + Guid.NewGuid().ToString("N")),
                    BrowserId = engine.SettingsImpl.Stored.Browser.BrowserId,
                    UsePrivateWindow = engine.SettingsImpl.Stored.Browser.UsePrivateWindow,
                    ServiceName = descriptor.DisplayName,
                },
            };
            (InteractionState state, InteractionResponse? response, Pending? pending) = await RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (state == InteractionState.Pending && response is { Outcome: InteractionOutcome.Completed, BrowserSignIn.Opened: true } && pending is not null)
            {
                lock (engine.Gate)
                {
                    Announce(pending, InteractionState.WaitingForBrowser);
                }

                TimeSpan duration = engine.Options.BrowserSignInDuration;
                Task signedIn = duration > TimeSpan.Zero ? Task.Delay(duration, engine.Clock, CancellationToken.None) : Task.CompletedTask;
                await Task.WhenAny(signedIn, pending.Done.Task).ConfigureAwait(false);
                lock (engine.Gate)
                {
                    if (!pending.Done.Task.IsCompleted)
                    {
                        End(pending, InteractionState.Completed);
                    }
                }

                state = await pending.Done.Task.ConfigureAwait(false);
            }

            return state switch
            {
                InteractionState.Completed => null,
                InteractionState.Cancelled or InteractionState.Withdrawn => EngineError.Create(EngineErrorKind.Cancelled, "The sign-in was cancelled.", driveId),
                InteractionState.TimedOut => EngineError.Create(EngineErrorKind.PromptTimeout, "Nobody signed in in time.", driveId),
                _ => EngineError.FromStorage(StorageException.InteractionRequired("a browser sign-in").ToError(), driveId),
            };
        }

        /// <summary>
        /// Raises any interaction and waits for it: the answer when a handler completed it; <see langword="null"/>
        /// when nobody can show it, the user cancelled, it timed out or it was withdrawn.
        /// </summary>
        internal async Task<InteractionResponse?> AskAsync(InteractionRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            InteractionRequest complete = request with
            {
                Id = request.Id == Guid.Empty ? Guid.NewGuid() : request.Id,
                CreatedUtc = engine.Now,
                ExpiresUtc = request.ExpiresUtc ?? engine.Now + (request.Kind == InteractionKind.ProcessAccess
                    ? InteractionLimits.ProcessAccessTimeout
                    : InteractionLimits.PromptTimeout),
            };
            (InteractionState state, InteractionResponse? response, Pending? pending) = await RunAsync(complete, cancellationToken).ConfigureAwait(false);
            if (pending is not null)
            {
                lock (engine.Gate)
                {
                    End(pending, InteractionState.Completed);
                }

                return response;
            }

            return state == InteractionState.Completed ? response : null;
        }

        /// <summary>Withdraws every interaction that has not ended (lock, shutdown).</summary>
        internal void WithdrawAll()
        {
            lock (engine.Gate)
            {
                foreach (Pending pending in _pending.Values.ToArray())
                {
                    End(pending, InteractionState.Withdrawn);
                }
            }
        }

        /// <summary>Raises an interaction, hands it to the handlers (newest first) and returns how it ended or, for an opened browser page, the pending record.</summary>
        private async Task<(InteractionState State, InteractionResponse? Response, Pending? Pending)> RunAsync(InteractionRequest request, CancellationToken cancellationToken)
        {
            Pending pending;
            Registration[] handlers;
            CancellationToken withdrawn;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.AnswerPrompt) is not null || _handlers.Count == 0)
                {
                    return (InteractionState.Pending, null, null);
                }

                handlers = [.. _handlers.AsEnumerable().Reverse()];
                pending = new Pending(request, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
                withdrawn = pending.Cancellation.Token;
                _pending[request.Id] = pending;
                Arm(pending);
                Announce(pending, InteractionState.Pending);
            }

            using CancellationTokenRegistration callerCancel = cancellationToken.Register(() =>
            {
                lock (engine.Gate)
                {
                    End(pending, InteractionState.Withdrawn);
                }
            });
            foreach (Registration registration in handlers)
            {
                if (pending.Done.Task.IsCompleted)
                {
                    break;
                }

                InteractionResponse response = await InteractionDispatcher.DispatchAsync(registration.Handler, pending.Request, withdrawn).ConfigureAwait(false);
                lock (engine.Gate)
                {
                    if (pending.Done.Task.IsCompleted)
                    {
                        break;
                    }

                    switch (response.Outcome)
                    {
                        case InteractionOutcome.Unavailable:
                            continue;
                        case InteractionOutcome.Cancelled:
                            End(pending, InteractionState.Cancelled);
                            break;
                        case InteractionOutcome.Failed:
                            End(pending, InteractionState.Withdrawn);
                            return (InteractionState.Pending, response, null);
                        default:
                            if (request.Kind == InteractionKind.BrowserSignIn)
                            {
                                return (InteractionState.Pending, response, pending);
                            }

                            End(pending, InteractionState.Completed);
                            return (InteractionState.Completed, response, null);
                    }
                }
            }

            lock (engine.Gate)
            {
                if (!pending.Done.Task.IsCompleted)
                {
                    // Every handler declined.
                    End(pending, InteractionState.Withdrawn);
                    return (InteractionState.Pending, null, null);
                }
            }

            return (await pending.Done.Task.ConfigureAwait(false), null, null);
        }

        private void Arm(Pending pending)
        {
            pending.Timer?.Dispose();
            pending.Timer = pending.Request.ExpiresUtc is { } expires
                ? engine.Clock.CreateTimer(
                    _ =>
                    {
                        lock (engine.Gate)
                        {
                            End(pending, InteractionState.TimedOut);
                        }
                    },
                    null,
                    expires - engine.Now > TimeSpan.Zero ? expires - engine.Now : TimeSpan.Zero,
                    Timeout.InfiniteTimeSpan)
                : null;
        }

        private void End(Pending pending, InteractionState state)
        {
            if (pending.Done.Task.IsCompleted)
            {
                return;
            }

            pending.Timer?.Dispose();
            _pending.Remove(pending.Request.Id);
            Announce(pending, state);
            pending.Done.TrySetResult(state);
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
        }

        private void Announce(Pending pending, InteractionState state)
        {
            pending.Status = new InteractionStatus(pending.Request, state);
            engine.Raise(InteractionChanged, engine, pending.Status);
        }

        private sealed class Pending(InteractionRequest request, CancellationTokenSource cancellation)
        {
            public InteractionRequest Request { get; set; } = request;

            public InteractionStatus Status { get; set; } = new(request, InteractionState.Pending);

            public CancellationTokenSource Cancellation { get; } = cancellation;

            public TaskCompletionSource<InteractionState> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ITimer? Timer { get; set; }
        }

        private sealed class Registration(InteractionBroker owner, IInteractionHandler handler) : IAsyncDisposable
        {
            public IInteractionHandler Handler => handler;

            public ValueTask DisposeAsync()
            {
                lock (owner.Engine.Gate)
                {
                    if (owner._handlers.Remove(this) && owner._handlers.Count == 0)
                    {
                        foreach (Pending pending in owner._pending.Values.ToArray())
                        {
                            owner.End(pending, InteractionState.Withdrawn);
                        }
                    }

                    owner.Engine.LifetimeImpl.HandlersChanged();
                }

                return ValueTask.CompletedTask;
            }
        }
    }
}

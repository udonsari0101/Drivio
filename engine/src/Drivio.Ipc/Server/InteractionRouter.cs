using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;

namespace Drivio.Ipc.Server;

/// <summary>
/// The interaction handler the server registers with the engine on behalf of every connection that
/// registered one (<see cref="ControlMethods.RegisterInteractionHandler"/>). It routes each request to one
/// connection at a time - the connection of the client the engine names as the caller
/// (<see cref="EngineCallContext.ClientId"/> when the engine calls the handler: the client whose request caused
/// the interaction) when that connection handles interactions, otherwise the connection that registered last -
/// as an <see cref="ControlEvents.InteractionRequested"/> event, and waits for that connection's
/// <see cref="ControlMethods.RespondToInteraction"/>. A connection that answers "unavailable" or goes away
/// passes the request on to the next one; when none is left the engine is told that nobody can carry it out.
/// </summary>
/// <remarks>
/// The router is one handler for the engine, registered on behalf of no particular client: the registration
/// is made outside every client's call context, so that the engine does not attribute it to the client that
/// happened to register first. Which client handles an interaction is therefore known here, not in the
/// engine; the server forwards the first pending state after this router selects its actual connection, then
/// fills <see cref="InteractionStatus.HandlerClientId"/> from <see cref="HandlerOf"/> on later states.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class InteractionRouter : IInteractionHandler
{
    private readonly EngineServer _server;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly List<Registration> _registrations = [];
    private readonly ConcurrentDictionary<Guid, PendingInteraction> _pending = new();
    private int _registrationCount;
    private readonly SemaphoreSlim _engineRegistrationLock = new(1, 1);
    private IAsyncDisposable? _engineRegistration;
    private long _nextRegistrationId;

    public InteractionRouter(EngineServer server, ILogger logger)
    {
        _server = server;
        _logger = logger;
    }

    /// <summary>Makes a connection an interaction handler; registers the router with the engine when it is the first.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The registration's id on the connection.</returns>
    public async ValueTask<RegisterInteractionHandlerResponse> RegisterAsync(ServerConnection connection, CancellationToken cancellationToken)
    {
        await _engineRegistrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long registrationId;
            lock (_gate)
            {
                registrationId = ++_nextRegistrationId;
                _registrations.RemoveAll(registration => ReferenceEquals(registration.Connection, connection));
                _registrations.Add(new Registration(connection, registrationId));
                Volatile.Write(ref _registrationCount, _registrations.Count);
            }

            if (_engineRegistration is null)
            {
                try
                {
                    _engineRegistration = await RegisterWithoutClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    lock (_gate)
                    {
                        _registrations.RemoveAll(registration => registration.Id == registrationId);
                        Volatile.Write(ref _registrationCount, _registrations.Count);
                    }

                    throw;
                }
            }

            return new RegisterInteractionHandlerResponse(registrationId);
        }
        finally
        {
            _engineRegistrationLock.Release();
        }
    }

    /// <summary>The client id of the connection an interaction was handed to; <see langword="null"/> while it is with none.</summary>
    /// <param name="interactionId">The interaction.</param>
    /// <returns>The client id, or <see langword="null"/>.</returns>
    public Guid? HandlerOf(Guid interactionId) =>
        _pending.TryGetValue(interactionId, out PendingInteraction? pending) && pending.Target.ClientId != Guid.Empty
            ? pending.Target.ClientId
            : null;

    /// <summary>Stops a connection's handling; the router leaves the engine when no handler is left.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="registrationId">The registration to end.</param>
    /// <param name="cancellationToken">Cancels the wait for the registration lock.</param>
    /// <returns>Success, also for a registration that does not exist (any more).</returns>
    public async ValueTask<EngineResult> UnregisterAsync(ServerConnection connection, long registrationId, CancellationToken cancellationToken)
    {
        bool removed;
        lock (_gate)
        {
            removed = _registrations.RemoveAll(registration =>
                ReferenceEquals(registration.Connection, connection) && registration.Id == registrationId) > 0;
            Volatile.Write(ref _registrationCount, _registrations.Count);
            if (removed)
            {
                AbandonPending(connection);
            }
        }

        if (removed)
        {
            await LeaveEngineIfUnusedAsync(cancellationToken).ConfigureAwait(false);
        }

        return EngineResult.Success;
    }

    /// <summary>Forgets a closed connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>A task that completes when the engine registration was released if it is no longer needed.</returns>
    public async Task OnConnectionClosedAsync(ServerConnection connection)
    {
        bool removed;
        lock (_gate)
        {
            removed = _registrations.RemoveAll(registration => ReferenceEquals(registration.Connection, connection)) > 0;
            Volatile.Write(ref _registrationCount, _registrations.Count);
            AbandonPending(connection);
        }

        if (removed)
        {
            await LeaveEngineIfUnusedAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>True when at least one connection handles interactions.</summary>
    public bool HasHandlers => Volatile.Read(ref _registrationCount) > 0;

    /// <summary>Takes a connection's answer to an interaction it was asked to carry out. Answers for interactions that have ended, or that were not given to this connection, are accepted and ignored.</summary>
    /// <param name="connection">The connection that answers.</param>
    /// <param name="response">The answer.</param>
    /// <returns>Success.</returns>
    public EngineResult Respond(ServerConnection connection, InteractionResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (_pending.TryGetValue(response.Id, out PendingInteraction? pending) && ReferenceEquals(pending.Target, connection))
        {
            pending.Answer.TrySetResult(response);
        }

        return EngineResult.Success;
    }

    /// <summary>Releases the engine registration.</summary>
    /// <returns>A task that completes when released.</returns>
    public async Task DisposeAsync()
    {
        lock (_gate)
        {
            _registrations.Clear();
            Volatile.Write(ref _registrationCount, 0);
        }

        foreach (PendingInteraction pending in _pending.Values)
        {
            pending.Answer.TrySetException(new ConnectionGoneException());
        }

        await LeaveEngineIfUnusedAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(
        InteractionRequest interaction, BrowserSignInRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RouteAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.BrowserSignIn ?? new BrowserSignInResult(true),
            InteractionOutcome.Failed => response.BrowserSignIn ?? new BrowserSignInResult(false, response.FailureKey ?? EngineStringKeys.Interactions.BrowserNotStarted),
            _ => throw new OperationCanceledException("The user cancelled the sign-in."),
        };
    }

    /// <inheritdoc />
    public async ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(
        InteractionRequest interaction, EmbeddedBrowserRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RouteAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.EmbeddedSignIn,
            InteractionOutcome.Failed => throw new InteractionFailedException(response.FailureKey),
            _ => null,
        };
    }

    /// <inheritdoc />
    public async ValueTask<UserPromptResponse?> PromptAsync(
        InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RouteAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.Prompt,
            InteractionOutcome.Failed => throw new InteractionFailedException(response.FailureKey),
            _ => null,
        };
    }

    /// <inheritdoc />
    public async ValueTask<TrustDecision> ConfirmHostKeyAsync(
        InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RouteAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.Trust ?? TrustDecision.Reject,
            InteractionOutcome.Failed => throw new InteractionFailedException(response.FailureKey),
            _ => TrustDecision.Reject,
        };
    }

    /// <inheritdoc />
    public async ValueTask<TrustDecision> ConfirmCertificateAsync(
        InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RouteAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.Trust ?? TrustDecision.Reject,
            InteractionOutcome.Failed => throw new InteractionFailedException(response.FailureKey),
            _ => TrustDecision.Reject,
        };
    }

    /// <inheritdoc />
    public async ValueTask<ProcessAccessDecision> AskProcessAccessAsync(
        InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RouteAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.ProcessAccess ?? ProcessAccessDecision.Refuse,
            InteractionOutcome.Failed => throw new InteractionFailedException(response.FailureKey),
            _ => ProcessAccessDecision.Refuse,
        };
    }

    private async ValueTask<InteractionResponse> RouteAsync(InteractionRequest interaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        var tried = new HashSet<ServerConnection>(ReferenceEqualityComparer.Instance);
        Guid? owner = EngineCallContext.ClientId;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ServerConnection? target = ChooseTarget(owner, tried);
            if (target is null)
            {
                ServerLog.InteractionUnavailable(_logger, interaction.Id);
                throw new NotSupportedException("No attached client can carry the interaction out.");
            }

            tried.Add(target);
            var pending = new PendingInteraction(target);
            try
            {
                lock (_gate)
                {
                    // A handler can unregister between selection and dispatch. Keep the registration,
                    // first status, and request queueing in one critical section so none is announced
                    // after it has been removed.
                    if (!_registrations.Any(registration => ReferenceEquals(registration.Connection, target)) || !target.IsAttached)
                    {
                        continue;
                    }

                    target.BeginHandling(interaction.Id);
                    _pending[interaction.Id] = pending;
                    _server.OnInteractionTargetChanged(interaction.Id, target.ClientId == Guid.Empty ? null : target.ClientId);
                    ServerLog.InteractionRouted(_logger, interaction.Id, target.Id);
                    target.SendEvent(IpcSerializer.CreateEvent(ControlEvents.InteractionRequested, interaction), OutboundKind.Essential, null);
                }
                InteractionResponse response = await pending.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (response.Outcome == InteractionOutcome.Unavailable)
                {
                    continue;
                }

                return response;
            }
            catch (ConnectionGoneException)
            {
                // The connection went away or stopped handling; try the next one.
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<Guid, PendingInteraction>(interaction.Id, pending));
            }
        }
    }

    private ServerConnection? ChooseTarget(Guid? owner, HashSet<ServerConnection> tried)
    {
        lock (_gate)
        {
            if (owner is { } ownerId && ownerId != Guid.Empty)
            {
                for (int index = _registrations.Count - 1; index >= 0; index--)
                {
                    ServerConnection candidate = _registrations[index].Connection;
                    if (candidate.ClientId == ownerId && !tried.Contains(candidate) && candidate.IsAttached)
                    {
                        return candidate;
                    }
                }
            }

            for (int index = _registrations.Count - 1; index >= 0; index--)
            {
                ServerConnection candidate = _registrations[index].Connection;
                if (!tried.Contains(candidate) && candidate.IsAttached)
                {
                    return candidate;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Registers the router with the engine outside every client's call context: the call starts on a flow
    /// that does not carry <see cref="EngineCallContext.ClientId"/> of the connection that asked, so that the
    /// engine attributes the registration to no client.
    /// </summary>
    private async ValueTask<IAsyncDisposable> RegisterWithoutClientAsync(CancellationToken cancellationToken)
    {
        Task<IAsyncDisposable> registration;
        using (ExecutionContext.SuppressFlow())
        {
            registration = Task.Run(
                async () => await _server.Engine.Interactions.RegisterHandlerAsync(this, cancellationToken).ConfigureAwait(false),
                CancellationToken.None);
        }

        return await registration.ConfigureAwait(false);
    }

    // Called with _gate held, before another dispatch can select the remaining registrations.
    private void AbandonPending(ServerConnection connection)
    {
        foreach (KeyValuePair<Guid, PendingInteraction> entry in _pending)
        {
            PendingInteraction pending = entry.Value;
            if (ReferenceEquals(pending.Target, connection))
            {
                _pending.TryRemove(entry);
                pending.Answer.TrySetException(new ConnectionGoneException());
            }
        }
    }

    private async ValueTask LeaveEngineIfUnusedAsync(CancellationToken cancellationToken)
    {
        await _engineRegistrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasHandlers || _engineRegistration is null)
            {
                return;
            }

            IAsyncDisposable registration = _engineRegistration;
            _engineRegistration = null;
            await registration.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _engineRegistrationLock.Release();
        }
    }

    private sealed record Registration(ServerConnection Connection, long Id);

    private sealed class PendingInteraction(ServerConnection target)
    {
        public ServerConnection Target { get; } = target;

        public TaskCompletionSource<InteractionResponse> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ConnectionGoneException : Exception
    {
        public ConnectionGoneException()
            : base("The connection that handled the interaction is gone.")
        {
        }
    }
}

/// <summary>A client tried to carry an interaction out and failed for a technical reason.</summary>
public sealed class InteractionFailedException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failureKey">The string key of the reason the client gave; <see langword="null"/> when it gave none.</param>
    public InteractionFailedException(string? failureKey)
        : base("The client could not carry the interaction out.")
    {
        FailureKey = failureKey;
    }

    /// <summary>The string key of the reason the client gave; <see langword="null"/> when it gave none.</summary>
    public string? FailureKey { get; }
}

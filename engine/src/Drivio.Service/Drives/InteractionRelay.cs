using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Ipc;
using Drivio.Service.Channel;

namespace Drivio.Service.Drives;

/// <summary>
/// The interaction handler of one owner's engine inside the service: what that engine needs done in front of
/// the user (sign-in browser, prompts, host keys, certificates, program access) is sent to a per-user engine of
/// the owner as <see cref="ServiceEvents.InteractionRequested"/>, and its answer
/// (<see cref="ServiceMethods.RespondToInteraction"/>) is handed back.
/// </summary>
/// <remarks>
/// <para><b>Who is asked.</b> First the connection that started the operation (a connect asked for by that
/// engine), then the owner's other connections that handle interactions, most recent first. A connection that
/// answers "unavailable", or that closes while asked, passes the request on to the next one. When nobody is
/// left the handler reports "unavailable", and the drive waits in "sign-in required" for its owner.</para>
/// <para><b>Who may answer.</b> Only the connection the request was sent to; an answer from anybody else is
/// ignored. An answer for an interaction that has ended is accepted and ignored.</para>
/// <para>The relay is registered with the engine's broker only while the owner has a connection that
/// handles interactions (<see cref="InteractionRelays"/>), so that a connect at boot, with nobody attached,
/// never raises an interaction. Thread-safe.</para>
/// </remarks>
public sealed class InteractionRelay : IInteractionHandler
{
    private static readonly AsyncLocal<ServiceConnection?> CurrentRequester = new();

    private readonly string _ownerSid;
    private readonly Func<string, IReadOnlyList<ServiceConnection>> _connections;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, PendingInteraction> _pending = new();

    /// <summary>Creates the relay.</summary>
    /// <param name="ownerSid">The owner of the engine.</param>
    /// <param name="connections">Returns the owner's accepted connections that handle interactions, most recent first.</param>
    /// <param name="logger">The logger.</param>
    public InteractionRelay(string ownerSid, Func<string, IReadOnlyList<ServiceConnection>> connections, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerSid);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(logger);
        _ownerSid = ownerSid;
        _connections = connections;
        _logger = logger;
    }

    /// <summary>The number of interactions waiting for an answer.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>
    /// Names the connection on whose behalf the current asynchronous flow runs (a connect the connection asked
    /// for), so that its interactions go to that connection first. Returns a scope that restores the previous value.
    /// </summary>
    /// <param name="connection">The connection; <see langword="null"/> for none.</param>
    /// <returns>The scope.</returns>
    public static IDisposable OnBehalfOf(ServiceConnection? connection)
    {
        ServiceConnection? previous = CurrentRequester.Value;
        CurrentRequester.Value = connection;
        return new Restore(previous);
    }

    /// <summary>Hands an answer to the interaction it belongs to.</summary>
    /// <param name="from">The connection that answered.</param>
    /// <param name="response">The answer.</param>
    /// <returns>True when the answer was taken; false when it was ignored (unknown or ended interaction, or another connection).</returns>
    public bool TryRespond(ServiceConnection from, InteractionResponse response)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(response);
        if (_pending.TryGetValue(response.Id, out PendingInteraction? pending) && ReferenceEquals(pending.Connection, from))
        {
            return pending.Completion.TrySetResult(response);
        }

        return false;
    }

    /// <summary>Gives up the interactions that wait for a connection that closed; they move on to the next candidate.</summary>
    /// <param name="connection">The connection.</param>
    public void OnConnectionClosed(ServiceConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (PendingInteraction pending in _pending.Values)
        {
            if (ReferenceEquals(pending.Connection, connection))
            {
                pending.Completion.TrySetResult(InteractionResponse.Unavailable(pending.Id, EngineStringKeys.Interactions.Unsupported));
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(InteractionRequest interaction, BrowserSignInRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RelayAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.BrowserSignIn ?? new BrowserSignInResult(true),
            InteractionOutcome.Failed => new BrowserSignInResult(false, response.FailureKey ?? response.BrowserSignIn?.FailureKey),
            _ => throw Outcome(response),
        };
    }

    /// <inheritdoc />
    public async ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(InteractionRequest interaction, EmbeddedBrowserRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RelayAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.EmbeddedSignIn,
            InteractionOutcome.Cancelled => null,
            _ => throw Outcome(response),
        };
    }

    /// <inheritdoc />
    public async ValueTask<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RelayAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.Prompt,
            InteractionOutcome.Cancelled => null,
            _ => throw Outcome(response),
        };
    }

    /// <inheritdoc />
    public async ValueTask<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RelayAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.Trust ?? TrustDecision.Reject,
            InteractionOutcome.Cancelled => TrustDecision.Reject,
            _ => throw Outcome(response),
        };
    }

    /// <inheritdoc />
    public async ValueTask<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RelayAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.Trust ?? TrustDecision.Reject,
            InteractionOutcome.Cancelled => TrustDecision.Reject,
            _ => throw Outcome(response),
        };
    }

    /// <inheritdoc />
    public async ValueTask<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await RelayAsync(interaction, cancellationToken).ConfigureAwait(false);
        return response.Outcome switch
        {
            InteractionOutcome.Completed => response.ProcessAccess ?? ProcessAccessDecision.Refuse,
            InteractionOutcome.Cancelled => ProcessAccessDecision.Refuse,
            _ => throw Outcome(response),
        };
    }

    private static Exception Outcome(InteractionResponse response) => response.Outcome switch
    {
        InteractionOutcome.Unavailable => new NotSupportedException("No engine of the owner can carry out the interaction."),
        InteractionOutcome.Cancelled => new OperationCanceledException("The user cancelled the interaction."),
        _ => new InvalidOperationException("The owner's engine could not carry out the interaction."),
    };

    private async Task<InteractionResponse> RelayAsync(InteractionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tried = new HashSet<Guid>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ServiceConnection? target = Choose(tried);
            if (target is null)
            {
                _logger.LogInformation("No engine of the owner can carry out interaction {Interaction}.", request.Id);
                return InteractionResponse.Unavailable(request.Id, EngineStringKeys.Interactions.Unsupported);
            }

            tried.Add(target.Id);
            var pending = new PendingInteraction(request.Id, target);
            if (!_pending.TryAdd(request.Id, pending))
            {
                throw new InvalidOperationException("The interaction is being relayed already.");
            }

            try
            {
                target.SendEvent(ServiceEvents.InteractionRequested, request);
                InteractionResponse response;
                using (target.Closing.Register(() => pending.Completion.TrySetResult(InteractionResponse.Unavailable(request.Id))))
                {
                    response = await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (response.Outcome != InteractionOutcome.Unavailable)
                {
                    return response;
                }
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<Guid, PendingInteraction>(request.Id, pending));
            }
        }
    }

    private ServiceConnection? Choose(HashSet<Guid> tried)
    {
        if (CurrentRequester.Value is { IsOpen: true, HandlesInteractions: true } requester
            && !tried.Contains(requester.Id)
            && string.Equals(requester.Caller?.UserSid, _ownerSid, StringComparison.OrdinalIgnoreCase))
        {
            return requester;
        }

        foreach (ServiceConnection connection in _connections(_ownerSid))
        {
            if (connection.IsOpen && connection.HandlesInteractions && !tried.Contains(connection.Id))
            {
                return connection;
            }
        }

        return null;
    }

    private sealed class PendingInteraction(Guid id, ServiceConnection connection)
    {
        public Guid Id { get; } = id;

        public ServiceConnection Connection { get; } = connection;

        public TaskCompletionSource<InteractionResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Restore(ServiceConnection? previous) : IDisposable
    {
        public void Dispose() => CurrentRequester.Value = previous;
    }
}

/// <summary>
/// Keeps one <see cref="InteractionRelay"/> per owner and registers it with the owner's engine exactly while
/// the owner has a connection that handles interactions. Thread-safe.
/// </summary>
public sealed class InteractionRelays : IAsyncDisposable
{
    private readonly Func<string, IReadOnlyList<ServiceConnection>> _connections;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the set.</summary>
    /// <param name="connections">Returns an owner's accepted connections that handle interactions, most recent first.</param>
    /// <param name="loggers">The logger factory.</param>
    public InteractionRelays(Func<string, IReadOnlyList<ServiceConnection>> connections, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(loggers);
        _connections = connections;
        _loggers = loggers;
        _logger = loggers.CreateLogger<InteractionRelays>();
    }

    /// <summary>The relay of an owner, creating it when needed.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <returns>The relay.</returns>
    public InteractionRelay Get(string ownerSid) =>
        _entries.GetOrAdd(ownerSid, sid => new Entry(new InteractionRelay(sid, _connections, _loggers.CreateLogger<InteractionRelay>()))).Relay;

    /// <summary>Tells whether the relay of an owner is registered with the owner's engine.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <returns>True while registered.</returns>
    public bool IsRegistered(string ownerSid) => _entries.TryGetValue(ownerSid, out Entry? entry) && entry.Registration is not null;

    /// <summary>Registers or unregisters the relay of an owner, as the owner's connections and workspace require.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <param name="workspace">The owner's open workspace; <see langword="null"/> when none is open.</param>
    /// <param name="cancellationToken">Cancels the registration.</param>
    /// <returns>A task that completes when the registration matches.</returns>
    public async Task RefreshAsync(string ownerSid, OwnerWorkspace? workspace, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerSid);
        bool wanted = workspace is not null && _connections(ownerSid).Any(connection => connection.IsOpen && connection.HandlesInteractions);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Entry entry = _entries.GetOrAdd(ownerSid, sid => new Entry(new InteractionRelay(sid, _connections, _loggers.CreateLogger<InteractionRelay>())));
            if (wanted && entry.Registration is null)
            {
                entry.Registration = await workspace!.Engine.Interactions.RegisterHandlerAsync(entry.Relay, cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("An owner's engine can reach the user for interactions now.");
            }
            else if (!wanted && entry.Registration is { } registration)
            {
                entry.Registration = null;
                await registration.DisposeAsync().ConfigureAwait(false);
                _logger.LogDebug("An owner's engine cannot reach the user for interactions any more.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Passes the end of a connection to every relay.</summary>
    /// <param name="connection">The connection.</param>
    public void OnConnectionClosed(ServiceConnection connection)
    {
        foreach (Entry entry in _entries.Values)
        {
            entry.Relay.OnConnectionClosed(connection);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (Entry entry in _entries.Values)
        {
            if (entry.Registration is { } registration)
            {
                entry.Registration = null;
                try
                {
                    await registration.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogDebug(exception, "An interaction registration could not be released.");
                }
            }
        }

        _entries.Clear();
        _gate.Dispose();
    }

    private sealed class Entry(InteractionRelay relay)
    {
        public InteractionRelay Relay { get; } = relay;

        public IAsyncDisposable? Registration { get; set; }
    }
}

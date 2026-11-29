using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;

namespace Drivio.Providers.Swift.Keystone;

/// <summary>
/// Keeps the token of one provider instance usable: renews it before it expires (the refresh lead of
/// section 15) and after the object store rejected it, one renewal at a time however many requests ask.
/// </summary>
internal sealed class SwiftAuthenticator : IDisposable
{
    private readonly SwiftTransport _transport;
    private readonly SwiftSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private KeystoneToken? _token;

    public SwiftAuthenticator(SwiftTransport transport, SwiftSettings settings, TimeProvider clock, ILogger logger)
    {
        _transport = transport;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The token of the last sign-in; <c>null</c> before the first.</summary>
    public KeystoneToken? Current => Volatile.Read(ref _token);

    /// <summary>A token that is not within the refresh lead of its expiry; signs in when there is none.</summary>
    public ValueTask<KeystoneToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        KeystoneToken? current = Current;
        if (current is not null && _clock.GetUtcNow() < current.RenewAt)
        {
            return ValueTask.FromResult(current);
        }

        return new ValueTask<KeystoneToken>(RenewAsync(current, force: false, cancellationToken));
    }

    /// <summary>Signs in now, whatever the current token (connect, forced refresh).</summary>
    public Task<KeystoneToken> SignInAsync(CancellationToken cancellationToken) => RenewAsync(Current, force: true, cancellationToken);

    /// <summary>
    /// Replaces a token the object store rejected. When another request renewed it meanwhile, the newer token
    /// is returned without a sign-in.
    /// </summary>
    public Task<KeystoneToken> RenewAfterRejectionAsync(KeystoneToken rejected, CancellationToken cancellationToken)
    {
        SwiftLog.TokenRejected(_logger);
        return RenewAsync(rejected, force: true, cancellationToken);
    }

    public void Dispose() => _gate.Dispose();

    private async Task<KeystoneToken> RenewAsync(KeystoneToken? stale, bool force, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            KeystoneToken? current = Current;
            DateTimeOffset now = _clock.GetUtcNow();
            if (current is not null && !ReferenceEquals(current, stale) && now < current.RenewAt)
            {
                // Renewed by another request while this one waited.
                return current;
            }

            if (!force && current is not null && now < current.RenewAt)
            {
                return current;
            }

            if (!force)
            {
                SwiftLog.TokenRenewing(_logger);
            }

            try
            {
                KeystoneToken fresh = await KeystoneClient.AuthenticateAsync(_transport, _settings, _clock, _logger, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _token, fresh);
                return fresh;
            }
            catch (StorageException exception) when (!force && current is not null && _clock.GetUtcNow() < current.ExpiresAt
                && exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout or StorageErrorKind.Transient or StorageErrorKind.Throttled)
            {
                // An early renewal failed for a passing reason: the old token still works until it expires.
                return current;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

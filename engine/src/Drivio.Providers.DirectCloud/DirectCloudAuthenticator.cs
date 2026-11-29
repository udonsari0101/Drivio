using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>An access token and when it runs out.</summary>
/// <param name="Value">The token. Confidential.</param>
/// <param name="ExpiresUtc">When the service stops accepting it.</param>
internal sealed record DirectCloudToken(string Value, DateTimeOffset ExpiresUtc)
{
    /// <summary>Hides the token.</summary>
    public override string ToString() => $"DirectCloudToken {{ ExpiresUtc = {ExpiresUtc:O} }}";
}

/// <summary>
/// Signs in and keeps the access token of a connection. The service has no refresh call: a token is
/// issued from the company's API keys and the user's id and password (<c>POST /openapi/jauth/token</c>) and
/// is valid for 60 days, so "refreshing" means signing in again - before the token runs out, when the
/// service says it is no longer valid (it also ends sessions after a sign-in elsewhere or by policy), or
/// when asked. Sign-ins are single-flight: concurrent callers that find the same stale token wait for one
/// sign-in and all use its result. A replaced token is discarded at the service (<c>tokenExpire</c>).
/// </summary>
/// <remarks>The token lives in memory only; nothing is written to the drive's secrets. Thread-safe.</remarks>
internal sealed class DirectCloudAuthenticator : IDisposable
{
    private static readonly TimeSpan DocumentedLifetime = TimeSpan.FromDays(60);

    private readonly DirectCloudTransport _transport;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DirectCloudToken? _current;
    private int _signIns;
    private int _disposed;

    public DirectCloudAuthenticator(DirectCloudTransport transport, ILogger logger)
    {
        _transport = transport;
        _logger = logger;
    }

    /// <summary>The token in use; <c>null</c> before the first sign-in and after sign-out.</summary>
    public DirectCloudToken? Current => Volatile.Read(ref _current);

    /// <summary>How many sign-ins were made (for diagnostics and tests).</summary>
    public int SignInCount => Volatile.Read(ref _signIns);

    /// <summary>Whether a token is about to run out (or has).</summary>
    public bool IsDue(DirectCloudToken token) =>
        token.ExpiresUtc - DirectCloudConstants.TokenRenewalMargin <= _transport.Clock.GetUtcNow();

    /// <summary>Returns a usable token: the current one, or a new one when there is none or it is about to run out.</summary>
    public async Task<DirectCloudToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        DirectCloudToken? current = Current;
        if (current is not null && !IsDue(current))
        {
            return current;
        }

        if (current is not null)
        {
            DirectCloudLog.TokenRenewal(_logger);
        }

        return await RenewAsync(current, discardStale: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces <paramref name="stale"/> by a new token, unless another caller already did so: then the token
    /// that replaced it is returned. <c>null</c> as stale means "no token yet".
    /// </summary>
    /// <param name="stale">The token the caller found unusable.</param>
    /// <param name="discardStale">Discard the replaced token at the service (it is still valid there); <c>false</c> when the service already refused it.</param>
    /// <param name="cancellationToken">Cancels waiting and the sign-in.</param>
    public async Task<DirectCloudToken> RenewAsync(DirectCloudToken? stale, bool discardStale, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DirectCloudToken? current = Current;
            if (current is not null && !ReferenceEquals(current, stale) && !IsDue(current))
            {
                return current;
            }

            DirectCloudToken fresh = await SignInCoreAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _current, fresh);
            if (current is not null && discardStale)
            {
                await DiscardAsync(current).ConfigureAwait(false);
            }

            return fresh;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Signs in anew whatever the state of the current token, and discards the old one.</summary>
    public Task<DirectCloudToken> ForceRenewAsync(CancellationToken cancellationToken) => RenewAsync(Current, discardStale: true, cancellationToken);

    /// <summary>Discards the current token at the service, best effort within a short time.</summary>
    public async Task SignOutAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DirectCloudToken? current = Interlocked.Exchange(ref _current, null);
            if (current is not null)
            {
                await DiscardAsync(current).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gate.Dispose();
    }

    /// <summary>The token request. Failures are classified as sign-in failures (wrong keys, wrong account).</summary>
    private async Task<DirectCloudToken> SignInCoreAsync(CancellationToken cancellationToken)
    {
        DirectCloudSettings settings = _transport.Settings;
        HttpRequestMessage request = _transport.CreateRequest(HttpMethod.Post, _transport.Address(DirectCloudConstants.TokenPath), null);
        request.Content = DirectCloudTransport.Form(
        [
            new("service", settings.Service),
            new("service_key", settings.ServiceKey),
            new("code", settings.Company),
            new("id", settings.UserId),
            new("password", settings.Password),
        ]);
        DirectCloudAnswer answer = await _transport.SendAsync(_transport.Http, request, "sign-in", null, null, null, cancellationToken).ConfigureAwait(false);
        if (answer.Root.ValueKind != JsonValueKind.Object)
        {
            throw StorageException.AuthenticationRequired("The service refused the sign-in.");
        }

        if (answer.Rejected || !DirectCloudErrors.IsSuccess(answer.Root))
        {
            StorageException failure = DirectCloudErrors.FromAnswer(answer.Root, "sign-in", DirectCloudCallKind.SignIn, null);
            DirectCloudLog.RequestFailed(_logger, "sign-in", failure.ProviderCode, failure.Kind);
            throw failure;
        }

        string? token = DirectCloudJson.Find(answer.Root, "access_token") is { } value ? DirectCloudJson.AsString(value) : null;
        if (string.IsNullOrEmpty(token))
        {
            throw new StorageException(StorageErrorKind.Transient, "DirectCloud sign-in: the answer carries no access token.")
            {
                ProviderCode = "invalid.response",
            };
        }

        DateTimeOffset now = _transport.Clock.GetUtcNow();
        DateTimeOffset expires = LocalExpiry(ReadExpiry(answer.Root), answer.ServerDate, now);
        Interlocked.Increment(ref _signIns);
        DirectCloudLog.SignedIn(_logger, _transport.Host, expires);
        return new DirectCloudToken(token, expires);
    }

    /// <summary>
    /// When the token runs out by the local clock: the service's absolute expiry measured against the
    /// answer's own <c>Date</c> (so that a local clock that is off does not shorten or stretch the token's
    /// life), or against the local clock when the answer has no date, or the documented 60 days when the
    /// service states nothing.
    /// </summary>
    internal static DateTimeOffset LocalExpiry(DateTimeOffset? expires, DateTimeOffset? serverDate, DateTimeOffset now)
    {
        if (expires is not { } absolute)
        {
            return now + DocumentedLifetime;
        }

        TimeSpan lifetime = serverDate is { } date ? absolute - date : absolute - now;

        // A token shorter-lived than the renewal margin would be renewed before every call; such a token is
        // used until the service refuses it instead (which renews it once).
        TimeSpan floor = DirectCloudConstants.TokenRenewalMargin * 2;
        return now + (lifetime < floor ? floor : lifetime);
    }

    /// <summary><c>expire_timestamp</c> (Unix seconds), else <c>expire</c> (text).</summary>
    internal static DateTimeOffset? ReadExpiry(JsonElement root)
    {
        if (DirectCloudJson.Find(root, "expire_timestamp") is { } stamp)
        {
            long? seconds = stamp.ValueKind switch
            {
                JsonValueKind.Number when stamp.TryGetInt64(out long number) => number,
                JsonValueKind.String when long.TryParse(stamp.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long parsed) => parsed,
                _ => null,
            };
            if (seconds is > 0 and < 253402300800)
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds.Value);
            }
        }

        return DirectCloudJson.Find(root, "expire") is { } text ? DirectCloudJson.ParseTime(DirectCloudJson.AsString(text)) : null;
    }

    /// <summary>Discards a token at the service. Never fails: an undiscarded token simply runs out.</summary>
    private async Task DiscardAsync(DirectCloudToken token)
    {
        using var limit = new CancellationTokenSource(DirectCloudConstants.SignOutTimeout, _transport.Clock);
        try
        {
            DirectCloudSettings settings = _transport.Settings;
            HttpRequestMessage request = _transport.CreateRequest(HttpMethod.Post, _transport.Address(DirectCloudConstants.TokenExpirePath), null);
            request.Content = DirectCloudTransport.Form(
            [
                new("service", settings.Service),
                new("service_key", settings.ServiceKey),
                new("access_token", token.Value),
            ]);
            DirectCloudAnswer answer = await _transport.SendAsync(_transport.Http, request, "sign-out", null, null, null, limit.Token).ConfigureAwait(false);
            if (!answer.Rejected && answer.Root.ValueKind == JsonValueKind.Object && !DirectCloudErrors.IsSuccess(answer.Root))
            {
                StorageException failure = DirectCloudErrors.FromAnswer(answer.Root, "sign-out", DirectCloudCallKind.Change, null);
                DirectCloudLog.SignOutFailed(_logger, failure.Kind, failure);
            }
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException or ObjectDisposedException)
        {
            DirectCloudLog.SignOutFailed(_logger, (exception as StorageException)?.Kind ?? StorageErrorKind.Timeout, exception);
        }
    }
}

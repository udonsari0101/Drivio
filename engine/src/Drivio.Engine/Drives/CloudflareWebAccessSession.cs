using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>The user credential for one published HTTPS application. The edge verifies the credential.</summary>
internal sealed class CloudflareWebAccessSession : IDriveTunnelLease
{
    internal const string SecretKey = "engine.cloudflare.access.web";
    private readonly Uri _origin;
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _expires;
    private string? _token;

    private CloudflareWebAccessSession(Uri application, string token, DateTimeOffset expires, TimeProvider clock)
    {
        _origin = application;
        _token = token;
        _expires = expires;
        _clock = clock;
    }

    public ProviderProxy? Proxy => null;
    public Action<HttpRequestMessage> AuthorizeHttpRequest => Authorize;
    public bool IsRunning => Volatile.Read(ref _token) is not null && _expires > _clock.GetUtcNow();

    internal static CloudflareWebAccessSession? FromCache(Uri application, ISecretAccessor secrets, TimeProvider clock)
    {
        string prefix = application.AbsoluteUri + "\n";
        string? stored = secrets.Get(SecretKey);
        return stored?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? TryCreate(application, stored[prefix.Length..], clock) : null;
    }

    internal static CloudflareWebAccessSession FromSignIn(Uri application, string token, ISecretAccessor secrets, TimeProvider clock)
    {
        CloudflareWebAccessSession session = TryCreate(application, token, clock)
            ?? throw StorageException.InteractionRequired("Cloudflare Access sign-in for the published WebDAV application");
        secrets.Set(SecretKey, application.AbsoluteUri + "\n" + token);
        return session;
    }

    private static CloudflareWebAccessSession? TryCreate(Uri application, string token, TimeProvider clock)
    {
        if (token.Length is < 5 or > 16 * 1024
            || token.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
        {
            return null;
        }
        string[] parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
        {
            return null;
        }
        try
        {
            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using JsonDocument json = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("exp", out JsonElement value) || !value.TryGetInt64(out long expiry))
            {
                return null;
            }
            DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds(expiry);
            return expires > clock.GetUtcNow() ? new CloudflareWebAccessSession(application, token, expires, clock) : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private void Authorize(HttpRequestMessage request)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } uri
            || !string.Equals(uri.IdnHost, _origin.IdnHost, StringComparison.OrdinalIgnoreCase) || uri.Port != _origin.Port
            || request.Headers.Host is not null)
        {
            throw new StorageException(StorageErrorKind.AccessDenied, "Cloudflare Access credentials are only used for the drive's published HTTPS address.");
        }
        string? token = Volatile.Read(ref _token);
        if (token is null || _expires <= _clock.GetUtcNow())
        {
            throw StorageException.InteractionRequired("Cloudflare Access sign-in for the published WebDAV application");
        }
        request.Headers.Remove("cf-access-token");
        request.Headers.Add("cf-access-token", token);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _token, null);
        return ValueTask.CompletedTask;
    }
}

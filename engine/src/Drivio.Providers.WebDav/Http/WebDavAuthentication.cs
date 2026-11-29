using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Drivio.Providers.WebDav.Http;

/// <summary>
/// The account the provider signs in with. Shared by every connection of one provider and replaced when the
/// user answers a credentials prompt. Thread-safe.
/// </summary>
internal sealed class WebDavCredentials
{
    private NetworkCredential? _credential;

    /// <summary>The current account; <c>null</c> for anonymous access.</summary>
    public NetworkCredential? Current => Volatile.Read(ref _credential);

    public void Set(NetworkCredential? credential) => Volatile.Write(ref _credential, credential);
}

/// <summary>One way of answering a challenge with one account.</summary>
internal abstract class AuthenticationState
{
    protected AuthenticationState(NetworkCredential credential)
    {
        Credential = credential;
    }

    /// <summary>The account the state was built for.</summary>
    public NetworkCredential Credential { get; }

    /// <summary>The Authorization header for a request.</summary>
    public abstract AuthenticationHeaderValue CreateHeader(HttpMethod method, Uri uri);

    /// <summary>
    /// The best supported answer to the challenges of a 401 response: Digest (SHA-256 before MD5) before
    /// Basic. <c>null</c> when nothing offered is supported.
    /// </summary>
    public static AuthenticationState? Choose(IReadOnlyList<AuthenticationChallenge> challenges, NetworkCredential credential)
    {
        DigestState? best = null;
        foreach (AuthenticationChallenge challenge in challenges)
        {
            if (challenge.Is("Digest") && DigestState.TryCreate(challenge, credential) is { } digest
                && (best is null || digest.Strength > best.Strength))
            {
                best = digest;
            }
        }

        if (best is not null)
        {
            return best;
        }

        foreach (AuthenticationChallenge challenge in challenges)
        {
            if (challenge.Is("Basic"))
            {
                return new BasicState(credential);
            }
        }

        return null;
    }
}

/// <summary>Basic authentication (RFC 7617), user and password as UTF-8.</summary>
internal sealed class BasicState : AuthenticationState
{
    private readonly string _parameter;

    public BasicState(NetworkCredential credential)
        : base(credential)
    {
        _parameter = Convert.ToBase64String(Encoding.UTF8.GetBytes(credential.UserName + ":" + credential.Password));
    }

    public override AuthenticationHeaderValue CreateHeader(HttpMethod method, Uri uri) => new("Basic", _parameter);
}

/// <summary>
/// Digest authentication (RFC 7616, compatible with RFC 2617): MD5 and SHA-256, their session variants, qop
/// "auth" or none. The nonce is reused with a growing nonce count so that later requests need no extra round
/// trip; a stale nonce is replaced by the handler.
/// </summary>
internal sealed class DigestState : AuthenticationState
{
    private int _nonceCount;
    private readonly string _cnonceForSession;

    private DigestState(NetworkCredential credential, string realm, string nonce, string? opaque, string algorithm, bool qopAuth, bool stale)
        : base(credential)
    {
        Realm = realm;
        Nonce = nonce;
        Opaque = opaque;
        Algorithm = algorithm;
        QopAuth = qopAuth;
        Stale = stale;
        _cnonceForSession = CreateCnonce();
    }

    public string Realm { get; }

    public string Nonce { get; }

    public string? Opaque { get; }

    public string Algorithm { get; }

    public bool QopAuth { get; }

    /// <summary>The server marked the previous nonce as stale: the password was right.</summary>
    public bool Stale { get; }

    /// <summary>Higher is preferred when a server offers several digests.</summary>
    public int Strength => Algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase) ? 2 : 1;

    public static DigestState? TryCreate(AuthenticationChallenge challenge, NetworkCredential credential)
    {
        string? nonce = challenge.Get("nonce");
        if (string.IsNullOrEmpty(nonce))
        {
            return null;
        }

        string algorithm = challenge.Get("algorithm") ?? "MD5";
        if (!algorithm.Equals("MD5", StringComparison.OrdinalIgnoreCase)
            && !algorithm.Equals("MD5-sess", StringComparison.OrdinalIgnoreCase)
            && !algorithm.Equals("SHA-256", StringComparison.OrdinalIgnoreCase)
            && !algorithm.Equals("SHA-256-sess", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool qopAuth = false;
        if (challenge.Get("qop") is { } qop)
        {
            foreach (string option in qop.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                qopAuth |= option.Equals("auth", StringComparison.OrdinalIgnoreCase);
            }

            if (!qopAuth)
            {
                // Only auth-int offered: the body would have to be hashed up front. Not supported.
                return null;
            }
        }

        bool stale = string.Equals(challenge.Get("stale"), "true", StringComparison.OrdinalIgnoreCase);
        return new DigestState(credential, challenge.Get("realm") ?? string.Empty, nonce, challenge.Get("opaque"), algorithm, qopAuth, stale);
    }

    public override AuthenticationHeaderValue CreateHeader(HttpMethod method, Uri uri)
    {
        string digestUri = uri.PathAndQuery;
        bool sha256 = Algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase);
        bool session = Algorithm.EndsWith("-sess", StringComparison.OrdinalIgnoreCase);
        string cnonce = session ? _cnonceForSession : CreateCnonce();
        string nc = Interlocked.Increment(ref _nonceCount).ToString("x8", CultureInfo.InvariantCulture);

        string ha1 = Hash(sha256, $"{Credential.UserName}:{Realm}:{Credential.Password}");
        if (session)
        {
            ha1 = Hash(sha256, $"{ha1}:{Nonce}:{cnonce}");
        }

        string ha2 = Hash(sha256, $"{method.Method}:{digestUri}");
        string response = QopAuth
            ? Hash(sha256, $"{ha1}:{Nonce}:{nc}:{cnonce}:auth:{ha2}")
            : Hash(sha256, $"{ha1}:{Nonce}:{ha2}");

        var builder = new StringBuilder(256);
        if (IsAscii(Credential.UserName))
        {
            builder.Append("username=\"").Append(Quote(Credential.UserName)).Append('"');
        }
        else
        {
            builder.Append("username*=UTF-8''").Append(Uri.EscapeDataString(Credential.UserName));
        }

        builder.Append(", realm=\"").Append(Quote(Realm)).Append('"');
        builder.Append(", nonce=\"").Append(Quote(Nonce)).Append('"');
        builder.Append(", uri=\"").Append(Quote(digestUri)).Append('"');
        builder.Append(", algorithm=").Append(Algorithm);
        builder.Append(", response=\"").Append(response).Append('"');
        if (QopAuth)
        {
            builder.Append(", qop=auth, nc=").Append(nc).Append(", cnonce=\"").Append(cnonce).Append('"');
        }

        if (Opaque is not null)
        {
            builder.Append(", opaque=\"").Append(Quote(Opaque)).Append('"');
        }

        return new AuthenticationHeaderValue("Digest", builder.ToString());
    }

    private static string Hash(bool sha256, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
#pragma warning disable CA5351 // MD5 is what RFC 7616 servers ask for; it authenticates, it protects nothing at rest.
        byte[] digest = sha256 ? SHA256.HashData(bytes) : MD5.HashData(bytes);
#pragma warning restore CA5351
        return Convert.ToHexStringLower(digest);
    }

    private static string CreateCnonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static bool IsAscii(string text)
    {
        foreach (char c in text)
        {
            if (c > '~' || c < ' ')
            {
                return false;
            }
        }

        return true;
    }

    private static string Quote(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

/// <summary>
/// Answers Basic and Digest challenges for every request of one connection, and authenticates later requests
/// up front once the server's scheme is known, so that bodies are not sent twice and parallel reads need no
/// extra round trip.
/// </summary>
/// <remarks>
/// A request whose body has already gone out and cannot be sent again is not repeated; the handler marks it
/// with <see cref="ReplayImpossible"/> so that the 401 is reported as a transient failure, not as a wrong
/// password. When the server offers only NTLM or Negotiate, <see cref="PlatformSchemeRequested"/> is set and
/// the provider switches to the platform's implementation.
/// </remarks>
internal sealed class WebDavAuthenticationHandler : DelegatingHandler
{
    /// <summary>Set on a request whose 401 could not be answered because its body cannot be sent again.</summary>
    public static readonly HttpRequestOptionsKey<bool> ReplayImpossible = new("drivio.webdav.replay-impossible");

    private readonly WebDavCredentials _credentials;
    private readonly bool _platform;
    private AuthenticationState? _state;
    private int _platformRequested;

    public WebDavAuthenticationHandler(WebDavCredentials credentials, bool platformAuthentication, HttpMessageHandler inner)
        : base(inner)
    {
        _credentials = credentials;
        _platform = platformAuthentication;
    }

    /// <summary>The server asked only for NTLM or Negotiate.</summary>
    public bool PlatformSchemeRequested => Volatile.Read(ref _platformRequested) == 1;

    /// <summary>The scheme in use, for diagnostics: "Basic", "Digest" or <c>null</c>.</summary>
    public string? SchemeInUse => Volatile.Read(ref _state) switch
    {
        DigestState => "Digest",
        BasicState => "Basic",
        _ => _platform ? "Platform" : null,
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_platform)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        NetworkCredential? credential = _credentials.Current;
        AuthenticationState? state = Volatile.Read(ref _state);
        bool sent = false;
        if (credential is not null && state is not null && ReferenceEquals(state.Credential, credential) && request.Headers.Authorization is null)
        {
            request.Headers.Authorization = state.CreateHeader(request.Method, request.RequestUri!);
            sent = true;
        }

        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || credential is null)
        {
            return response;
        }

        IReadOnlyList<AuthenticationChallenge> challenges = AuthenticationChallenge.FromResponse(response);
        AuthenticationState? next = AuthenticationState.Choose(challenges, credential);
        if (next is null)
        {
            if (challenges.Any(challenge => challenge.Is("NTLM") || challenge.Is("Negotiate")))
            {
                Volatile.Write(ref _platformRequested, 1);
            }

            return response;
        }

        // A Basic header that was refused means a wrong password; a digest refused with a new nonce may only
        // mean that the nonce expired, so it is worth exactly one more attempt.
        bool retry = !sent || (state is DigestState previous && next is DigestState fresh && (fresh.Stale || !string.Equals(fresh.Nonce, previous.Nonce, StringComparison.Ordinal)));
        Volatile.Write(ref _state, next);
        if (!retry)
        {
            return response;
        }

        if (!CanReplay(request))
        {
            request.Options.Set(ReplayImpossible, true);
            return response;
        }

        HttpRequestMessage clone = Clone(request);
        clone.Headers.Authorization = next.CreateHeader(clone.Method, clone.RequestUri!);
        response.Dispose();
        return await base.SendAsync(clone, cancellationToken).ConfigureAwait(false);
    }

    private static bool CanReplay(HttpRequestMessage request) => request.Content switch
    {
        null => true,
        UploadContent upload => upload.CanReplay,
        ByteArrayContent => true,
        _ => false,
    };

    private static HttpRequestMessage Clone(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Content = request.Content,
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };

        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        foreach (KeyValuePair<string, object?> option in request.Options)
        {
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        }

        return clone;
    }
}

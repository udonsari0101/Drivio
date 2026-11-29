using System.Net;
using System.Text.Json;

namespace Drivio.Providers.MailRuCloud.Api;

/// <summary>
/// The cookies of a web session: received from <c>Set-Cookie</c> answers, sent with every request whose host and
/// path they match, and kept in the drive's secrets so that the next connection can resume the session without
/// a new sign-in. Thread-safe.
/// </summary>
/// <remarks>
/// The HTTP transport of the provider does not handle cookies itself (the shared pipeline switches that off), so
/// that the provider decides which cookies exist and when they are stored. Matching follows the usual rules of
/// <see cref="CookieContainer"/> (domain, path, secure, expiry). Cookie values are credentials: they are never
/// logged and never leave the process except to the hosts they belong to and into the secret store.
/// </remarks>
internal sealed class MailRuCookieJar
{
    private readonly Lock _gate = new();
    private CookieContainer _cookies = NewContainer();

    /// <summary>Takes the cookies of an answer.</summary>
    /// <param name="requestUri">The address the answer came from.</param>
    /// <param name="response">The answer.</param>
    public void Receive(Uri requestUri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values))
        {
            return;
        }

        lock (_gate)
        {
            foreach (string value in values)
            {
                try
                {
                    _cookies.SetCookies(requestUri, value);
                }
                catch (CookieException)
                {
                    // A cookie the rules refuse (wrong domain, malformed) is dropped, as a browser would.
                }
            }
        }
    }

    /// <summary>The <c>Cookie</c> header for an address; <c>null</c> when no cookie matches.</summary>
    public string? HeaderFor(Uri uri)
    {
        lock (_gate)
        {
            string header = _cookies.GetCookieHeader(uri);
            return header.Length == 0 ? null : header;
        }
    }

    /// <summary>Whether a cookie of this name would be sent to the address (it exists and has not expired).</summary>
    public bool Has(Uri uri, string name)
    {
        lock (_gate)
        {
            foreach (Cookie cookie in _cookies.GetCookies(uri))
            {
                if (string.Equals(cookie.Name, name, StringComparison.Ordinal) && !cookie.Expired && cookie.Value.Length > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The number of cookies held.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _cookies.Count;
            }
        }
    }

    /// <summary>Forgets every cookie.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _cookies = NewContainer();
        }
    }

    /// <summary>The cookies as text for the secret store; <c>null</c> when there are none.</summary>
    public string? Serialize()
    {
        var stored = new List<MailRuStoredCookie>();
        lock (_gate)
        {
            foreach (Cookie cookie in _cookies.GetAllCookies())
            {
                if (cookie.Expired)
                {
                    continue;
                }

                stored.Add(new MailRuStoredCookie
                {
                    Name = cookie.Name,
                    Value = cookie.Value,
                    Domain = cookie.Domain,
                    Path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                    Expires = cookie.Expires == DateTime.MinValue ? null : new DateTimeOffset(cookie.Expires.ToUniversalTime(), TimeSpan.Zero),
                    Secure = cookie.Secure,
                    HttpOnly = cookie.HttpOnly,
                    HostOnly = !cookie.Domain.StartsWith('.'),
                });
            }
        }

        return stored.Count == 0 ? null : JsonSerializer.Serialize(stored, MailRuJson.Default.ListMailRuStoredCookie);
    }

    /// <summary>Replaces the cookies with stored ones; malformed text leaves the jar empty.</summary>
    /// <param name="text">What <see cref="Serialize"/> produced, or <c>null</c>.</param>
    /// <param name="now">The current time, to drop cookies that expired in the meantime.</param>
    /// <returns>Whether any cookie was restored.</returns>
    public bool Restore(string? text, DateTimeOffset now)
    {
        CookieContainer container = NewContainer();
        if (!string.IsNullOrEmpty(text))
        {
            List<MailRuStoredCookie>? stored = null;
            try
            {
                stored = JsonSerializer.Deserialize(text, MailRuJson.Default.ListMailRuStoredCookie);
            }
            catch (JsonException)
            {
                // A damaged entry is like no entry: the session starts afresh.
            }

            foreach (MailRuStoredCookie entry in stored ?? [])
            {
                if (entry.Expires is { } expires && expires <= now)
                {
                    continue;
                }

                try
                {
                    var cookie = new Cookie(entry.Name, entry.Value, entry.Path, entry.Domain)
                    {
                        Secure = entry.Secure,
                        HttpOnly = entry.HttpOnly,
                    };
                    if (entry.Expires is { } at)
                    {
                        cookie.Expires = at.UtcDateTime;
                    }

                    container.Add(cookie);
                }
                catch (CookieException)
                {
                    // Dropped, as above.
                }
            }
        }

        lock (_gate)
        {
            _cookies = container;
            return container.Count > 0;
        }
    }

    /// <summary>A container with room for the many cookies a portal sign-in sets.</summary>
    private static CookieContainer NewContainer() => new(capacity: 1000, perDomainCapacity: 200, maxCookieSize: 16 * 1024);
}

/// <summary>
/// Attaches the jar's cookies to every request and takes the cookies of every answer. Sits on top of the
/// provider's HTTP pipeline.
/// </summary>
internal sealed class MailRuCookieHandler : DelegatingHandler
{
    private readonly MailRuCookieJar _jar;

    public MailRuCookieHandler(MailRuCookieJar jar, HttpMessageHandler inner)
        : base(inner)
    {
        _jar = jar;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri uri = request.RequestUri ?? throw new InvalidOperationException("A request without an address.");
        request.Headers.Remove("Cookie");
        if (_jar.HeaderFor(uri) is { } header)
        {
            request.Headers.TryAddWithoutValidation("Cookie", header);
        }

        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _jar.Receive(uri, response);
        return response;
    }
}

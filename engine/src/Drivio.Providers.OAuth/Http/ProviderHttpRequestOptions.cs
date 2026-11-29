namespace Drivio.Providers.OAuth.Http;

/// <summary>Per-request switches of the provider HTTP pipeline (<see cref="ProviderHttp"/>), set through <see cref="HttpRequestMessage.Options"/>.</summary>
public static class ProviderHttpRequestOptions
{
    /// <summary>
    /// Marks a request whose content may be sent a second time although the pipeline cannot tell (a
    /// <see cref="StreamContent"/> over a seekable stream). Requests without content and with byte, string,
    /// form or memory content are resendable anyway. Only resendable requests are repeated after a 401 or a
    /// <c>Retry-After</c>.
    /// </summary>
    public static HttpRequestOptionsKey<bool> Resendable { get; } = new("Drivio.Http.Resendable");

    /// <summary>
    /// Marks a request that must go out without the access token (pre-signed upload or download addresses,
    /// third-party hosts). The bearer handler leaves such requests alone.
    /// </summary>
    public static HttpRequestOptionsKey<bool> Anonymous { get; } = new("Drivio.Http.Anonymous");

    /// <summary>Whether the pipeline may send <paramref name="request"/> again.</summary>
    /// <param name="request">The request.</param>
    public static bool CanResend(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Options.TryGetValue(Resendable, out bool resendable) && resendable)
        {
            return true;
        }

        return IsReplayable(request.Content);
    }

    /// <summary>Whether a request carries <see cref="Anonymous"/>.</summary>
    /// <param name="request">The request.</param>
    public static bool IsAnonymous(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Options.TryGetValue(Anonymous, out bool anonymous) && anonymous;
    }

    private static bool IsReplayable(HttpContent? content) => content switch
    {
        null => true,
        ByteArrayContent or ReadOnlyMemoryContent or System.Net.Http.Json.JsonContent => true,
        MultipartContent multipart => multipart.All(IsReplayable),
        _ => false,
    };
}

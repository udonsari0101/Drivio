using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.PCloud;

/// <summary>
/// What one successful connect produced: the sign-in session (tokens, HTTP pipelines with the drive's proxy
/// and time limits), the data centre the account lives in, and the account itself.
/// </summary>
internal sealed class PCloudConnection : IAsyncDisposable
{
    private readonly ProviderContext _context;
    private readonly HttpClient _upload;
    private int _disposed;

    private PCloudConnection(ProviderContext context, OAuthSession session, HttpClient upload, PCloudApi api, AccountInfo account)
    {
        _context = context;
        Session = session;
        _upload = upload;
        Api = api;
        Account = account;
    }

    /// <summary>The sign-in session.</summary>
    public OAuthSession Session { get; }

    /// <summary>The API of the account's data centre.</summary>
    public PCloudApi Api { get; }

    /// <summary>The data centre.</summary>
    public PCloudRegion Region => Api.Region;

    /// <summary>The signed-in account.</summary>
    public AccountInfo Account { get; }

    /// <summary>The tunables of the clients without a total time limit (request bodies, whose progress is watched instead).</summary>
    public static ProviderHttpOptions UploadOptions { get; } = ProviderHttpOptions.Default with { RequestTimeout = Timeout.InfiniteTimeSpan };

    /// <summary>Creates the client for request bodies over the session's tokens.</summary>
    public static HttpClient CreateUploadClient(ProviderContext context, OAuthSession session) =>
        ProviderHttp.CreateClient(context, session.Tokens, UploadOptions);

    /// <summary>Wraps what a connect found.</summary>
    public static PCloudConnection Create(ProviderContext context, OAuthSession session, HttpClient upload, PCloudApi api, AccountInfo account) =>
        new(context, session, upload, api, account);

    /// <summary>
    /// A client that sends every request over one and the same connection, for the file-descriptor calls of
    /// upload sessions: a descriptor is only valid on the connection that opened it. Disposed by the caller.
    /// </summary>
    public HttpClient CreateSingleConnectionClient() =>
        ProviderHttp.CreateClient(_context, Session.Tokens, UploadOptions with { MaxConnectionsPerServer = 1 });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _upload.Dispose();
        await Session.DisposeAsync().ConfigureAwait(false);
    }
}

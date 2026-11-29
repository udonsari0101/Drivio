using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;
using Drivio.Providers.Premiumize.Api;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// What one successful connect produced: the sign-in session (tokens, HTTP pipelines with the drive's proxy and
/// time limits), the client for upload servers, the API, the account and the id of the root folder.
/// </summary>
internal sealed class PremiumizeConnection : IAsyncDisposable
{
    private readonly HttpClient _upload;
    private string? _rootId;
    private int _disposed;

    public PremiumizeConnection(OAuthSession session, HttpClient upload, PremiumizeApi api, PremiumizeAccount account, string? rootId)
    {
        Session = session;
        _upload = upload;
        Api = api;
        Account = account;
        AccountInfo = account.ToAccountInfo();
        _rootId = rootId;
    }

    /// <summary>The tunables of the upload client: no total time limit (the progress of the body is watched instead), no repeated sends, no redirects of a body.</summary>
    public static ProviderHttpOptions UploadOptions { get; } = ProviderHttpOptions.Default with
    {
        RequestTimeout = Timeout.InfiniteTimeSpan,
        MaxRetryAfterAttempts = 0,
        AllowAutoRedirect = false,
    };

    /// <summary>The sign-in session.</summary>
    public OAuthSession Session { get; }

    /// <summary>The API.</summary>
    public PremiumizeApi Api { get; }

    /// <summary>The account as read at connect.</summary>
    public PremiumizeAccount Account { get; }

    /// <summary>The account for display.</summary>
    public AccountInfo AccountInfo { get; }

    /// <summary>The service's id of the root folder, when it named one.</summary>
    public string? RootId
    {
        get => Volatile.Read(ref _rootId);
        set => Volatile.Write(ref _rootId, value);
    }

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

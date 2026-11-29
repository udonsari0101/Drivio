using Drivio.Providers.OAuth;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>The service addresses the provider talks to, from the services' public documentation.</summary>
internal sealed record GcsEndpoints
{
    /// <summary>The public endpoints of the services.</summary>
    public static GcsEndpoints Default { get; } = new();

    /// <summary>The Cloud Storage host; the JSON API lives below <c>storage/v1/</c>, uploads below <c>upload/storage/v1/</c>.</summary>
    public Uri Storage { get; init; } = new("https://storage.googleapis.com/");

    /// <summary>The Resource Manager host (project list, <c>v1/projects</c>).</summary>
    public Uri ResourceManager { get; init; } = new("https://cloudresourcemanager.googleapis.com/");

    /// <summary>The Cloud Monitoring host (bucket size, <c>v3/projects/{project}/timeSeries</c>).</summary>
    public Uri Monitoring { get; init; } = new("https://monitoring.googleapis.com/");

    /// <summary>The OpenID Connect user-info endpoint (the signed-in account).</summary>
    public Uri UserInfo { get; init; } = new("https://openidconnect.googleapis.com/v1/userinfo");

    /// <summary>The web console, for "open in browser".</summary>
    public Uri Console { get; init; } = new("https://console.cloud.google.com/");

    /// <summary>The JSON API base: <c>{Storage}storage/v1/</c>.</summary>
    public Uri Api => new(Storage, "storage/v1/");

    /// <summary>The upload base: <c>{Storage}upload/storage/v1/</c>.</summary>
    public Uri Upload => new(Storage, "upload/storage/v1/");
}

/// <summary>
/// The sign-in of the provider: the shared description of the Google authorisation server, with the
/// permissions this provider needs - objects (read and write, or read only), the project list for the
/// picker, read access to monitoring for the bucket size, and the account's e-mail address for display.
/// </summary>
internal static class GcsSignIn
{
    private const string ReadWrite = "https://www.googleapis.com/auth/devstorage.read_write";
    private const string ReadOnly = "https://www.googleapis.com/auth/devstorage.read_only";
    private const string Projects = "https://www.googleapis.com/auth/cloudplatformprojects.readonly";
    private const string MonitoringRead = "https://www.googleapis.com/auth/monitoring.read";

    /// <summary>The service description, derived from <see cref="OAuthServices.GoogleCloudStorage"/>.</summary>
    public static OAuthServiceDescription Service { get; } = OAuthServices.GoogleCloudStorage with
    {
        DefaultScopes = [ReadWrite, Projects, MonitoringRead, "openid", "email"],
        ReadOnlyScopes = [ReadOnly, Projects, MonitoringRead, "openid", "email"],
    };
}

/// <summary>Seams for the tests of this package: other service addresses and shorter pauses.</summary>
internal sealed record GcsTestHooks
{
    /// <summary>The service addresses; <c>null</c> for the public ones.</summary>
    public GcsEndpoints? Endpoints { get; init; }

    /// <summary>The authorisation server; <c>null</c> for <see cref="GcsSignIn.Service"/>.</summary>
    public OAuthServiceDescription? Service { get; init; }

    /// <summary>The pauses of the back-off after 408, 429 and 5xx; <c>null</c> for the defaults.</summary>
    public IReadOnlyList<TimeSpan>? RetryDelays { get; init; }

    /// <summary>The pause between two polls of a long-running operation; <c>null</c> for the default schedule.</summary>
    public TimeSpan? OperationPoll { get; init; }

    /// <summary>The chunk size of resumable uploads; <c>null</c> for <see cref="GcsConstants.DefaultChunkSize"/>. A multiple of 256 KiB.</summary>
    public long? ChunkSize { get; init; }

    /// <summary>The largest content sent in one request; <c>null</c> for <see cref="GcsConstants.SimpleUploadLimit"/>.</summary>
    public long? SimpleUploadLimit { get; init; }
}

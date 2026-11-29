using System.Globalization;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The used space of the bucket, from the bucket-size metric of Cloud Monitoring (the service measures it once
/// a day). The newest sample of every series (storage class, kind of data) is added up. A bucket has no
/// capacity, so total and free space stay unknown. The figure is reused for a while; when the monitoring
/// service refuses (permission or scope missing) the provider reports "cannot tell" and asks again later.
/// </summary>
internal sealed class GcsSpaceReader
{
    private readonly GcsSession _session;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private SpaceInfo? _cached;
    private DateTimeOffset _cachedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _refusedUntil = DateTimeOffset.MinValue;

    public GcsSpaceReader(GcsSession session, TimeProvider clock, ILogger logger)
    {
        _session = session;
        _clock = clock;
        _logger = logger;
    }

    public async Task<SpaceInfo?> ReadAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (now < _cachedUntil)
            {
                return _cached;
            }

            if (now < _refusedUntil)
            {
                return null;
            }
        }

        string? project = _session.Project ?? _session.Info.ProjectNumber?.ToString(CultureInfo.InvariantCulture);
        if (project is null)
        {
            return null;
        }

        try
        {
            long? used = await ReadUsedBytesAsync(project, now, cancellationToken).ConfigureAwait(false);
            SpaceInfo? space = used is { } bytes ? new SpaceInfo(null, bytes, null) : null;
            lock (_gate)
            {
                _cached = space;
                _cachedUntil = now + GcsConstants.SpaceCacheLifetime;
            }

            return space;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.AccessDenied or StorageErrorKind.NotFound
            or StorageErrorKind.NotSupported or StorageErrorKind.Unknown or StorageErrorKind.InvalidConfiguration)
        {
            GcsLog.SpaceUnavailable(_logger, exception);
            lock (_gate)
            {
                _refusedUntil = now + GcsConstants.SpaceRefusalBackoff;
            }

            return null;
        }
    }

    private async Task<long?> ReadUsedBytesAsync(string project, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string filter = string.Create(
            CultureInfo.InvariantCulture,
            $"metric.type = \"{GcsConstants.TotalBytesMetric}\" AND resource.type = \"gcs_bucket\" AND resource.labels.bucket_name = \"{_session.Bucket}\"");
        string start = (now - GcsConstants.SpaceSampleWindow).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string end = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        double total = 0;
        bool any = false;
        string? token = null;
        do
        {
            string? current = token;
            Uri address = GcsClient.Service(
                _session.Client.Endpoints.Monitoring,
                "v3/projects/" + GcsKeys.Escape(project) + "/timeSeries",
                new GcsQuery()
                    .Add("filter", filter)
                    .Add("interval.startTime", start)
                    .Add("interval.endTime", end)
                    .Add("pageToken", current));
            GcsTimeSeriesList page = await _session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, address),
                GcsJsonContext.Default.GcsTimeSeriesList,
                new GcsRequest { Operation = "Reading the bucket size", Context = GcsErrorContext.Service, Idempotent = true },
                cancellationToken).ConfigureAwait(false);

            foreach (GcsTimeSeries series in page.TimeSeries ?? [])
            {
                GcsPoint? newest = (series.Points ?? [])
                    .Where(point => point.Value is not null)
                    .OrderByDescending(point => point.Interval?.EndTime ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();
                if (newest?.Value is { } value && (value.DoubleValue ?? value.Int64Value) is { } bytes && double.IsFinite(bytes) && bytes >= 0)
                {
                    total += bytes;
                    any = true;
                }
            }

            token = string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
        }
        while (token is not null);

        return any ? (long)Math.Round(total) : null;
    }
}

/// <summary>
/// The signed-in account, from the OpenID Connect user-info endpoint (the sign-in asks for the e-mail address
/// for exactly this). A token without that permission gives "cannot tell".
/// </summary>
internal sealed class GcsAccountReader
{
    private readonly HttpClient _http;
    private readonly GcsEndpoints _endpoints;
    private readonly ILogger _logger;
    private AccountInfo? _account;

    public GcsAccountReader(HttpClient http, GcsEndpoints endpoints, ILogger logger)
    {
        _http = http;
        _endpoints = endpoints;
        _logger = logger;
    }

    public async Task<AccountInfo?> ReadAsync(CancellationToken cancellationToken, string? accessToken = null)
    {
        if (Volatile.Read(ref _account) is { } known)
        {
            return known;
        }

        var client = new GcsClient(_http, _endpoints, null, _logger, TimeProvider.System, retryDelays: []);
        try
        {
            GcsUserInfo info = await client.SendJsonAsync(
                () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, _endpoints.UserInfo);
                    if (accessToken is not null)
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    }

                    return request;
                },
                GcsJsonContext.Default.GcsUserInfo,
                new GcsRequest { Operation = "Reading the account", Context = GcsErrorContext.Service, Idempotent = true },
                cancellationToken).ConfigureAwait(false);

            string? display = info.Email ?? info.Name ?? info.Subject;
            if (string.IsNullOrWhiteSpace(display))
            {
                return null;
            }

            var account = new AccountInfo { Id = info.Subject, DisplayName = display, Email = info.Email };
            Volatile.Write(ref _account, account);
            return account;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.AccessDenied or StorageErrorKind.AuthenticationRequired
            or StorageErrorKind.NotFound or StorageErrorKind.NotSupported or StorageErrorKind.Unknown)
        {
            GcsLog.AccountUnavailable(_logger, exception);
            return null;
        }
    }
}

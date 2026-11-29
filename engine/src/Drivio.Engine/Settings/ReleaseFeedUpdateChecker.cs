using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Settings;

namespace Drivio.Engine.Settings;

/// <summary>What <see cref="ReleaseFeedUpdateChecker"/> needs to know.</summary>
public sealed record ReleaseFeedOptions
{
    /// <summary>
    /// The environment variable that overrides the release feed for development and tests (an absolute
    /// <c>https</c> address, or <c>http</c> on the loopback interface).
    /// </summary>
    public const string FeedEnvironmentVariable = "DRIVIO_UPDATE_FEED";

    /// <summary>The public GitHub Releases endpoint used when no override is configured.</summary>
    public static Uri BuiltInFeed { get; } = new("https://api.github.com/repos/udonsari0101/Drivio/releases");

    /// <summary>The time limit of one check: 30 seconds.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Supplies the feed address at the time of each check; <see langword="null"/> from the function means no feed. By default, the environment can override the built-in feed.</summary>
    public Func<Uri?> FeedAddress { get; init; } = static () => Resolve(null);

    /// <summary>Supplies the user's preference for pre-releases at the time of each check. Default: never.</summary>
    public Func<bool> IncludePrereleases { get; init; } = static () => false;

    /// <summary>The version of the running product. Default: the informational version of this assembly.</summary>
    public string CurrentVersion { get; init; } = ProductVersion.Current;

    /// <summary>The time limit of one check. Default <see cref="DefaultTimeout"/>.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>
    /// The development override when acceptable, then the address in the settings, then the built-in feed.
    /// </summary>
    /// <param name="setting">The value of <see cref="UpdateSettings.FeedAddress"/>.</param>
    /// <returns>The feed address.</returns>
    public static Uri Resolve(string? setting) => FromEnvironment() ?? FromSetting(setting) ?? BuiltInFeed;

    /// <summary>Reads the feed address of the settings (<see cref="UpdateSettings.FeedAddress"/>).</summary>
    /// <param name="setting">The setting's value.</param>
    /// <returns>The address when it is an absolute <c>https</c> address without user information; otherwise <see langword="null"/>.</returns>
    public static Uri? FromSetting(string? setting) =>
        !string.IsNullOrWhiteSpace(setting) && setting.Length <= UpdateSettings.MaxFeedAddressLength
        && Uri.TryCreate(setting.Trim(), UriKind.Absolute, out Uri? address)
        && address.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(address.UserInfo)
            ? address
            : null;

    /// <summary>Reads <see cref="FeedEnvironmentVariable"/>.</summary>
    /// <returns>The address when it is set and acceptable (<see cref="IsAcceptableFeed"/>); otherwise <see langword="null"/>.</returns>
    public static Uri? FromEnvironment()
    {
        string? text = Environment.GetEnvironmentVariable(FeedEnvironmentVariable);
        return Uri.TryCreate(text?.Trim(), UriKind.Absolute, out Uri? address) && IsAcceptableFeed(address) ? address : null;
    }

    /// <summary>Tells whether an address may be used as a feed: <c>https</c>, or <c>http</c> to the loopback interface.</summary>
    /// <param name="address">The address.</param>
    /// <returns><see langword="true"/> when acceptable.</returns>
    public static bool IsAcceptableFeed(Uri? address) =>
        address is { IsAbsoluteUri: true }
        && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback));
}

/// <summary>The version of the running product.</summary>
public static class ProductVersion
{
    /// <summary>The informational version of the engine assembly without build metadata (the part after <c>+</c>).</summary>
    public static string Current { get; } = Read();

    private static string Read()
    {
        string? version = typeof(ProductVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(ProductVersion).Assembly.GetName().Version?.ToString(3);
        if (string.IsNullOrWhiteSpace(version))
        {
            return "0.0.0";
        }

        int plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? version[..plus] : version;
    }
}

/// <summary>
/// Looks for a newer release in GitHub Releases or an explicitly configured feed, a JSON document
/// <c>{ "releases": [ { "version": "1.2.0", "published": "2026-12-01T00:00:00Z", "downloadPage": "https://...", "prerelease": false } ] }</c>.
/// It sends the application version and nothing about the user or the machine.
/// Thread-safe; concurrent checks share one request.
/// </summary>
public sealed class ReleaseFeedUpdateChecker : IUpdateChecker, IDisposable
{
    private const int MaxFeedBytes = 1024 * 1024;

    private readonly ReleaseFeedOptions _options;
    private readonly ILogger _logger;
    private readonly HttpClient? _ownedClient;
    private readonly HttpClient? _client;
    private readonly Lock _sync = new();
    private Task<UpdateCheckResult>? _running;

    /// <summary>Creates the checker.</summary>
    /// <param name="options">Feed and preferences; <see langword="null"/> for the defaults.</param>
    /// <param name="httpClient">The client to send the request with; <see langword="null"/> creates one on first use.</param>
    /// <param name="logger">Receives diagnostics; <see langword="null"/> for none.</param>
    public ReleaseFeedUpdateChecker(ReleaseFeedOptions? options = null, HttpClient? httpClient = null, ILogger<ReleaseFeedUpdateChecker>? logger = null)
    {
        _options = options ?? new ReleaseFeedOptions();
        _logger = logger ?? NullLogger<ReleaseFeedUpdateChecker>.Instance;
        if (httpClient is null)
        {
            _ownedClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 3 })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _client = _ownedClient;
        }
        else
        {
            _client = httpClient;
        }
    }

    /// <inheritdoc />
    public async ValueTask<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<UpdateCheckResult> task;
        lock (_sync)
        {
            if (_running is null || _running.IsCompleted)
            {
                _running = Task.Run(() => RunAsync(), CancellationToken.None);
            }

            task = _running;
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Disposes the client this checker created.</summary>
    public void Dispose() => _ownedClient?.Dispose();

    /// <summary>Compares two version texts: dotted numbers, optionally followed by <c>-</c> and a pre-release label, which sorts before the release. Pure.</summary>
    /// <returns>Negative, zero or positive as <paramref name="left"/> is older than, equal to or newer than <paramref name="right"/>.</returns>
    internal static int CompareVersions(string left, string right)
    {
        (Version leftCore, string? leftLabel) = Split(left);
        (Version rightCore, string? rightLabel) = Split(right);
        int core = leftCore.CompareTo(rightCore);
        if (core != 0)
        {
            return core;
        }

        if (leftLabel is null || rightLabel is null)
        {
            return leftLabel is null ? (rightLabel is null ? 0 : 1) : -1;
        }

        return string.CompareOrdinal(leftLabel, rightLabel);

        static (Version Core, string? Label) Split(string text)
        {
            string trimmed = text.Trim().TrimStart('v', 'V');
            int plus = trimmed.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0)
            {
                trimmed = trimmed[..plus];
            }

            int dash = trimmed.IndexOf('-', StringComparison.Ordinal);
            string core = dash >= 0 ? trimmed[..dash] : trimmed;
            string? label = dash >= 0 ? trimmed[(dash + 1)..] : null;
            string[] parts = core.Split('.');
            int[] numbers = new int[4];
            for (int i = 0; i < Math.Min(parts.Length, 4); i++)
            {
                _ = int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]);
            }

            return (new Version(numbers[0], numbers[1], numbers[2], numbers[3]), string.IsNullOrEmpty(label) ? null : label);
        }
    }

    private async Task<UpdateCheckResult> RunAsync()
    {
        string current = _options.CurrentVersion;
        Uri? feed = _options.FeedAddress();
        if (feed is null)
        {
            _logger.LogInformation("No release feed is configured; the update check was not carried out.");
            return Failed(current, SettingsStringKeys.Update.NoFeed);
        }

        if (!ReleaseFeedOptions.IsAcceptableFeed(feed) || _client is null)
        {
            _logger.LogInformation("The configured release feed is not an acceptable address; the update check was not carried out.");
            return Failed(current, SettingsStringKeys.Update.FailedFeed);
        }

        byte[] body;
        bool builtIn = string.Equals(feed.AbsoluteUri, ReleaseFeedOptions.BuiltInFeed.AbsoluteUri, StringComparison.Ordinal);
        try
        {
            using var timeout = new CancellationTokenSource(_options.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, feed);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(builtIn ? "application/vnd.github+json" : "application/json"));
            if (builtIn)
            {
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            }

            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Drivio", current));
            using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation("The release feed answered {Status}.", (int)response.StatusCode);
                return Failed(current, SettingsStringKeys.Update.FailedFeed);
            }

            if (response.Content.Headers.ContentLength > MaxFeedBytes)
            {
                return Failed(current, SettingsStringKeys.Update.FailedFeed);
            }

            if (builtIn && response.RequestMessage?.RequestUri != ReleaseFeedOptions.BuiltInFeed)
            {
                return Failed(current, SettingsStringKeys.Update.FailedFeed);
            }

            using var buffer = new MemoryStream();
            Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxFeedBytes)
                    {
                        return Failed(current, SettingsStringKeys.Update.FailedFeed);
                    }

                    buffer.Write(chunk, 0, read);
                }
            }

            body = buffer.ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            _logger.LogInformation("The release feed could not be reached ({Type}).", exception.GetType().Name);
            return Failed(current, SettingsStringKeys.Update.FailedOffline);
        }

        bool includePrereleases = _options.IncludePrereleases();
        return builtIn
            ? GitHubReleaseFeed.Evaluate(body, current, includePrereleases, OperatingSystem.IsWindows() ? RuntimeInformation.OSArchitecture : null)
            : Evaluate(body, current, includePrereleases);
    }

    /// <summary>Picks the newest admissible release of a feed document. Pure.</summary>
    internal static UpdateCheckResult Evaluate(byte[] feed, string currentVersion, bool includePrereleases)
    {
        Release? newest = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(feed, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("releases", out JsonElement releases) || releases.ValueKind != JsonValueKind.Array)
            {
                return Failed(currentVersion, SettingsStringKeys.Update.FailedFeed);
            }

            foreach (JsonElement element in releases.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("version", out JsonElement versionElement)
                    || versionElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(versionElement.GetString()))
                {
                    continue;
                }

                bool prerelease = element.TryGetProperty("prerelease", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
                if (prerelease && !includePrereleases)
                {
                    continue;
                }

                DateTimeOffset? published = element.TryGetProperty("published", out JsonElement date)
                    && date.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset when)
                        ? when
                        : null;
                Uri? page = element.TryGetProperty("downloadPage", out JsonElement link)
                    && link.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(link.GetString(), UriKind.Absolute, out Uri? address)
                    && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
                        ? address
                        : null;
                var candidate = new Release(versionElement.GetString()!.Trim(), published, page);
                if (newest is null || CompareVersions(candidate.Version, newest.Version) > 0)
                {
                    newest = candidate;
                }
            }
        }
        catch (JsonException)
        {
            return Failed(currentVersion, SettingsStringKeys.Update.FailedFeed);
        }

        if (newest is null)
        {
            return new UpdateCheckResult { CurrentVersion = currentVersion, IsUpToDate = true, LatestVersion = currentVersion };
        }

        bool newer = CompareVersions(newest.Version, currentVersion) > 0;
        return new UpdateCheckResult
        {
            CurrentVersion = currentVersion,
            IsUpToDate = !newer,
            LatestVersion = newest.Version,
            ReleaseDate = newest.Published,
            DownloadPage = newer ? newest.DownloadPage : null,
        };
    }

    private static UpdateCheckResult Failed(string current, string key) =>
        new() { CurrentVersion = current, IsUpToDate = false, FailureKey = key };

    private sealed record Release(string Version, DateTimeOffset? Published, Uri? DownloadPage);
}

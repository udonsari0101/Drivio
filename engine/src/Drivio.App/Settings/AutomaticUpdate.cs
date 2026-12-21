using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Engine.Settings;

namespace Drivio.App.Settings;

/// <summary>
/// Owns at most one installation candidate on the UI thread. The engine's existing update clock
/// supplies a version hint. The app independently checks the official feed before staging any bytes.
/// No download can shut down the app. Only an explicit, successful exit can consume the candidate.
/// </summary>
internal sealed class AutomaticUpdate(
    string currentVersion,
    ILogger logger,
    Func<CancellationToken, Task<UpdateCheckResult>>? check = null,
    Func<UpdateInstallerAsset, IProgress<long>, CancellationToken, Task<StagedUpdateInstaller>>? download = null)
{
    private CancellationTokenSource? _work;
    private StagedUpdateInstaller? _stage;
    private UpdateInstallerAsset? _asset;
    private DateTimeOffset? _lastCheck;
    private bool _stopped;

    internal event EventHandler? Changed;
    internal string? VersionHint { get; private set; }
    internal bool Ready => _stage is not null;
    internal bool Busy => _work is not null;
    internal int Percent { get; private set; }
    internal bool Failed { get; private set; }
    internal UpdateCheckResult? Offer { get; private set; }

    internal static bool Official(string? feed) =>
        ReleaseFeedOptions.FromEnvironment() is null
        && (string.IsNullOrWhiteSpace(feed) || ReleaseFeedOptions.FromSetting(feed) == ReleaseFeedOptions.BuiltInFeed);

    private string? Eligible(UpdateSettings settings)
    {
        if (settings is not { CheckAutomatically: true, InstallOnExit: true, IncludePrereleases: false, AvailableVersion: { } latest }
            || !Official(settings.FeedAddress) || !Version.TryParse(currentVersion, out var current)
            || !Version.TryParse(latest, out var next) || next <= current
            || string.Equals(latest, settings.SkippedVersion, StringComparison.OrdinalIgnoreCase))
            return null;
        return latest;
    }

    private async Task<UpdateCheckResult> CheckOfficialAsync(CancellationToken token)
    {
        using var checker = new ReleaseFeedUpdateChecker(new ReleaseFeedOptions
        {
            CurrentVersion = currentVersion,
            FeedAddress = static () => ReleaseFeedOptions.BuiltInFeed,
        });
        return await checker.CheckAsync(token).ConfigureAwait(false);
    }

    internal async Task ObserveAsync(UpdateSettings settings)
    {
        if (_stopped) return;
        string? latest = Eligible(settings);
        if (latest != VersionHint) Clear();
        if (Ready && _stage is not null && !File.Exists(_stage.FilePath)) Clear();
        if (latest is null || Ready || Busy || (Failed && _lastCheck == settings.LastCheckedUtc)) return;

        VersionHint = latest;
        _lastCheck = settings.LastCheckedUtc;
        using var work = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        _work = work;
        Failed = false;
        Percent = 0;
        Changed?.Invoke(this, EventArgs.Empty);
        StagedUpdateInstaller? candidate = null;
        try
        {
            UpdateCheckResult result = await (check ?? CheckOfficialAsync)(work.Token).ConfigureAwait(true);
            work.Token.ThrowIfCancellationRequested();
            if (result is not { FailureKey: null, IsUpToDate: false, InstallerAsset: { } asset }
                || result.CurrentVersion != currentVersion || result.LatestVersion != latest
                || !VerifiedUpdateDownloader.IsTrustedAsset(asset, latest))
                throw new InvalidDataException("No matching official release.");

            Offer = result;
            Changed?.Invoke(this, EventArgs.Empty);
            var progress = new Progress<long>(received =>
            {
                if (_work != work) return;
                Percent = (int)Math.Clamp(received * 100 / asset.Size, 0, 100);
                Changed?.Invoke(this, EventArgs.Empty);
            });
            candidate = await (download ?? new VerifiedUpdateDownloader().DownloadAsync)(asset, progress, work.Token).ConfigureAwait(true);
            work.Token.ThrowIfCancellationRequested();
            if (_work != work || !Official(settings.FeedAddress)) return;
            _asset = asset;
            _stage = candidate;
            candidate = null;
            logger.LogInformation("Drivio {Version} is ready to install at a clean exit.", latest);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_work == work)
            {
                Failed = true;
                logger.LogWarning("Automatic update could not be prepared ({Kind}).", ex.GetType().Name);
            }
        }
        finally
        {
            candidate?.Delete();
            if (_work == work)
            {
                _work = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    // Manual installation takes priority. Reuse only the exact asset confirmed by the user.
    internal StagedUpdateInstaller? Take(UpdateInstallerAsset asset)
    {
        if (_asset != asset || _stage is null) return null;
        if (!File.Exists(_stage.FilePath))
        {
            Clear();
            return null;
        }
        StagedUpdateInstaller? stage = _stage;
        _stage = null;
        Clear();
        return stage;
    }

    internal static bool CleanExit(ShutdownResult shutdown) =>
        shutdown is { Outcome: ShutdownOutcome.Completed, PendingUploadsLeft: 0,
            PendingUploadBytesLeft: 0, DrivesInUse.Count: 0, Error: null };

    internal StagedUpdateInstaller? Finish(UpdateSettings settings, ShutdownResult shutdown)
    {
        if (_stopped || _asset is null || VersionHint != Eligible(settings)
            || !CleanExit(shutdown)) return null;
        _stopped = true;
        return Take(_asset);
    }

    internal void Stop()
    {
        _stopped = true;
        Clear();
    }

    private void Clear()
    {
        CancellationTokenSource? work = _work;
        _work = null;
        work?.Cancel();
        _stage?.Delete();
        _stage = null;
        _asset = null;
        Offer = null;
        Failed = false;
        VersionHint = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

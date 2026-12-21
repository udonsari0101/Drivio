using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Settings;

internal sealed partial class UpdateSection
{
    private readonly VerifiedUpdateDownloader _downloader = new();
    private CancellationTokenSource? _downloadCancellation;

    [ObservableProperty]
    public partial string AutomaticStatus { get; private set; } = string.Empty;

    public override Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Services.UpdateInstaller?.Automatic is { } automatic)
        {
            automatic.Changed -= OnAutomaticChanged;
            automatic.Changed += OnAutomaticChanged;
            RefreshAutomaticStatus();
        }
        return Task.CompletedTask;
    }

    private void OnAutomaticChanged(object? sender, EventArgs args) => RefreshAutomaticStatus();

    private void RefreshAutomaticStatus()
    {
        AutomaticUpdate? automatic = Services.UpdateInstaller?.Automatic;
        AutomaticStatus = automatic switch
        {
            { Ready: true } => Localizer.Format(UiStringKeys.Settings.UpdateReadyOnExit, automatic.VersionHint!),
            { Failed: true } => Localizer[UiStringKeys.Settings.UpdateFailed],
            { Busy: true } => Localizer.Format(UiStringKeys.Settings.UpdateDownloading, automatic.Percent),
            _ => string.Empty,
        };
        if (automatic?.Offer is { } offer && _result != offer && InstallOnExit && CanEnableInstallOnExit && !IsChecking)
        {
            _result = offer;
            UpdateTexts(Editor.Current);
        }
        DownloadAndInstallCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Whether a verified Setup asset is available for this installed app and architecture.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadAndInstallCommand))]
    public partial bool CanInstallUpdate { get; private set; }

    /// <summary>Download progress or a clear outcome after cancellation or failure.</summary>
    [ObservableProperty]
    public partial string InstallStatusText { get; private set; } = string.Empty;

    /// <summary>True while a download, integrity check, or exit handoff is underway.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadAndInstallCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    public partial bool IsDownloading { get; private set; }

    private void RefreshInstallAvailability() => CanInstallUpdate =
        _result is { FailureKey: null, IsUpToDate: false, LatestVersion: { } version, InstallerAsset: { } asset }
        && Services.UpdateInstaller?.IsInstalledApp == true
            && VerifiedUpdateDownloader.IsTrustedAsset(asset, version);

    private bool CanInstall() => CanInstallUpdate && !IsChecking && !IsDownloading
        && Services.UpdateInstaller?.Automatic.Busy != true;

    /// <summary>Confirms, downloads, verifies, and exits through the regular drive shutdown before installer launch.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task DownloadAndInstallAsync()
    {
        UpdateInstallerAsset? asset = _result?.InstallerAsset;
        UpdateInstallCoordinator? installer = Services.UpdateInstaller;
        if (!CanInstall() || asset is null || installer?.IsInstalledApp != true || !VerifiedUpdateDownloader.IsTrustedAsset(asset, _result?.LatestVersion))
        {
            return;
        }

        bool confirmed = await Services.Dialogs.ConfirmAsync(
            Localizer[UiStringKeys.Settings.UpdateDownloadInstall],
            Localizer.Format(UiStringKeys.Settings.UpdateConfirm, _result?.LatestVersion ?? string.Empty),
            Localizer[UiStringKeys.Settings.UpdateDownloadInstall]).ConfigureAwait(true);
        if (!confirmed || !CanInstall() || _result?.InstallerAsset != asset)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _downloadCancellation = cancellation;
        IsDownloading = true;
        InstallStatusText = Localizer.Format(UiStringKeys.Settings.UpdateDownloading, 0);
        try
        {
            var progress = new Progress<long>(received =>
            {
                if (_downloadCancellation != cancellation || cancellation.IsCancellationRequested) return;
                InstallStatusText = Localizer.Format(UiStringKeys.Settings.UpdateDownloading,
                    Math.Clamp(received * 100 / asset.Size, 0, 100));
            });
            StagedUpdateInstaller stage = installer.Automatic.Take(asset)
                ?? await _downloader.DownloadAsync(asset, progress, cancellation.Token).ConfigureAwait(true);
            if (cancellation.IsCancellationRequested)
            {
                stage.Delete();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            _downloadCancellation = null;
            CancelDownloadCommand.NotifyCanExecuteChanged();
            InstallStatusText = Localizer[UiStringKeys.Settings.UpdateVerifying];
            bool exiting = await installer.ExitForInstallAsync(stage).ConfigureAwait(true);
            if (!exiting)
            {
                InstallStatusText = Localizer[UiStringKeys.Settings.UpdateExitCancelled];
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            InstallStatusText = Localizer[UiStringKeys.Settings.UpdateCancelled];
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // HTTP exceptions can contain signed CDN query strings; log only the exception kind.
            Logger.LogWarning("Update installation handoff failed ({Kind}).", exception.GetType().Name);
            InstallStatusText = Localizer[UiStringKeys.Settings.UpdateFailed];
        }
        finally
        {
            _downloadCancellation = null;
            IsDownloading = false;
        }
    }

    private bool CanCancelDownload() => IsDownloading && _downloadCancellation is { IsCancellationRequested: false };

    /// <summary>Cancels an in-flight download and removes its staging directory.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    private void CancelDownload() => _downloadCancellation?.Cancel();

    /// <inheritdoc />
    public override void Close()
    {
        _downloadCancellation?.Cancel();
        if (Services.UpdateInstaller?.Automatic is { } automatic)
            automatic.Changed -= OnAutomaticChanged;
    }
}

using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>One drive's line of the cache usage.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Text">The line: name, cached size, size waiting to be uploaded.</param>
internal sealed record CacheDriveRow(Guid DriveId, string Text)
{
    /// <summary>What a screen reader announces for the line (never the record's generated text).</summary>
    /// <returns>The line.</returns>
    public override string ToString() => Text;
}

/// <summary>One cached file of the list from which the user deletes entries.</summary>
internal sealed partial class CachedFileRow : ObservableObject
{
    /// <summary>Creates the row.</summary>
    /// <param name="file">The cached file.</param>
    /// <param name="localizer">The texts.</param>
    public CachedFileRow(CachedFileInfo file, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(localizer);
        File = file;
        Name = VfsPath.GetName(file.Path) is { Length: > 0 } name ? name : file.Path;
        SizeText = localizer.Format(UiStringKeys.Uploads.Progress, localizer.FormatSize(file.CachedBytes), localizer.FormatSize(file.FileSize));
        LastUsedText = file.LastClosedAt == default ? string.Empty : file.LastClosedAt.ToLocalTime().ToString("g", localizer.Culture);
        CanDelete = !file.IsInUse && !file.HasPendingChanges;
        StateText = CanDelete ? string.Empty : localizer[UiStringKeys.Settings.CacheInUse];
    }

    /// <summary>The cached file.</summary>
    public CachedFileInfo File { get; }

    /// <summary>The file name.</summary>
    public string Name { get; }

    /// <summary>The path inside the drive (tool-tip).</summary>
    public string Path => File.Path;

    /// <summary>Cached bytes of the file size.</summary>
    public string SizeText { get; }

    /// <summary>When the file was last closed.</summary>
    public string LastUsedText { get; }

    /// <summary>"In use" for an entry that cannot be deleted now; otherwise empty.</summary>
    public string StateText { get; }

    /// <summary>False for an entry that is open or holds changes not uploaded yet.</summary>
    public bool CanDelete { get; }

    /// <summary>Whether the user selected the row for deletion.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>What a screen reader announces for the row (never the type name).</summary>
    /// <returns>The file's name and size.</returns>
    public override string ToString() => Name + " " + SizeText;
}

/// <summary>
/// "Cache": the cache folder (browse, default; a change reconnects the connected drives after a confirmation),
/// the read and write lifetimes with one default button, the optional size limit per drive, encryption where
/// Windows offers it, keeping content across sessions, the usage per drive, clearing the cache, opening the
/// folder, and the list of cached files of a drive with selected or age-based deletion.
/// </summary>
internal sealed partial class CacheSection : SettingsSection
{
    private const int MaxDeletionAgeDays = 3650;
    private string _defaultRoot;
    private long _filesRequest;

    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public CacheSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Cache, SettingsStringKeys.Sections.Cache, "Cache")
    {
        _defaultRoot = services.Environment.Paths.DefaultCacheRoot;
        ReadLifetimes = DurationText.Choices(services.Localizer, EngineLimits.CacheLifetimeChoicesSeconds, EngineLimits.DefaultReadCacheLifetimeSeconds, SettingsStringKeys.Durations.None);
        WriteLifetimes = DurationText.Choices(services.Localizer, EngineLimits.CacheLifetimeChoicesSeconds, EngineLimits.DefaultWriteCacheLifetimeSeconds, SettingsStringKeys.Durations.None);
    }

    /// <summary>The cache root in force (the default folder when none is set).</summary>
    [ObservableProperty]
    public partial string Folder { get; private set; } = string.Empty;

    /// <summary>True when the default folder is in use.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DefaultFolderCommand))]
    public partial bool IsDefaultFolder { get; private set; } = true;

    /// <summary>The read lifetimes to choose from.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<int>> ReadLifetimes { get; private set; }

    /// <summary>The write lifetimes to choose from.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<int>> WriteLifetimes { get; private set; }

    /// <summary>The read lifetime in seconds.</summary>
    [ObservableProperty]
    public partial int ReadLifetimeSeconds { get; set; }

    /// <summary>The write lifetime in seconds.</summary>
    [ObservableProperty]
    public partial int WriteLifetimeSeconds { get; set; }

    /// <summary>Whether the cache of each drive is bounded.</summary>
    [ObservableProperty]
    public partial bool LimitSize { get; set; }

    /// <summary>The size limit per drive in GB, as typed.</summary>
    [ObservableProperty]
    public partial string SizeLimitText { get; set; } = string.Empty;

    /// <summary>Whether the cache folder is encrypted with the Windows file encryption.</summary>
    [ObservableProperty]
    public partial bool EncryptContent { get; set; }

    /// <summary>True when Windows offers file encryption on this machine (the switch is shown only then).</summary>
    [ObservableProperty]
    public partial bool IsEncryptionAvailable { get; private set; }

    /// <summary>Whether cached content is kept after the drives disconnect.</summary>
    [ObservableProperty]
    public partial bool RetainAcrossSessions { get; set; }

    /// <summary>The usage line: space used and space free on the cache disk.</summary>
    [ObservableProperty]
    public partial string UsageText { get; private set; } = string.Empty;

    /// <summary>The usage of each drive.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<CacheDriveRow> DriveUsage { get; private set; } = [];

    /// <summary>The drives whose cached files can be listed.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<Guid>> Drives { get; private set; } = [];

    /// <summary>The drive whose cached files are listed.</summary>
    [ObservableProperty]
    public partial Guid? SelectedDriveId { get; set; }

    /// <summary>The cached files of the selected drive, most recently closed first.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    public partial IReadOnlyList<CachedFileRow> Files { get; private set; } = [];

    /// <summary>Minimum age in whole days for deleting cached content across all drives.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteOlderCommand))]
    public partial string AgeDaysText { get; set; } = "30";

    /// <summary>Explains why the age-based delete control cannot be used.</summary>
    [ObservableProperty]
    public partial string AgeDaysError { get; private set; } = string.Empty;

    /// <summary>True while the cache is being cleared or read.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearCacheCommand), nameof(DeleteSelectedCommand), nameof(DeleteOlderCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>The statistics last read; <see langword="null"/> before the first read.</summary>
    public CacheStatistics? Statistics { get; private set; }

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        IsEncryptionAvailable = Services.Session.Status.Facts.FileEncryptionAvailable;
        Drives = [.. Services.Session.Drives.Select(drive => new Choice<Guid>(drive.Definition.Id, _ => drive.Definition.Name, Localizer))];
        await RefreshUsageAsync(cancellationToken).ConfigureAwait(true);
        SelectedDriveId ??= Drives.FirstOrDefault()?.Value;
    }

    /// <inheritdoc />
    public override void RefreshTexts()
    {
        Refresh(ReadLifetimes);
        Refresh(WriteLifetimes);
        UpdateAgeDaysError();
        UpdateUsageTexts();
    }

    /// <summary>Reads the usage figures again.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A task.</returns>
    public async Task RefreshUsageAsync(CancellationToken cancellationToken)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            Statistics = await engine.Cache.GetStatisticsAsync(cancellationToken).ConfigureAwait(true);
            if (string.IsNullOrEmpty(Editor.Current.Cache.Folder) && Statistics.RootDirectory.Length > 0)
            {
                _defaultRoot = Statistics.RootDirectory;
            }

            Load(Editor.Current);
            UpdateUsageTexts();
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <summary>Reads the cached files of the selected drive again.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    public async Task RefreshFilesAsync()
    {
        long request = ++_filesRequest;
        Files = [];
        if (Editor.Engine is not { } engine || SelectedDriveId is not { } driveId)
        {
            return;
        }

        try
        {
            IReadOnlyList<CachedFileInfo> files = await engine.Cache.ListFilesAsync(driveId, CancellationToken.None).ConfigureAwait(true);
            if (!IsCurrent())
            {
                return;
            }

            PropertyChangedEventHandler selectionChanged = (_, _) => DeleteSelectedCommand.NotifyCanExecuteChanged();
            var rows = new List<CachedFileRow>(files.Count);
            foreach (CachedFileInfo file in files.Where(file => file.DriveId == driveId))
            {
                var row = new CachedFileRow(file, Localizer);
                row.PropertyChanged += selectionChanged;
                rows.Add(row);
            }

            if (rows.Count > 0)
            {
                Files = rows;
            }
        }
        catch (EngineException exception)
        {
            if (IsCurrent())
            {
                Editor.ReportUnreachable(exception);
            }
        }

        bool IsCurrent() => _filesRequest == request && SelectedDriveId == driveId && ReferenceEquals(Editor.Engine, engine);
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        AppCacheSettings cache = settings.Cache;
        IsDefaultFolder = string.IsNullOrWhiteSpace(cache.Folder);
        Folder = IsDefaultFolder ? _defaultRoot : cache.Folder!;
        Show(
            ReadLifetimes,
            cache.ReadLifetimeSeconds,
            () => DurationText.Choices(Localizer, EngineLimits.CacheLifetimeChoicesSeconds, cache.ReadLifetimeSeconds, SettingsStringKeys.Durations.None),
            list => ReadLifetimes = list,
            value => ReadLifetimeSeconds = value,
            nameof(ReadLifetimeSeconds));
        Show(
            WriteLifetimes,
            cache.WriteLifetimeSeconds,
            () => DurationText.Choices(Localizer, EngineLimits.CacheLifetimeChoicesSeconds, cache.WriteLifetimeSeconds, SettingsStringKeys.Durations.None),
            list => WriteLifetimes = list,
            value => WriteLifetimeSeconds = value,
            nameof(WriteLifetimeSeconds));
        LimitSize = cache.LimitSize;
        SizeLimitText = cache.SizeLimitGigabytes.ToString(CultureInfo.CurrentCulture);
        EncryptContent = cache.EncryptContent;
        RetainAcrossSessions = cache.RetainAcrossSessions;
    }

    partial void OnReadLifetimeSecondsChanged(int value) =>
        _ = Change(settings => settings with { Cache = settings.Cache with { ReadLifetimeSeconds = value } });

    partial void OnWriteLifetimeSecondsChanged(int value) =>
        _ = Change(settings => settings with { Cache = settings.Cache with { WriteLifetimeSeconds = value } });

    partial void OnLimitSizeChanged(bool value)
    {
        if (IsLoading)
        {
            return;
        }

        if (!TryReadSizeLimit(out int gigabytes))
        {
            gigabytes = Editor.Current.Cache.SizeLimitGigabytes;
        }

        _ = Change(settings => settings with { Cache = settings.Cache with { LimitSize = value, SizeLimitGigabytes = gigabytes } });
    }

    partial void OnSizeLimitTextChanged(string value)
    {
        if (IsLoading)
        {
            return;
        }

        if (!TryReadSizeLimit(out int gigabytes))
        {
            Errors.Set(new SettingValidationError
            {
                Key = SettingKeys.CacheSizeLimit,
                Code = SettingValidationCode.OutOfRange,
                MessageKey = SettingsStringKeys.Validation.OutOfRange,
                Arguments = [AppCacheSettings.MinSizeLimitGigabytes.ToString(CultureInfo.InvariantCulture), AppCacheSettings.MaxSizeLimitGigabytes.ToString(CultureInfo.InvariantCulture)],
            });
            return;
        }

        _ = Change(settings => settings with { Cache = settings.Cache with { SizeLimitGigabytes = gigabytes } });
    }

    partial void OnEncryptContentChanged(bool value)
    {
        if (!IsLoading)
        {
            _ = ChangeWithReconnectAsync(settings => settings with { Cache = settings.Cache with { EncryptContent = value } });
        }
    }

    partial void OnRetainAcrossSessionsChanged(bool value) =>
        _ = Change(settings => settings with { Cache = settings.Cache with { RetainAcrossSessions = value } });

    partial void OnSelectedDriveIdChanged(Guid? value) => _ = RefreshFilesAsync();

    partial void OnAgeDaysTextChanged(string value) => UpdateAgeDaysError();

    /// <summary>Lets the user pick another cache folder and applies it (the connected drives reconnect after a confirmation).</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        string? folder = Services.Dialogs.PickFolder(new FileDialogRequest
        {
            Title = Localizer[UiStringKeys.Settings.CacheFolderDialogTitle],
            InitialDirectory = Directory.Exists(Folder) ? Folder : null,
        });
        if (folder is null)
        {
            return;
        }

        await SetFolderAsync(folder).ConfigureAwait(true);
    }

    /// <summary>Applies a cache folder (<see langword="null"/> for the default); asks first when connected drives must reconnect.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>What became of the change; <see langword="null"/> when the user declined.</returns>
    public async Task<SettingsChangeOutcome?> SetFolderAsync(string? folder)
    {
        SettingsChangeOutcome? outcome = await ChangeWithReconnectAsync(settings => settings with { Cache = settings.Cache with { Folder = folder } }).ConfigureAwait(true);
        Load(Editor.Current);
        if (outcome == SettingsChangeOutcome.Applied)
        {
            await RefreshUsageAsync(CancellationToken.None).ConfigureAwait(true);
        }

        return outcome;
    }

    private bool CanUseDefaultFolder() => !IsDefaultFolder;

    /// <summary>Returns to the default cache folder.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanUseDefaultFolder))]
    private Task DefaultFolderAsync() => SetFolderAsync(null);

    /// <summary>Sets both lifetimes back to their defaults.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task DefaultLifetimesAsync()
    {
        await Editor.ApplyAsync(Section, settings => settings with
        {
            Cache = settings.Cache with
            {
                ReadLifetimeSeconds = EngineLimits.DefaultReadCacheLifetimeSeconds,
                WriteLifetimeSeconds = EngineLimits.DefaultWriteCacheLifetimeSeconds,
            },
        }).ConfigureAwait(true);
        Load(Editor.Current);
    }

    /// <summary>Opens the cache folder in File Explorer.</summary>
    [RelayCommand]
    private void OpenFolder() => Services.Launcher.OpenFolder(Folder);

    private bool CanClear() => !IsBusy;

    /// <summary>Deletes the cached content of every drive after a confirmation; files waiting to be uploaded are kept.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanClear))]
    private async Task ClearCacheAsync()
    {
        bool confirmed = await Services.Dialogs.ConfirmAsync(
            Localizer[SettingsStringKeys.Cache.Clear],
            Localizer[UiStringKeys.Settings.CacheClearConfirm],
            Localizer[SettingsStringKeys.Cache.Clear]).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await DeleteAsync(new CacheDeleteRequest { Scope = CacheDeleteScope.All }).ConfigureAwait(true);
    }

    private bool CanDeleteSelected() => !IsBusy && SelectedDriveId is { } driveId && Files.Any(row => IsSelectedForDelete(row, driveId));

    private static bool IsSelectedForDelete(CachedFileRow row, Guid driveId) => row.IsSelected && row.CanDelete && row.File.DriveId == driveId;

    private bool CanDeleteOlder() => !IsBusy && TryReadAgeDays(out _);

    /// <summary>Deletes files last closed more than the entered number of days ago on all drives.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanDeleteOlder))]
    private async Task DeleteOlderAsync()
    {
        if (!TryReadAgeDays(out int days) || IsBusy)
        {
            return;
        }

        bool confirmed = await Services.Dialogs.ConfirmAsync(
            Localizer[UiStringKeys.Settings.CacheDeleteOlder],
            Localizer.Format(UiStringKeys.Settings.CacheOlderConfirm, days),
            Localizer[UiStringKeys.Settings.CacheDeleteOlder]).ConfigureAwait(true);
        if (!confirmed || IsBusy || !TryReadAgeDays(out int currentDays) || currentDays != days)
        {
            return;
        }

        await DeleteAsync(new CacheDeleteRequest
        {
            Scope = CacheDeleteScope.OlderThan,
            OlderThan = Services.Time.GetUtcNow().AddDays(-days),
        }).ConfigureAwait(true);
    }

    /// <summary>Deletes the selected cached files of the selected drive.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
    private Task DeleteSelectedAsync()
    {
        if (IsBusy || SelectedDriveId is not { } driveId)
        {
            return Task.CompletedTask;
        }

        string[] keys = [.. Files.Where(row => IsSelectedForDelete(row, driveId)).Select(row => row.File.CacheKey)];
        return keys.Length == 0
            ? Task.CompletedTask
            : DeleteAsync(new CacheDeleteRequest { Scope = CacheDeleteScope.Selected, DriveId = driveId, CacheKeys = keys });
    }

    private async Task DeleteAsync(CacheDeleteRequest request)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        IsBusy = true;
        Editor.ShowStatus(Localizer[UiStringKeys.Settings.CacheClearing]);
        try
        {
            CacheDeleteResult result = await engine.Cache.DeleteAsync(request, CancellationToken.None).ConfigureAwait(true);
            Logger.LogInformation(
                "Cache delete ({Scope}): {Deleted} deleted, {Skipped} skipped, {Failed} failed.", request.Scope, result.DeletedFiles, result.SkippedFiles, result.FailedFiles);
            Editor.ShowStatus(Localizer.Format(SettingsStringKeys.Cache.Cleared, result.DeletedFiles, Localizer.FormatSize(result.FreedBytes)));
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshUsageAsync(CancellationToken.None).ConfigureAwait(true);
        await RefreshFilesAsync().ConfigureAwait(true);
    }

    private async Task<SettingsChangeOutcome?> ChangeWithReconnectAsync(Func<AppSettings, AppSettings> change)
    {
        AppSettings candidate = change(Editor.Current);
        if (candidate.RequiresDriveReconnect(Editor.Current))
        {
            int connected = Services.Session.Drives.Count(drive => drive.Status.Mount is not null || drive.Status.State == DriveState.Connected);
            if (connected > 0)
            {
                bool confirmed = await Services.Dialogs.ConfirmAsync(
                    Localizer[SettingsStringKeys.Sections.Cache],
                    Localizer.Format(SettingsStringKeys.Cache.ReconnectConfirmation, connected)).ConfigureAwait(true);
                if (!confirmed)
                {
                    Load(Editor.Current);
                    return null;
                }
            }
        }

        return await Editor.ApplyAsync(Section, change).ConfigureAwait(true);
    }

    private bool TryReadSizeLimit(out int gigabytes) =>
        int.TryParse(SizeLimitText?.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out gigabytes)
        && gigabytes is >= AppCacheSettings.MinSizeLimitGigabytes and <= AppCacheSettings.MaxSizeLimitGigabytes;

    private bool TryReadAgeDays(out int days) =>
        int.TryParse(AgeDaysText?.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out days)
        && days is >= 1 and <= MaxDeletionAgeDays;

    private void UpdateAgeDaysError() =>
        AgeDaysError = TryReadAgeDays(out _) ? string.Empty : Localizer[UiStringKeys.Settings.CacheOlderInvalid];

    private void UpdateUsageTexts()
    {
        if (Statistics is not { } statistics)
        {
            UsageText = string.Empty;
            DriveUsage = [];
            return;
        }

        string free = statistics.DiskFreeBytes is { } bytes ? Localizer.FormatSize(bytes) : Localizer[UiStringKeys.Common.Unknown];
        UsageText = Localizer.Format(SettingsStringKeys.Cache.Usage, Localizer.FormatSize(statistics.TotalBytes), free);
        var names = Services.Session.Drives.ToDictionary(drive => drive.Definition.Id, drive => drive.Definition.Name);
        DriveUsage =
        [
            .. statistics.Drives.Select(drive => new CacheDriveRow(
                drive.DriveId,
                Localizer.Format(
                    UiStringKeys.Settings.CacheDriveUsage,
                    names.GetValueOrDefault(drive.DriveId) ?? drive.DriveId.ToString("D", CultureInfo.InvariantCulture),
                    Localizer.FormatSize(drive.CachedBytes),
                    Localizer.FormatSize(drive.PendingBytes)))),
        ];
    }
}

using System.Globalization;
using MahApps.Metro.IconPacks;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>How full a drive's storage is, for the colour of its capacity bar (UIS-021).</summary>
public enum CapacityLevel
{
    /// <summary>Nothing is known about the capacity: the bar is empty.</summary>
    Unknown = 0,

    /// <summary>Below the warning threshold.</summary>
    Normal = 1,

    /// <summary>At least <see cref="DrivePresentation.WarningFraction"/> used.</summary>
    Warning = 2,

    /// <summary>At least <see cref="DrivePresentation.CriticalFraction"/> used.</summary>
    Critical = 3,
}

/// <summary>The capacity line of a drive row: bar, colour, sentence and tool-tip.</summary>
/// <param name="Fraction">The used share, 0 to 1; <see langword="null"/> when unknown.</param>
/// <param name="Level">The colour class of the bar.</param>
/// <param name="Text">The capacity sentence ("free of total", "used", or "capacity unknown").</param>
/// <param name="Tooltip">The detail for the tool-tip; <see langword="null"/> when nothing more is known.</param>
public sealed record CapacityPresentation(double? Fraction, CapacityLevel Level, string Text, string? Tooltip)
{
    /// <summary>
    /// The short amount of the table's Used column: "12.4 GB of 50 GB", only the used size when the total is not
    /// known, <see langword="null"/> when nothing is known.
    /// </summary>
    public string? Amount { get; init; }
}

/// <summary>The status filter of the drive list (docs/UI.md, "Drives": the combo box of the command bar).</summary>
public enum DriveListFilter
{
    /// <summary>Every drive.</summary>
    All = 0,

    /// <summary>The connected drives.</summary>
    Connected = 1,

    /// <summary>The drives that are not connected (also those connecting, failed or waiting).</summary>
    NotConnected = 2,

    /// <summary>The drives that need attention: sign-in required, failed, storage unavailable, invalid settings.</summary>
    NeedsAttention = 3,
}

/// <summary>
/// Pure presentation rules of the drive screens: the generic storage glyphs, the badge glyphs, the capacity line,
/// the account and path texts, the sort order of the list and the address preview. No state; thread-safe.
/// </summary>
internal static class DrivePresentation
{
    /// <summary>The used share from which the capacity bar shows the warning colour (own choice, checklist 15.2).</summary>
    public const double WarningFraction = 0.80;

    /// <summary>The used share from which the capacity bar shows the critical colour (own choice, checklist 15.2).</summary>
    public const double CriticalFraction = 0.95;

    /// <summary>The text of the table's Used column: "{0} of {1}" (used size, total size).</summary>
    public const string UsedOfTotalKey = UiStringKeys.Drives.UsedOfTotal;

    /// <summary>The key of the Name column of the drive table (sorts by <see cref="DriveSortField.Name"/>).</summary>
    public const string NameColumn = "Name";

    /// <summary>The key of the Drive column (sorts by <see cref="DriveSortField.MountPoint"/>).</summary>
    public const string DriveColumn = "MountPoint";

    /// <summary>The key of the Storage column (sorts by <see cref="DriveSortField.StorageType"/>).</summary>
    public const string StorageColumn = "StorageType";

    /// <summary>The key of the Status column (sorts by <see cref="DriveSortField.State"/>).</summary>
    public const string StatusColumn = "State";

    /// <summary>The sort field of a column of the drive table.</summary>
    /// <param name="columnKey">The column's key (<see cref="NameColumn"/>, <see cref="DriveColumn"/>, <see cref="StorageColumn"/>, <see cref="StatusColumn"/>).</param>
    /// <returns>The field; <see langword="null"/> for a column that does not sort.</returns>
    public static DriveSortField? GetSortField(string? columnKey) => columnKey switch
    {
        NameColumn => DriveSortField.Name,
        DriveColumn => DriveSortField.MountPoint,
        StorageColumn => DriveSortField.StorageType,
        StatusColumn => DriveSortField.State,
        _ => null,
    };

    /// <summary>
    /// The order after a click on a column header: a new column sorts ascending, the sorted column reverses, and a
    /// third click on it returns to the manual order (docs/UI.md, "Drives").
    /// </summary>
    /// <param name="field">The field in force.</param>
    /// <param name="direction">The direction in force.</param>
    /// <param name="clicked">The field of the clicked column.</param>
    /// <returns>The new field and direction.</returns>
    public static (DriveSortField Field, SortDirection Direction) NextSort(DriveSortField field, SortDirection direction, DriveSortField clicked)
    {
        if (clicked == DriveSortField.Manual || field != clicked)
        {
            return (clicked, SortDirection.Ascending);
        }

        return direction == SortDirection.Ascending
            ? (clicked, SortDirection.Descending)
            : (DriveSortField.Manual, SortDirection.Ascending);
    }

    /// <summary>Tells whether a drive passes the status filter.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="isConnected">Whether the drive is connected.</param>
    /// <param name="needsAttention">Whether the drive needs attention (its status mark is a warning or an error).</param>
    /// <returns><see langword="true"/> when the drive is shown.</returns>
    public static bool MatchesFilter(DriveListFilter filter, bool isConnected, bool needsAttention) => filter switch
    {
        DriveListFilter.Connected => isConnected,
        DriveListFilter.NotConnected => !isConnected,
        DriveListFilter.NeedsAttention => needsAttention,
        _ => true,
    };

    /// <summary>Tells whether one of a drive's texts contains the search, ignoring case as the culture does.</summary>
    /// <param name="search">The search text; blank matches everything.</param>
    /// <param name="culture">The culture that compares.</param>
    /// <param name="texts">The drive's texts: name, storage, mount point, account, remote path.</param>
    /// <returns><see langword="true"/> when the drive is shown.</returns>
    public static bool MatchesSearch(string? search, CultureInfo culture, params string?[] texts)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(texts);
        string wanted = search?.Trim() ?? string.Empty;
        if (wanted.Length == 0)
        {
            return true;
        }

        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
        return texts.Any(text => !string.IsNullOrEmpty(text) && culture.CompareInfo.IndexOf(text, wanted, options) >= 0);
    }

    /// <summary>
    /// The Drive cell of the table: the letter (<c>R:</c>), or for a folder mount the folder's name after
    /// <c>…\</c>, or the automatic-letter word; with the full mount point as its tool-tip.
    /// </summary>
    /// <param name="drive">The drive.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The cell's text and tool-tip.</returns>
    public static (string Text, string Tooltip) GetDriveCell(DriveSnapshot drive, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(drive);
        ArgumentNullException.ThrowIfNull(localizer);
        string mountPoint = GetMountPoint(drive, localizer);
        if (GetMountFolder(drive) is { } folder)
        {
            // The folder's own name (docs/UI.md, "Drives": the folder name, the full path as tool-tip); the cell trims
            // it at its end.
            string name = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
            return (name.Length > 0 ? name : folder, mountPoint);
        }

        return (Drivio.App.Tray.TrayMenuBuilder.GetMountText(drive) is { Length: > 0 } letter ? letter : localizer[UiStringKeys.Drives.RowLetterAutomatic], mountPoint);
    }

    /// <summary>True when the drive is (or will be) mounted on a folder: its Drive cell shows a folder name in the text face, not a letter in the monospace face.</summary>
    /// <param name="drive">The drive.</param>
    /// <returns>True for a folder mount.</returns>
    public static bool IsFolderMount(DriveSnapshot drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        return GetMountFolder(drive) is not null;
    }

    private static string? GetMountFolder(DriveSnapshot drive)
    {
        string? folder = drive.Status.Mount is { } mount
            ? mount.Letter is null ? mount.FolderPath ?? mount.RootPath : null
            : drive.Definition.Mount.Target == MountTargetKind.Folder ? drive.Definition.Mount.FolderPath : null;
        return folder is { Length: > 0 } ? folder : null;
    }

    /// <summary>The mount point of the details: the root in use (<c>R:\</c> or the folder), else the stored letter or folder, else "automatic".</summary>
    /// <param name="drive">The drive.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The text.</returns>
    public static string GetMountPoint(DriveSnapshot drive, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(drive);
        ArgumentNullException.ThrowIfNull(localizer);
        if (drive.Status.Mount is { } mount)
        {
            return mount.Letter is { } letter ? letter + ":\\" : mount.FolderPath ?? mount.RootPath;
        }

        DriveMountOptions options = drive.Definition.Mount;
        if (options.Target == MountTargetKind.Folder && options.FolderPath is { Length: > 0 } path)
        {
            return path;
        }

        return options.Letter is { } stored ? stored + ":\\" : localizer[DriveStringKeys.Choices.LetterAutomatic];
    }

    /// <summary>
    /// The address of the details: the alternate address in use, the server address of an address-based storage
    /// (scheme, host, port, path), or the remote folder, bucket or container of any other.
    /// </summary>
    /// <param name="drive">The drive.</param>
    /// <returns>The text; empty when the drive mounts a whole account.</returns>
    public static string GetAddress(DriveSnapshot drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        if (drive.Status.AddressIndex is > 0 && drive.Status.Address is { Length: > 0 } alternate)
        {
            return alternate;
        }

        DriveDefinition definition = drive.Definition;
        if (definition.FindDescriptor() is { ShowsAddressPreview: true } descriptor
            && GetAddressPreview(descriptor, definition.GetEffectiveSettings(descriptor)) is { } preview)
        {
            return preview;
        }

        return GetRemotePath(definition);
    }
    /// <summary>The glyph of a gallery tab.</summary>
    /// <param name="category">The tab.</param>
    /// <returns>A generic glyph of the icon pack (no third-party logo).</returns>
    public static PackIconMaterialKind GetCategoryGlyph(ProviderCategory category) => category switch
    {
        ProviderCategory.Personal => PackIconMaterialKind.AccountOutline,
        ProviderCategory.Business => PackIconMaterialKind.BriefcaseOutline,
        ProviderCategory.Enterprise => PackIconMaterialKind.DatabaseOutline,
        _ => PackIconMaterialKind.Nas,
    };

    /// <summary>The glyph of a storage kind on its tile and on the drive row: generic per category and protocol, never a vendor's logo.</summary>
    /// <param name="descriptor">The storage kind; <see langword="null"/> for a kind this build does not know.</param>
    /// <returns>The glyph.</returns>
    public static PackIconMaterialKind GetStorageGlyph(ProviderDescriptor? descriptor)
    {
        if (descriptor is null)
        {
            return PackIconMaterialKind.HelpCircleOutline;
        }

        return descriptor.Family switch
        {
            ProviderFamilies.WebDav => descriptor.Preset.ServerBrand is null ? PackIconMaterialKind.Web : PackIconMaterialKind.Nas,
            ProviderFamilies.Sftp => PackIconMaterialKind.ConsoleNetworkOutline,
            ProviderFamilies.Ftp => PackIconMaterialKind.FolderNetworkOutline,
            ProviderFamilies.S3 or ProviderFamilies.BackblazeB2 or ProviderFamilies.GoogleCloudStorage => PackIconMaterialKind.BucketOutline,
            ProviderFamilies.AzureStorage or ProviderFamilies.Swift => PackIconMaterialKind.DatabaseOutline,
            ProviderFamilies.SasLsaf => PackIconMaterialKind.ArchiveOutline,
            ProviderFamilies.LocalFolder => PackIconMaterialKind.FolderOutline,
            _ => descriptor.Category == ProviderCategory.Business ? PackIconMaterialKind.CloudLockOutline : PackIconMaterialKind.CloudOutline,
        };
    }

    /// <summary>The glyph of a row badge.</summary>
    /// <param name="kind">The indicator.</param>
    /// <returns>The glyph.</returns>
    public static PackIconMaterialKind GetBadgeGlyph(DriveIndicatorKind kind) => kind switch
    {
        DriveIndicatorKind.ReadActivity => PackIconMaterialKind.AlphaRCircleOutline,
        DriveIndicatorKind.WriteActivity => PackIconMaterialKind.AlphaWCircleOutline,
        DriveIndicatorKind.NetworkDrive => PackIconMaterialKind.LanConnect,
        DriveIndicatorKind.LocalDisk => PackIconMaterialKind.Harddisk,
        DriveIndicatorKind.PublicScope => PackIconMaterialKind.AccountGroupOutline,
        DriveIndicatorKind.FolderMount => PackIconMaterialKind.FolderOutline,
        DriveIndicatorKind.SecureConnection => PackIconMaterialKind.ShieldCheckOutline,
        DriveIndicatorKind.AutoConnect => PackIconMaterialKind.PlayCircleOutline,
        DriveIndicatorKind.ConnectAtBoot => PackIconMaterialKind.Power,
        DriveIndicatorKind.SignInEachTime => PackIconMaterialKind.AccountKeyOutline,
        DriveIndicatorKind.ReadOnly => PackIconMaterialKind.PencilOffOutline,
        DriveIndicatorKind.FileLock => PackIconMaterialKind.FileLockOutline,
        DriveIndicatorKind.Proxy => PackIconMaterialKind.Web,
        DriveIndicatorKind.DownloadLimit => PackIconMaterialKind.DownloadOutline,
        DriveIndicatorKind.UploadLimit => PackIconMaterialKind.UploadOutline,
        DriveIndicatorKind.AlternateAddress => PackIconMaterialKind.SwapHorizontal,
        DriveIndicatorKind.PendingUploads => PackIconMaterialKind.CloudUploadOutline,
        _ => PackIconMaterialKind.AlertCircleOutline,
    };

    /// <summary>The colour class of a used share.</summary>
    /// <param name="fraction">The used share; <see langword="null"/> when unknown.</param>
    /// <returns>The level.</returns>
    public static CapacityLevel GetLevel(double? fraction) => fraction switch
    {
        null => CapacityLevel.Unknown,
        >= CriticalFraction => CapacityLevel.Critical,
        >= WarningFraction => CapacityLevel.Warning,
        _ => CapacityLevel.Normal,
    };

    /// <summary>The capacity line of a drive.</summary>
    /// <remarks>
    /// The storage's figures as last read, with the drive's declared total capacity (OPT-001) taking the place of
    /// a total the storage does not report. The used share is used ÷ total, or (total − free) ÷ total.
    /// </remarks>
    /// <param name="definition">The drive.</param>
    /// <param name="status">Its live state.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The line.</returns>
    public static CapacityPresentation GetCapacity(DriveDefinition definition, DriveStatus status, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(localizer);

        SpaceInfo? space = status.Space;
        long? total = space?.TotalBytes is > 0 ? space.TotalBytes : null;
        if (total is null && definition.Advanced.CapacityGigabytes is { } declared && declared > 0)
        {
            total = (long)declared * 1024 * 1024 * 1024;
        }

        long? used = space?.UsedBytes;
        long? free = space?.FreeBytes;
        if (used is null && total is { } t && free is { } f)
        {
            used = Math.Max(0, t - f);
        }

        if (free is null && total is { } t2 && used is { } u)
        {
            free = Math.Max(0, t2 - u);
        }

        if (total is { } totalBytes && used is { } usedBytes)
        {
            double fraction = Math.Clamp((double)usedBytes / totalBytes, 0, 1);
            string freeText = localizer.FormatSize(free ?? Math.Max(0, totalBytes - usedBytes));
            string totalText = localizer.FormatSize(totalBytes);
            string tooltip = localizer.Format(
                Drivio.Localization.UiStringKeys.Drives.CapacityTooltip,
                localizer.FormatSize(usedBytes),
                totalText,
                Math.Floor(fraction * 100).ToString(CultureInfo.InvariantCulture),
                freeText);
            return new CapacityPresentation(fraction, GetLevel(fraction), localizer.Format(DriveStringKeys.Row.CapacityFreeOfTotal, freeText, totalText), tooltip)
            {
                Amount = localizer.Format(UsedOfTotalKey, localizer.FormatSize(usedBytes), totalText),
            };
        }

        if (used is { } onlyUsed)
        {
            return new CapacityPresentation(null, CapacityLevel.Unknown, localizer.Format(DriveStringKeys.Row.CapacityUsed, localizer.FormatSize(onlyUsed)), null)
            {
                Amount = localizer.FormatSize(onlyUsed),
            };
        }

        string label = free is { } onlyFree
            ? localizer.Format(DriveStringKeys.Row.CapacityFree, localizer.FormatSize(onlyFree))
            : space?.TotalBytes is { } onlyTotal
                ? localizer.Format(DriveStringKeys.Row.CapacityTotal, localizer.FormatSize(onlyTotal))
                : localizer[status.Capacity == CapacityState.Pending ? DriveStringKeys.Row.CapacityPending : DriveStringKeys.Row.CapacityUnknown];
        return new CapacityPresentation(null, CapacityLevel.Unknown, label, label) { Amount = label };
    }

    /// <summary>The account text of a row: the signed-in account of a cloud drive, <c>user@host</c> of a server drive.</summary>
    /// <param name="definition">The drive.</param>
    /// <param name="status">Its live state.</param>
    /// <returns>The text; empty when nothing is known.</returns>
    public static string GetAccountText(DriveDefinition definition, DriveStatus status)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(status);
        if (status.Account is { DisplayName.Length: > 0 } account)
        {
            return account.Email is { Length: > 0 } email && !string.Equals(email, account.DisplayName, StringComparison.OrdinalIgnoreCase)
                ? email
                : account.DisplayName;
        }

        return definition.GetAccountIdentity();
    }

    /// <summary>The tool-tip of the account text: for a server drive the account, host and port; and the address in use when it is an alternate one.</summary>
    /// <param name="definition">The drive.</param>
    /// <param name="status">Its live state.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The tool-tip; <see langword="null"/> when there is nothing to add.</returns>
    public static string? GetAccountTooltip(DriveDefinition definition, DriveStatus status, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(localizer);
        var lines = new List<string>();
        ProviderDescriptor? descriptor = definition.FindDescriptor();
        if (descriptor?.GetField(FieldKeys.Host) is not null)
        {
            IReadOnlyDictionary<string, string> settings = definition.GetEffectiveSettings(descriptor);
            settings.TryGetValue(FieldKeys.Host, out string? host);
            settings.TryGetValue(FieldKeys.Port, out string? port);
            settings.TryGetValue(FieldKeys.UserName, out string? user);
            if (!string.IsNullOrWhiteSpace(host))
            {
                lines.Add(localizer.Format(DriveStringKeys.Row.AccountAtHost, user ?? string.Empty, host, port ?? string.Empty));
            }
        }

        if (status.AddressIndex is > 0 && status.Address is { Length: > 0 } address)
        {
            lines.Add(localizer.Format(DriveStringKeys.Indicators.AlternateAddress, address));
        }

        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// The remote root shown inside the capacity bar: the path of a path-based storage (with <c>/</c> for its
    /// root), the chosen folder of a cloud drive that mounts a folder, the bucket or container of an object store.
    /// </summary>
    /// <param name="definition">The drive.</param>
    /// <returns>The text; empty when the drive mounts a whole account.</returns>
    public static string GetRemotePath(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ProviderDescriptor? descriptor = definition.FindDescriptor();
        if (descriptor is null)
        {
            return string.Empty;
        }

        if (descriptor.GetField(FieldKeys.Path) is not null)
        {
            string path = definition.GetSetting(FieldKeys.Path) ?? definition.GetSetting(FieldKeys.HomePath) ?? descriptor.Preset.Path ?? "/";
            return path.StartsWith('/') ? path : "/" + path;
        }

        if (descriptor.GetField(FieldKeys.Folder) is not null
            && string.Equals(definition.GetSetting(FieldKeys.Location), ChoiceValues.LocationFolder, StringComparison.Ordinal)
            && RemoteFolderLink.TryParse(definition.GetSetting(FieldKeys.Folder), out RemoteFolderLink? folder))
        {
            return folder.Name;
        }

        foreach (string key in new[] { FieldKeys.Bucket, FieldKeys.AzureContainer, FieldKeys.Container, FieldKeys.Site })
        {
            if (descriptor.GetField(key) is { } field)
            {
                return definition.GetSetting(field.DisplayValueKey) ?? definition.GetSetting(key) ?? string.Empty;
            }
        }

        return string.Empty;
    }

    /// <summary>Orders the drives for the list: the engine's manual order, or by a field (DRV-025).</summary>
    /// <param name="drives">The drives in the engine's list order.</param>
    /// <param name="field">The sort field.</param>
    /// <param name="direction">The sort direction (ignored for the manual order).</param>
    /// <param name="culture">The culture that compares names.</param>
    /// <returns>The drives in display order; ties keep the manual order.</returns>
    public static IReadOnlyList<DriveSnapshot> Sort(IReadOnlyList<DriveSnapshot> drives, DriveSortField field, SortDirection direction, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(drives);
        ArgumentNullException.ThrowIfNull(culture);
        if (field == DriveSortField.Manual)
        {
            return drives;
        }

        StringComparer names = StringComparer.Create(culture, ignoreCase: true);
        var indexed = drives.Select((drive, index) => (drive, index)).ToList();
        Comparison<(DriveSnapshot Drive, int Index)> compare = field switch
        {
            DriveSortField.Name => (a, b) => names.Compare(a.Drive.Definition.DisplayLabel, b.Drive.Definition.DisplayLabel),
            DriveSortField.MountPoint => (a, b) => CompareMountPoints(a.Drive, b.Drive),
            DriveSortField.StorageType => (a, b) => names.Compare(StorageName(a.Drive.Definition), StorageName(b.Drive.Definition)),
            DriveSortField.State => (a, b) => StateRank(a.Drive.Status.State).CompareTo(StateRank(b.Drive.Status.State)),
            _ => (_, _) => 0,
        };

        int sign = direction == SortDirection.Descending ? -1 : 1;
        indexed.Sort((a, b) =>
        {
            int result = compare(a, b) * sign;
            return result != 0 ? result : a.index.CompareTo(b.index);
        });
        return [.. indexed.Select(entry => entry.drive)];
    }

    /// <summary>The name of a drive's storage kind, for sorting and for titles.</summary>
    /// <param name="definition">The drive.</param>
    /// <returns>The catalogue's display name, or the storage key for a kind this build does not know.</returns>
    public static string StorageName(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.FindDescriptor()?.DisplayName ?? definition.StorageKey;
    }

    /// <summary>The scheme the address line of a form shows for a protocol family, before the host.</summary>
    /// <param name="family">The provider family.</param>
    /// <param name="secure">Whether the secure connection is chosen.</param>
    /// <returns>The scheme with <c>://</c>, or <see langword="null"/> for families without a server address.</returns>
    public static string? GetScheme(string family, bool secure) => family switch
    {
        ProviderFamilies.WebDav or ProviderFamilies.SasLsaf => secure ? "https://" : "http://",
        ProviderFamilies.Ftp => secure ? "ftps://" : "ftp://",
        ProviderFamilies.Sftp => "sftp://",
        _ => null,
    };

    /// <summary>The address preview of an address-based form: scheme, host, port (when not the scheme's own) and path.</summary>
    /// <param name="descriptor">The storage kind.</param>
    /// <param name="values">The form's values.</param>
    /// <returns>The address, or <see langword="null"/> while the host is missing.</returns>
    public static string? GetAddressPreview(ProviderDescriptor descriptor, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(values);
        if (!descriptor.ShowsAddressPreview || !values.TryGetValue(FieldKeys.Host, out string? host) || string.IsNullOrWhiteSpace(host)
            || host.StartsWith('.'))
        {
            return null;
        }

        bool secure = values.TryGetValue(FieldKeys.Secure, out string? secureText) && bool.TryParse(secureText, out bool on) && on;
        string scheme = GetScheme(descriptor.Family, secure) ?? (secure ? "https://" : "http://");
        values.TryGetValue(FieldKeys.Port, out string? port);
        values.TryGetValue(FieldKeys.Path, out string? path);
        string trimmedHost = host.Trim();
        string hostPart = trimmedHost.Contains(':') && !trimmedHost.StartsWith('[') ? "[" + trimmedHost + "]" : trimmedHost;
        string portPart = string.IsNullOrWhiteSpace(port) || port.Trim() == DefaultPort(scheme) ? string.Empty : ":" + port.Trim();
        string pathPart = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim().StartsWith('/') ? path.Trim() : "/" + path.Trim();
        return scheme + hostPart + portPart + pathPart;
    }

    private static string DefaultPort(string scheme) => scheme switch
    {
        "https://" => "443",
        "http://" => "80",
        "ftp://" => "21",
        "ftps://" => "990",
        "sftp://" => "22",
        _ => string.Empty,
    };

    private static int CompareMountPoints(DriveSnapshot a, DriveSnapshot b)
    {
        string first = MountKey(a);
        string second = MountKey(b);
        return string.Compare(first, second, StringComparison.OrdinalIgnoreCase);
    }

    private static string MountKey(DriveSnapshot drive)
    {
        if (drive.Status.Mount is { } mount)
        {
            return mount.Letter is { } letter ? letter.ToString() : "~" + mount.FolderPath;
        }

        DriveMountOptions options = drive.Definition.Mount;
        return options.Target == MountTargetKind.Folder
            ? "~" + options.FolderPath
            : options.Letter is { } stored ? stored.ToString() : "}";
    }

    private static int StateRank(DriveState state) => state switch
    {
        DriveState.Connected => 0,
        DriveState.SavingPendingUploads or DriveState.Disconnecting => 1,
        DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.Reconnecting => 2,
        DriveState.SignInRequired or DriveState.Error => 3,
        _ => 4,
    };
}

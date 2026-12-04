using System.Globalization;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>Which status filter of the drive list a drive belongs to (docs/UI.md "Drives", command bar).</summary>
internal enum DriveFilter
{
    All,
    Connected,
    NotConnected,
    Attention,
}

/// <summary>
/// The groups of the wizard's storage list: what the user needs to have ready (docs/UI.md "Add and edit drive",
/// Storage). The order of the members is the order of the groups.
/// </summary>
internal enum StorageNeed
{
    /// <summary>Cloud services that use browser sign-in.</summary>
    Browser,

    /// <summary>Services with their own account fields (e-mail or user name and password).</summary>
    Account,

    /// <summary>A server address: WebDAV, SFTP, FTP, the NAS presets and other servers with a host field.</summary>
    Server,

    /// <summary>Object storage with access keys: S3-compatible services, Azure, Backblaze B2, Google Cloud Storage, Swift.</summary>
    Keys,
}

/// <summary>One entry of the wizard's storage list: the storage type and, when it cannot be chosen, why.</summary>
/// <param name="Descriptor">The catalogue entry.</param>
/// <param name="Unavailable">The answer of <see cref="CapabilityProfileExtensions.CanUseStorage"/> for an entry shown
/// disabled (a kind the machine policy disables); <see langword="null"/> when the entry can be chosen.</param>
internal sealed record StorageChoice(ProviderDescriptor Descriptor, CapabilityAnswer? Unavailable)
{
    public bool IsAvailable => Unavailable is null;
}

/// <summary>The sortable columns of the drive table; <see cref="Manual"/> is the engine's order.</summary>
internal enum DriveSortColumn
{
    Manual,
    Name,
    Drive,
    Storage,
    Status,
}

/// <summary>
/// Pure presentation rules of the drive screens: state texts and marks, storage glyphs, mount, location, capacity and
/// option texts. They read the drive's definition and live status only; no engine call.
/// </summary>
internal static class DriveFacts
{
    /// <summary>Capacity bar colours: Warning from 80 % used, Danger from 95 % (docs/UI.md "Status marks").</summary>
    public const double WarningFraction = 0.80;
    public const double DangerFraction = 0.95;

    /// <summary>States in which the drive is idle and can be connected, edited and removed.</summary>
    public static bool IsStable(DriveState state) =>
        state is DriveState.Disconnected or DriveState.Error or DriveState.SignInRequired;

    /// <summary>
    /// States in which Edit… is offered: the stable states, and Connected, where the wizard opens read-only (as in the
    /// Windows client).
    /// </summary>
    public static bool CanEdit(DriveState state) => IsStable(state) || state == DriveState.Connected;

    /// <summary>
    /// The scheme the "secure connection" switch selects, shown after the box where it leads the address row
    /// ("https://"); <see langword="null"/> for a storage without one. The same rule as the Windows client.
    /// </summary>
    public static string? Scheme(string family, bool secure) => family switch
    {
        ProviderFamilies.WebDav or ProviderFamilies.SasLsaf => secure ? "https://" : "http://",
        ProviderFamilies.Ftp => secure ? "ftps://" : "ftp://",
        ProviderFamilies.Sftp => "sftp://",
        _ => null,
    };

    /// <summary>True for a drive mounted on a folder (the Drive column shows the folder name in the text face).</summary>
    public static bool IsFolderMount(DriveSnapshot drive) => drive.Definition.Mount.Target == MountTargetKind.Folder;

    /// <summary>The mark of a state: dot (connected), none (not connected), triangle, cross, or the turning ring.</summary>
    public static StatusTone Tone(DriveState state) => state switch
    {
        DriveState.Connected => StatusTone.Success,
        DriveState.Disconnected => StatusTone.Neutral,
        DriveState.SignInRequired => StatusTone.Warning,
        DriveState.Error => StatusTone.Danger,
        _ => StatusTone.Busy,
    };

    /// <summary>The colour of the state text: plain for connected, secondary for idle and busy, warning, danger.</summary>
    public static StatusTone? TextTone(DriveState state) => state switch
    {
        DriveState.Connected => null,
        DriveState.SignInRequired => StatusTone.Warning,
        DriveState.Error => StatusTone.Danger,
        _ => StatusTone.Neutral,
    };

    public static DriveFilter Category(DriveState state) => state switch
    {
        DriveState.Connected or DriveState.Reconnecting or DriveState.Disconnecting or DriveState.SavingPendingUploads => DriveFilter.Connected,
        DriveState.Error or DriveState.SignInRequired => DriveFilter.Attention,
        _ => DriveFilter.NotConnected,
    };

    public static bool Matches(DriveFilter filter, DriveState state) => filter == DriveFilter.All || Category(state) == filter;

    /// <summary>The short state word.</summary>
    public static string StateWord(MainWindow window, DriveStatus status) => status.State switch
    {
        DriveState.Connected => window.T(DriveStringKeys.States.Connected, window.U("Connected", "연결됨")),
        DriveState.Disconnected => window.T(DriveStringKeys.States.Disconnected, window.U("Not connected", "연결 안 됨")),
        DriveState.Connecting => window.T(DriveStringKeys.States.Connecting, window.U("Connecting", "연결 중")),
        DriveState.WaitingForSignIn => window.T(DriveStringKeys.States.WaitingForSignIn, window.U("Waiting for sign-in", "로그인 대기 중")),
        DriveState.SavingPendingUploads => window.T(DriveStringKeys.States.SavingPendingUploads, window.U("Saving pending uploads", "대기 중인 업로드 저장 중")),
        DriveState.Disconnecting => window.T(DriveStringKeys.States.Disconnecting, window.U("Disconnecting", "연결 해제 중")),
        DriveState.Reconnecting => window.T(DriveStringKeys.States.Reconnecting, window.U("Reconnecting", "다시 연결 중")),
        DriveState.SignInRequired => window.T(DriveStringKeys.States.SignInRequired, window.U("Sign-in required", "로그인 필요")),
        _ => window.T(DriveStringKeys.States.Error, window.U("Error", "오류")),
    };

    /// <summary>
    /// The table's status text (docs/UI.md "Status marks"): the error text of a failed drive, the stage or wait text of
    /// a busy drive, otherwise the state word.
    /// </summary>
    public static string StatusText(MainWindow window, DriveStatus status) =>
        status.State == DriveState.Error && StatusLine(window, status) is { Length: > 0 } error ? error
        : status.State is not (DriveState.Connected or DriveState.Disconnected or DriveState.Error or DriveState.SignInRequired)
            && StatusLine(window, status) is { Length: > 0 } stage ? stage
        : StateWord(window, status);

    /// <summary>
    /// The longer status line: the error text of a failed drive, the stage or wait of a busy drive, nothing otherwise.
    /// </summary>
    public static string? StatusLine(MainWindow window, DriveStatus status)
    {
        if (status.State is DriveState.Error or DriveState.SignInRequired)
            return status.Error is { } error ? window.Localizer.GetText(error) : null;
        if (status.WaitReason != DriveWaitReason.None && DriveStringKeys.WaitReasonText(status.WaitReason) is { } wait)
            return window.T(wait, string.Empty) is { Length: > 0 } text ? text : null;
        if (status.State is DriveState.Connecting or DriveState.Reconnecting && status.Stage is { } stage)
            return window.T(DriveStringKeys.StageName(stage), string.Empty) is { Length: > 0 } text ? text : null;
        return null;
    }

    public static string ProviderName(string key) =>
        StorageCatalog.All.FirstOrDefault(provider => provider.Key == key)?.DisplayName ?? key;

    /// <summary>The mount point as before: the live root, else the stored letter or folder, else "Auto".</summary>
    public static string MountPoint(MainWindow window, DriveSnapshot drive)
    {
        string path = drive.Status.Mount?.RootPath ?? drive.Definition.Mount.GetMountPointText();
        return string.IsNullOrWhiteSpace(path) ? window.T("ui.drives.row.letter.automatic", window.U("Auto", "자동")) : path;
    }

    /// <summary>
    /// The table's Drive column: the letter ("R:") of a letter mount, or the folder's own name of a folder mount (the
    /// full path is the tool-tip).
    /// </summary>
    public static string DriveColumn(MainWindow window, DriveSnapshot drive)
    {
        DriveMountInfo? live = drive.Status.Mount;
        if (drive.Definition.Mount.Target != MountTargetKind.Folder)
        {
            char? letter = live?.Letter ?? drive.Definition.Mount.Letter;
            return letter is { } value
                ? string.Create(CultureInfo.InvariantCulture, $"{value}:")
                : window.T("ui.drives.row.letter.automatic", window.U("Auto", "자동"));
        }
        string path = (live?.FolderPath ?? drive.Definition.Mount.FolderPath ?? string.Empty).TrimEnd('/', '\\');
        int cut = path.LastIndexOfAny(['/', '\\']);
        string name = cut >= 0 ? path[(cut + 1)..] : path;
        return name.Length == 0 ? window.T("ui.drives.row.letter.automatic", window.U("Auto", "자동")) : name;
    }

    /// <summary>The generic glyph of a storage family; never a vendor logo (same rule as the WPF client).</summary>
    public static string StorageGlyph(string storageKey)
    {
        ProviderDescriptor? descriptor = StorageCatalog.All.FirstOrDefault(provider => provider.Key == storageKey);
        if (descriptor is null) return "HelpCircleOutline";
        return descriptor.Family switch
        {
            ProviderFamilies.WebDav => descriptor.Preset.ServerBrand is null ? "Web" : "Nas",
            ProviderFamilies.Sftp => "ConsoleNetworkOutline",
            ProviderFamilies.Ftp => "FolderNetworkOutline",
            ProviderFamilies.S3 or ProviderFamilies.BackblazeB2 or ProviderFamilies.GoogleCloudStorage => "BucketOutline",
            ProviderFamilies.AzureStorage or ProviderFamilies.Swift => "DatabaseOutline",
            ProviderFamilies.SasLsaf => "ArchiveOutline",
            ProviderFamilies.LocalFolder => "FolderOutline",
            _ => descriptor.Category == ProviderCategory.Business ? "CloudLockOutline" : "CloudOutline",
        };
    }

    /// <summary>
    /// The storage list group of a storage type, decided in this order (the rule of docs/UI.md, shared with the WPF
    /// client):
    /// 1. Access keys: the object-storage families (<see cref="ProviderFamilies.S3"/>,
    ///    <see cref="ProviderFamilies.AzureStorage"/>, <see cref="ProviderFamilies.BackblazeB2"/>,
    ///    <see cref="ProviderFamilies.GoogleCloudStorage"/>, <see cref="ProviderFamilies.Swift"/>), or
    ///    <see cref="ProviderDescriptor.Auth"/> includes <see cref="ProviderAuthStyles.AccessKey"/>;
    /// 2. Server address: <see cref="ProviderDescriptor.Category"/> is <see cref="ProviderCategory.Nas"/>, a
    ///    server-brand preset (<see cref="ProviderPreset.ServerBrand"/>), or a persisted <see cref="FieldKeys.Host"/>
    ///    field;
    /// 3. Sign in with a browser: <see cref="ProviderDescriptor.UsesBrowserSignIn"/>;
    /// 4. Email or account and password: the rest.
    /// </summary>
    public static StorageNeed Need(ProviderDescriptor descriptor)
    {
        if (descriptor.Family is ProviderFamilies.S3 or ProviderFamilies.AzureStorage or ProviderFamilies.BackblazeB2
                or ProviderFamilies.GoogleCloudStorage or ProviderFamilies.Swift
            || (descriptor.Auth & ProviderAuthStyles.AccessKey) != 0)
        {
            return StorageNeed.Keys;
        }
        if (descriptor.Category == ProviderCategory.Nas || descriptor.Preset.ServerBrand is not null
            || descriptor.GetField(FieldKeys.Host) is { IsPersisted: true })
        {
            return StorageNeed.Server;
        }
        return descriptor.UsesBrowserSignIn ? StorageNeed.Browser : StorageNeed.Account;
    }

    /// <summary>
    /// The entries of the wizard's storage list under the machine policy, built as the WPF gallery builds its tiles
    /// (Drivio.App GalleryViewModel): nothing when the policy hides the whole gallery; otherwise the gallery entries of
    /// every catalogue category the policy shows (plus the implementable hidden and legacy kinds when it shows retired
    /// kinds), without the kinds it hides and, when it hides the NAS vendor presets, without the server-brand presets
    /// of the NAS category. A kind the engine cannot serve is left out; a kind the policy disables stays, unavailable.
    /// Ordered by <see cref="Need"/>, the server group starting with the protocols and NAS presets, then catalogue
    /// order.
    /// </summary>
    /// <param name="facts">The engine's machine facts; <see langword="null"/> (the demo) or facts that were never
    /// gathered subtract nothing but the policy they carry, so every gallery kind stays available.</param>
    public static IReadOnlyList<StorageChoice> StorageChoices(MachineFacts? facts)
    {
        MachinePolicy policy = facts?.Policy ?? MachinePolicy.None;
        if (policy.HideAllStorageTabs) return [];
        bool known = facts is not null && (facts.GatheredUtc is not null || facts.ImplementedStorageKeys.Count > 0);
        CapabilityProfile? profile = known ? new CapabilityProfile(facts!) : null;
        var entries = new List<StorageChoice>();
        foreach (ProviderCategory category in Enum.GetValues<ProviderCategory>().Where(category => IsCategoryShown(category, policy)))
        {
            IEnumerable<ProviderDescriptor> descriptors = StorageCatalog.GetGallery(category);
            if (policy.ShowRetiredKinds)
            {
                descriptors = descriptors.Concat(StorageCatalog.GetByCategory(category)
                    .Where(descriptor => descriptor.IsImplementable && descriptor.Visibility is ProviderVisibility.Hidden or ProviderVisibility.Legacy));
            }
            foreach (ProviderDescriptor descriptor in descriptors)
            {
                StorageKindPolicy? kind = policy.ForStorage(descriptor.Key);
                if (kind?.Hidden == true) continue;
                if (category == ProviderCategory.Nas && !policy.ShowNasVendorPresets && descriptor.Preset.ServerBrand is not null) continue;
                CapabilityAnswer usable = profile?.CanUseStorage(descriptor.Key)
                    ?? (kind?.Disabled == true ? CapabilityAnswer.Unavailable(CapabilityReason.DisabledByPolicy) : CapabilityAnswer.Available);
                if (usable.IsAvailable) entries.Add(new StorageChoice(descriptor, null));
                else if (kind?.Disabled == true) entries.Add(new StorageChoice(descriptor, usable));
            }
        }
        return
        [
            .. entries.Select((entry, index) => (entry, index))
                .OrderBy(item => Need(item.entry.Descriptor))
                .ThenBy(item => Need(item.entry.Descriptor) == StorageNeed.Server && item.entry.Descriptor.Category != ProviderCategory.Nas)
                .ThenBy(item => item.index)
                .Select(item => item.entry),
        ];

        static bool IsCategoryShown(ProviderCategory category, MachinePolicy policy) => category switch
        {
            ProviderCategory.Personal => policy.ShowPersonalTab,
            ProviderCategory.Business => policy.ShowBusinessTab,
            ProviderCategory.Enterprise => policy.ShowEnterpriseTab,
            ProviderCategory.Nas => policy.ShowNasTab,
            _ => true,
        };
    }

    /// <summary>The account: the signed-in account of a cloud drive, otherwise the stored identity (user@host, key id…).</summary>
    public static string Account(DriveDefinition definition, DriveStatus status)
    {
        if (status.Account is { DisplayName.Length: > 0 } account)
        {
            return account.Email is { Length: > 0 } email && !string.Equals(email, account.DisplayName, StringComparison.OrdinalIgnoreCase)
                ? email
                : account.DisplayName;
        }
        return definition.GetAccountIdentity();
    }

    /// <summary>The remote address: host and port of a server drive, or the endpoint of an object store or WebDAV server.</summary>
    public static string RemoteAddress(DriveDefinition definition, DriveStatus status)
    {
        if (status.AddressIndex is > 0 && status.Address is { Length: > 0 } alternate) return alternate;
        ProviderDescriptor? descriptor = definition.FindDescriptor();
        if (descriptor is null) return string.Empty;
        IReadOnlyDictionary<string, string> settings = definition.GetEffectiveSettings(descriptor);
        if (settings.TryGetValue(FieldKeys.Host, out string? host) && !string.IsNullOrWhiteSpace(host))
        {
            return settings.TryGetValue(FieldKeys.Port, out string? port) && !string.IsNullOrWhiteSpace(port) ? $"{host}:{port}" : host;
        }
        return settings.TryGetValue(FieldKeys.Endpoint, out string? endpoint) ? endpoint.Trim() : string.Empty;
    }

    /// <summary>The remote root: a path, the chosen folder of a cloud drive, or the bucket or container (as the WPF client).</summary>
    public static string RemotePath(DriveDefinition definition)
    {
        ProviderDescriptor? descriptor = definition.FindDescriptor();
        if (descriptor is null) return string.Empty;
        if (descriptor.GetField(FieldKeys.Path) is not null)
        {
            if (descriptor.Family == ProviderFamilies.Sftp && SftpMountPath.FromLoginFolder(definition.Settings) is { } homePath)
            {
                return homePath;
            }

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
                return definition.GetSetting(field.DisplayValueKey) ?? definition.GetSetting(key) ?? string.Empty;
        }
        return string.Empty;
    }

    /// <summary>Remote address and path on one line.</summary>
    public static string RemoteLocation(DriveDefinition definition, DriveStatus status)
    {
        string address = RemoteAddress(definition, status);
        string path = RemotePath(definition);
        if (address.Length == 0) return path;
        if (path.Length == 0 || path == "/") return address;
        return address.EndsWith('/') || path.StartsWith('/') ? address.TrimEnd('/') + path : address + "/" + path;
    }

    /// <summary>
    /// Capacity: the bar fraction (null when unknown), the short "12.4 GB of 50 GB" of the Used column, and the longer
    /// sentence with free space and percentage for tool-tips and the accessible name.
    /// </summary>
    public static (double? Fraction, string Short, string Sentence) Capacity(MainWindow window, DriveDefinition definition, DriveStatus status)
    {
        ILocalizer text = window.Localizer;
        SpaceInfo? space = status.Space;
        long? total = space?.TotalBytes is > 0 ? space.TotalBytes : null;
        if (total is null && definition.Advanced.CapacityGigabytes is { } declared && declared > 0)
            total = (long)declared * 1024 * 1024 * 1024;
        long? used = space?.UsedBytes;
        long? free = space?.FreeBytes;
        if (used is null && total is { } t && free is { } f) used = Math.Max(0, t - f);
        if (free is null && total is { } t2 && used is { } u) free = Math.Max(0, t2 - u);
        if (total is { } totalBytes && used is { } usedBytes)
        {
            double fraction = Math.Clamp((double)usedBytes / totalBytes, 0, 1);
            string usedText = text.FormatSize(usedBytes);
            string totalText = text.FormatSize(totalBytes);
            string freeText = text.FormatSize(free ?? Math.Max(0, totalBytes - usedBytes));
            string percent = Math.Floor(fraction * 100).ToString(CultureInfo.InvariantCulture);
            string sentence = text.TryGetText("ui.drives.capacity.tooltip", out _)
                ? text.Format("ui.drives.capacity.tooltip", usedText, totalText, percent, freeText)
                : $"{usedText} / {totalText} ({percent} %), {freeText}";
            string brief = window.TF("ui.drives.used.of.total", window.U("{0} of {1}", "{1} 중 {0}"), usedText, totalText);
            return (fraction, brief, sentence);
        }
        if (used is { } onlyUsed)
        {
            string line = text.Format(DriveStringKeys.Row.CapacityUsed, text.FormatSize(onlyUsed));
            return (null, line, line);
        }
        string label = free is { } onlyFree
            ? text.Format(DriveStringKeys.Row.CapacityFree, text.FormatSize(onlyFree))
            : space?.TotalBytes is { } onlyTotal
                ? text.Format(DriveStringKeys.Row.CapacityTotal, text.FormatSize(onlyTotal))
                : text[status.Capacity == CapacityState.Pending ? DriveStringKeys.Row.CapacityPending : DriveStringKeys.Row.CapacityUnknown];
        return (null, label, label);
    }

    /// <summary>
    /// The Options sentence of the details panel: the drive's indicators as one comma-separated list
    /// ("Network drive, connects automatically when Drivio starts, read-only"). Activity indicators are left out.
    /// </summary>
    public static string OptionsSentence(MainWindow window, DriveDefinition definition, DriveStatus status)
    {
        ILocalizer text = window.Localizer;
        bool english = text.Culture.TwoLetterISOLanguageName == "en";
        var parts = new List<string>();
        foreach (DriveIndicator indicator in DriveIndicators.Compute(definition, status))
        {
            if (indicator.Kind is DriveIndicatorKind.ReadActivity or DriveIndicatorKind.WriteActivity) continue;
            string part = text.TryGetText(indicator.LabelKey, out _)
                ? text.Format(indicator.LabelKey, indicator.Arguments.Cast<object?>().ToArray())
                : indicator.Kind.ToString();
            if (english && parts.Count > 0 && part.Length > 1 && char.IsUpper(part[0]) && char.IsLower(part[1]))
                part = char.ToLowerInvariant(part[0]) + part[1..];
            parts.Add(part);
        }
        return parts.Count == 0
            ? window.T("ui.drives.detail.no.options", window.U("No special options", "특별한 옵션 없음"))
            : text.JoinList(parts);
    }

    /// <summary>Search over name, storage type, mount point, account and remote location (docs/UI.md "Drives").</summary>
    public static bool MatchesSearch(MainWindow window, DriveSnapshot drive, string search)
    {
        if (search.Length == 0) return true;
        return Contains(drive.Definition.Name) || Contains(ProviderName(drive.Definition.StorageKey))
            || Contains(MountPoint(window, drive)) || Contains(Account(drive.Definition, drive.Status))
            || Contains(RemoteLocation(drive.Definition, drive.Status));

        bool Contains(string value) => value.Contains(search, StringComparison.CurrentCultureIgnoreCase);
    }

    /// <summary>Sort keys of the table columns (Drive = mount point, Storage = storage type, Status = state).</summary>
    public static IEnumerable<DriveSnapshot> Sort(MainWindow window, IReadOnlyList<DriveSnapshot> drives, DriveSortColumn column, bool descending)
    {
        if (column == DriveSortColumn.Manual) return drives;
        StringComparer comparer = StringComparer.Create(window.Localizer.Culture, CompareOptions.IgnoreCase);
        IOrderedEnumerable<DriveSnapshot> ordered = column switch
        {
            DriveSortColumn.Drive => Order(drive => MountPoint(window, drive)),
            DriveSortColumn.Storage => Order(drive => ProviderName(drive.Definition.StorageKey)),
            DriveSortColumn.Status => descending
                ? drives.OrderByDescending(drive => StateRank(drive.Status.State))
                : drives.OrderBy(drive => StateRank(drive.Status.State)),
            _ => Order(drive => drive.Definition.Name),
        };
        return ordered.ThenBy(drive => drive.Definition.Name, comparer);

        IOrderedEnumerable<DriveSnapshot> Order(Func<DriveSnapshot, string> key) =>
            descending ? drives.OrderByDescending(key, comparer) : drives.OrderBy(key, comparer);
    }

    private static int StateRank(DriveState state) => state switch
    {
        DriveState.Error => 0,
        DriveState.SignInRequired => 1,
        DriveState.Connected => 2,
        DriveState.Disconnected => 4,
        _ => 3,
    };
}

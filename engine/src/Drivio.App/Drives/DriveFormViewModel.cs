using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Localization;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>
/// The add / edit drive page (DRV-002, DRV-003, DRV-012, UIS-030 .. UIS-035), rendered entirely from the storage
/// catalogue as a wizard (docs/UI.md, "Add and edit drive"; the steps are in DriveFormViewModel.Steps.cs): in add
/// mode the storage list, then the storage-specific fields of the chosen kind, the mount questions (name, letter or
/// folder, how the drive is shown and used) and the optional options; edit mode shows the last three as tabs,
/// titled with the drive's name, with every input locked while the drive is connected.
/// </summary>
internal sealed partial class DriveFormViewModel : FlyoutPageBase, IFormFieldHost, System.ComponentModel.INotifyDataErrorInfo
{
    /// <summary>How often the letter list is read again while the form is open (foreign letters may come and go).</summary>
    public static readonly TimeSpan LetterRefreshInterval = TimeSpan.FromMinutes(1);

    private readonly DriveScreenServices _services;
    private readonly DriveCommandRunner _runner;
    private readonly ILogger _logger;
    private readonly HashSet<string> _storedSecretKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extraSettings = new(StringComparer.Ordinal);
    private ICapabilityProfile _profile;
    private AppSettings? _appSettings;
    private DriveDefinition _base;
    private IReadOnlyList<FormFieldViewModel> _fields = [];
    private CancellationTokenSource? _operation;
    private CancellationTokenSource _lifetime = new();
    private ITimer? _letterTimer;
    private ITimer? _signInTimer;
    private SynchronizationContext? _ui;
    private Guid? _signInInteraction;
    private DateTimeOffset? _signInStartedUtc;
    private DateTimeOffset? _signInExpiresUtc;
    private BrowserSignInRequest? _browserSignInRequest;
    private string? _unreadableKeyFile;
    private bool _recomputing;
    private bool _recomputeAgain;
    private bool _loading;
    private bool _userChanged;
    private bool _added;
    private bool _closeWithoutAsking;

    private DriveFormViewModel(FlyoutKind kind, string titleKey, DriveScreenServices services, DriveCommandRunner runner, DriveDefinition definition)
        : base(kind, titleKey)
    {
        _services = services;
        _runner = runner;
        _logger = services.LoggerFactory.CreateLogger<DriveFormViewModel>();
        _profile = new CapabilityProfile(services.Session.Status.Facts);
        _base = definition;
        DriveId = definition.Id;
        Advanced = new AdvancedOptionsViewModel(services.Localizer, OnCommonEdited);
        Letters = DriveLetterOption.FromDefinitions(OtherDefinitions(), IsNew ? null : DriveId, services.Localizer);
        InitializeSteps();
    }

    // ------------------------------------------------------------------ creation

    /// <summary>Creates the add form.</summary>
    /// <param name="storageKey">The storage kind to preselect; <see langword="null"/> for the first tile.</param>
    /// <param name="services">The drive screens' services.</param>
    /// <param name="runner">The drive commands.</param>
    /// <returns>The form, not opened yet.</returns>
    public static DriveFormViewModel ForAdd(string? storageKey, DriveScreenServices services, DriveCommandRunner runner)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(runner);

        // A placeholder definition until a tile is chosen; its id is the draft's id for the whole life of the form.
        var placeholder = new DriveDefinition { Id = Guid.NewGuid(), Name = string.Empty, StorageKey = string.Empty, CreatedUtc = services.Time.GetUtcNow() };
        var form = new DriveFormViewModel(FlyoutKind.AddDrive, UiStringKeys.DriveForm.AddTitle, services, runner, placeholder);
        form.Gallery = new GalleryViewModel(form._profile, services.Localizer, form.OnTileSelected);
        form.Gallery.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GalleryViewModel.ListSelection))
            {
                form.NextStepCommand.NotifyCanExecuteChanged();
            }
        };
        string? requestedStorage = storageKey ?? services.LastSelectedStorageKey;
        bool selected = requestedStorage is not null && form.Gallery.SelectStorage(requestedStorage);
        bool requested = selected && storageKey is not null;
        if (!selected)
        {
            if (storageKey is not null && StorageCatalog.Find(storageKey) is { IsImplementable: true } named && form._profile.CanUseStorage(named.Key).IsAvailable)
            {
                // A kind the gallery does not offer (a regional variant, a dormant preset) can still be asked for by key.
                form.ApplyDescriptor(named);
                requested = true;
            }
            else
            {
                form.Gallery.SelectDefault();
            }
        }

        if (requested && form.HasDescriptor)
        {
            // A storage asked for by name (--add <storage-key>, the tray, a notice) opens at its connection fields;
            // the Storage step is finished and stays one Back away. The remembered last storage only preselects
            // the list: that form starts at the Storage step.
            form.ShowStep(DriveFormStep.Connection, moveFocus: false);
        }

        form._loading = true;
        try
        {
            form.SelectDefaultLetter();
        }
        finally
        {
            form._loading = false;
        }

        form.Recompute();
        return form;
    }

    /// <summary>Creates the edit form of a stored drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="services">The drive screens' services.</param>
    /// <param name="runner">The drive commands.</param>
    /// <returns>The form, not opened yet.</returns>
    /// <exception cref="ArgumentException">No drive has the id.</exception>
    public static DriveFormViewModel ForEdit(Guid driveId, DriveScreenServices services, DriveCommandRunner runner)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(runner);
        DriveSnapshot drive = services.Session.Drives.FirstOrDefault(candidate => candidate.Definition.Id == driveId)
            ?? throw new ArgumentException($"No drive has the id {driveId}.", nameof(driveId));
        var form = new DriveFormViewModel(FlyoutKind.EditDrive, DriveStringKeys.Commands.Edit, services, runner, drive.Definition)
        {
            Drive = drive,
        };
        ProviderDescriptor? descriptor = drive.Definition.FindDescriptor();

        // The breadcrumb names the drive being edited ("Drives > Edit Team share", docs/UI.md, as the cross-platform
        // shell); the storage is named on the Connection tab.
        string name = string.IsNullOrWhiteSpace(drive.Definition.Name) ? descriptor?.DisplayName ?? drive.Definition.StorageKey : drive.Definition.Name;
        form.TitleText = services.Localizer.Format(UiStringKeys.DriveForm.EditTitle, name);
        form.LoadDefinition(drive.Definition, descriptor);
        return form;
    }

    // ------------------------------------------------------------------ state

    /// <summary>True for the add form.</summary>
    public bool IsNew => Kind == FlyoutKind.AddDrive;

    /// <summary>True for the edit form.</summary>
    public bool IsEdit => !IsNew;

    /// <summary>The drive's id: the stored drive's, or the draft's (the owner of what a sign-in stores before the drive exists).</summary>
    public Guid DriveId { get; }

    /// <summary>The stored drive with its live state (edit form); <see langword="null"/> for a new drive.</summary>
    [ObservableProperty]
    public partial DriveSnapshot? Drive { get; private set; }

    /// <summary>The storage gallery (add form); <see langword="null"/> in the edit form.</summary>
    public GalleryViewModel? Gallery { get; private set; }

    /// <summary>The chosen storage kind.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDescriptor), nameof(StorageNoteKey), nameof(CanUseVpnGateway),
        nameof(CanUseCloudflareAccess), nameof(CanUseTailscale), nameof(ShowTailscaleSuggestion))]
    public partial ProviderDescriptor? Descriptor { get; private set; }

    /// <summary>True once a storage kind is chosen.</summary>
    public bool HasDescriptor => Descriptor is not null;

    /// <summary>The rows of the storage-specific fields (basic part).</summary>
    public ObservableCollection<FormRowViewModel> Rows { get; } = [];

    /// <summary>The rows of the storage-specific fields that belong to the advanced block.</summary>
    public ObservableCollection<FormRowViewModel> AdvancedRows { get; } = [];

    /// <summary>The storage-specific fields in form order.</summary>
    public IReadOnlyList<FormFieldViewModel> Fields => _fields;

    /// <summary>The advanced options.</summary>
    public AdvancedOptionsViewModel Advanced { get; }

    /// <summary>True when the advanced block may be shown; an administrator policy can hide it.</summary>
    public bool ShowAdvancedOptions => _profile.Facts.Policy?.ShowAdvancedOptions ?? true;

    /// <summary>True when the proxy controls may be shown; an administrator policy can hide the app-wide and per-drive proxy controls.</summary>
    public bool ShowProxySettings => _profile.Facts.Policy?.ShowProxySettings ?? true;

    /// <summary>
    /// True once the Options step (the former advanced block) has been opened: false in the add form until the user
    /// visits Options, true in the edit form (where Options is a tab).
    /// </summary>
    [ObservableProperty]
    public partial bool IsAdvancedExpanded { get; private set; }

    // ---- the "Drive" block

    /// <summary>Mount on a drive letter (true) or into a folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseFolder))]
    public partial bool UseLetter { get; set; } = true;

    /// <summary>Mount into a folder: the second choice of the Where question (the opposite of <see cref="UseLetter"/>).</summary>
    public bool UseFolder
    {
        get => !UseLetter;
        set => UseLetter = !value;
    }

    /// <summary>The letter list: automatic, then Z down to D with the occupant of each.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DriveLetterOption> Letters { get; private set; } = [];

    /// <summary>The chosen letter entry.</summary>
    [ObservableProperty]
    public partial DriveLetterOption? SelectedLetter { get; set; }

    /// <summary>The folder to mount into.</summary>
    [ObservableProperty]
    public partial string FolderPath { get; set; } = string.Empty;

    /// <summary>The drive name (the volume label).</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>Connect automatically at program start (or at boot, for a public local disk).</summary>
    [ObservableProperty]
    public partial bool ConnectAtStart { get; set; } = true;

    /// <summary>Use a proxy.</summary>
    [ObservableProperty]
    public partial bool UseProxy { get; set; }

    /// <summary>Sign in on every connection.</summary>
    [ObservableProperty]
    public partial bool SignInEachTime { get; set; }

    /// <summary>Read-only.</summary>
    [ObservableProperty]
    public partial bool ReadOnly { get; set; }

    /// <summary>Appear as a local disk.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNetworkDrive))]
    public partial bool LocalDisk { get; set; }

    /// <summary>Appear as a network drive: the first choice of the Show it as question (the opposite of <see cref="LocalDisk"/>).</summary>
    public bool IsNetworkDrive
    {
        get => !LocalDisk;
        set => LocalDisk = !value;
    }

    /// <summary>Public (true) or private scope.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPrivate), nameof(ShowsLanShare), nameof(CanUseCloudflareAccess),
        nameof(CanUseTailscale), nameof(ShowTailscaleSuggestion))]
    public partial bool IsPublic { get; set; }

    /// <summary>Private scope.</summary>
    public bool IsPrivate
    {
        get => !IsPublic;
        set => IsPublic = !value;
    }

    /// <summary>File lock.</summary>
    [ObservableProperty]
    public partial bool FileLock { get; set; }

    /// <summary>The caption key of the connect switch: "at program start", or "at boot" for a public drive.</summary>
    [ObservableProperty]
    public partial string ConnectCaptionKey { get; private set; } = DriveStringKeys.Options.ConnectAtStart;

    /// <summary>True when "mount into a folder" can be chosen on this machine.</summary>
    [ObservableProperty]
    public partial bool CanChooseFolder { get; private set; } = true;

    /// <summary>Why a folder mount is not possible.</summary>
    [ObservableProperty]
    public partial string? FolderReason { get; private set; }

    /// <summary>True when "local disk" can be changed.</summary>
    [ObservableProperty]
    public partial bool CanLocalDisk { get; private set; } = true;

    /// <summary>Why a local disk is not possible.</summary>
    [ObservableProperty]
    public partial string? LocalDiskReason { get; private set; }

    /// <summary>True when the scope radios can be changed. The selected mount combination is checked separately.</summary>
    [ObservableProperty]
    public partial bool CanChooseScope { get; private set; }

    /// <summary>True when "public" can be chosen.</summary>
    [ObservableProperty]
    public partial bool CanPublic { get; private set; } = true;

    /// <summary>Why a public drive is not possible.</summary>
    [ObservableProperty]
    public partial string? PublicReason { get; private set; }

    /// <summary>Whether the product creates a Windows network share for a public local disk.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsLanShare))]
    public partial bool ShareOnLan { get; set; }

    /// <summary>
    /// True when the network share choice is shown: under "Everyone who uses this computer" only (or while a share
    /// is still set, so that it can be turned off).
    /// </summary>
    public bool ShowsLanShare => IsPublic || ShareOnLan;

    /// <summary>The Windows network share name.</summary>
    [ObservableProperty]
    public partial string LanShareName { get; set; } = string.Empty;

    /// <summary>Whether this machine can create the share, or an existing share can be removed.</summary>
    [ObservableProperty]
    public partial bool CanShareOnLan { get; private set; }

    /// <summary>Why the network-share control is unavailable.</summary>
    [ObservableProperty]
    public partial string? LanShareReason { get; private set; }

    /// <summary>True when "read-only" can be changed (false when the storage cannot be written to: then it is ticked and fixed).</summary>
    [ObservableProperty]
    public partial bool CanReadOnly { get; private set; } = true;

    /// <summary>Why read-only is fixed.</summary>
    [ObservableProperty]
    public partial string? ReadOnlyReason { get; private set; }

    /// <summary>True when "file lock" can be changed.</summary>
    [ObservableProperty]
    public partial bool CanFileLock { get; private set; } = true;

    /// <summary>Why file lock is not possible.</summary>
    [ObservableProperty]
    public partial string? FileLockReason { get; private set; }

    /// <summary>The validation message of the name box.</summary>
    [ObservableProperty]
    public partial string? NameError { get; private set; }

    /// <summary>The validation message of the letter list.</summary>
    [ObservableProperty]
    public partial string? LetterError { get; private set; }

    /// <summary>The validation message of the folder box.</summary>
    [ObservableProperty]
    public partial string? FolderError { get; private set; }

    /// <summary>Warnings about the common options (a letter another drive also names, a public network drive).</summary>
    [ObservableProperty]
    public partial string? CommonWarning { get; private set; }

    /// <summary>Warns that the selected Microsoft shared-items listing may be incomplete.</summary>
    [ObservableProperty]
    public partial string? SharedItemsWarning { get; private set; }

    // ---- sign-in, preview, status

    /// <summary>The note under the gallery for kinds that sign in with the browser; <see langword="null"/> for none.</summary>
    public string? StorageNoteKey => Descriptor?.UsesBrowserSignIn == true ? ProviderStringKeys.Notes.BrowserSignIn : null;

    /// <summary>True when the chosen kind signs in with the browser.</summary>
    public bool UsesBrowserSignIn => Descriptor?.UsesBrowserSignIn == true;

    /// <summary>The account the drive is signed in with, for the sign-in row; <see langword="null"/> when unknown.</summary>
    [ObservableProperty]
    public partial string? SignedInAccount { get; private set; }

    /// <summary>The string key of "Signed in as {0}".</summary>
    public string SignedInKey => UiStringKeys.DriveForm.SigninAccount;

    /// <summary>True when the kind needs an application registration that is not entered in the settings yet.</summary>
    [ObservableProperty]
    public partial bool IsApplicationMissing { get; private set; }

    /// <summary>True while the browser sign-in waits for the user (UIS-034).</summary>
    [ObservableProperty]
    public partial bool IsSigningIn { get; private set; }

    /// <summary>The text of the sign-in wait.</summary>
    [ObservableProperty]
    public partial string? SignInText { get; private set; }

    /// <summary>The time left for the sign-in.</summary>
    [ObservableProperty]
    public partial string? SignInTimeLeft { get; private set; }

    /// <summary>The fraction of the browser sign-in window still available.</summary>
    [ObservableProperty]
    public partial double SignInTimeLeftFraction { get; private set; }

    /// <summary>The address preview line (UIS-033); <see langword="null"/> when there is none.</summary>
    [ObservableProperty]
    public partial string? AddressPreview { get; private set; }

    /// <summary>The preview as an address a browser can open; <see langword="null"/> when it is not an http address.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenAddressCommand))]
    public partial Uri? AddressUri { get; private set; }

    /// <summary>True while an operation of the form runs (saving, connecting, signing in, loading).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditInputs))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(OkCommand), nameof(ApplyCommand), nameof(ToggleConnectionCommand), nameof(CancelCommand), nameof(SignInCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>True while the drive is connected (or busy): every input is locked (DRV-012).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditInputs))]
    [NotifyCanExecuteChangedFor(nameof(OkCommand), nameof(ApplyCommand), nameof(ToggleConnectionCommand))]
    public partial bool IsLocked { get; private set; }

    /// <summary>True when the inputs can be changed.</summary>
    public bool CanEditInputs => !IsLocked && !IsBusy;

    /// <summary>A failure of the last operation, as text; <see langword="null"/> when there is none.</summary>
    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    /// <summary>"Fill in the marked fields" while the form has errors; <see langword="null"/> otherwise.</summary>
    [ObservableProperty]
    public partial string? ValidationSummary { get; private set; }

    /// <summary>True when every value is acceptable.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(OkCommand), nameof(ApplyCommand), nameof(ToggleConnectionCommand))]
    public partial bool IsValid { get; private set; }

    /// <summary>True when the edit form differs from the stored drive, or the user changed anything in the add form.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial bool IsDirty { get; private set; }

    /// <summary>The caption of the connect / disconnect toggle of the edit form.</summary>
    [ObservableProperty]
    public partial string ToggleConnectionText { get; private set; } = string.Empty;

    /// <summary>True while the edited drive is mounted (the toggle disconnects, the properties button works).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PropertiesCommand))]
    public partial bool IsMounted { get; private set; }

    /// <summary>The texts.</summary>
    public ILocalizer Localizer => _services.Localizer;

    /// <summary>True when the primary button can be pressed: the add form's Connect, the edit form's OK.</summary>
    public bool CanSubmit => IsNew ? CanConnect() : CanOk();

    // ------------------------------------------------------------------ life cycle

    /// <inheritdoc />
    protected override void Opened()
    {
        _ui = SynchronizationContext.Current;
        if (_lifetime.IsCancellationRequested)
        {
            _lifetime.Dispose();
            _lifetime = new CancellationTokenSource();
        }

        _services.Session.DriveChanged += OnDriveChanged;
        _services.Session.InteractionChanged += OnInteractionChanged;
        _services.Session.StatusChanged += OnStatusChanged;
        LocalizationSource.Current.Changed += OnLanguageChanged;
        _letterTimer ??= _services.Time.CreateTimer(_ => Post(() => _ = RefreshLettersAsync()), null, LetterRefreshInterval, LetterRefreshInterval);
        _ = InitializeAsync();
    }

    /// <inheritdoc />
    protected override void Closed()
    {
        _services.Session.DriveChanged -= OnDriveChanged;
        _services.Session.InteractionChanged -= OnInteractionChanged;
        _services.Session.StatusChanged -= OnStatusChanged;
        LocalizationSource.Current.Changed -= OnLanguageChanged;
        _letterTimer?.Dispose();
        _letterTimer = null;
        ClearSignInWait();
        _operation?.Cancel();
        _lifetime.Cancel();
        if (IsNew && !_added && _services.Session.Engine is { } engine)
        {
            _ = DiscardDraftAsync(engine);
        }
    }

    /// <inheritdoc />
    public override async ValueTask<bool> CanCloseAsync(CancellationToken cancellationToken)
    {
        if (_closeWithoutAsking || !IsDirty || IsLocked)
        {
            _operation?.Cancel();
            return true;
        }

        bool discard = await _services.Dialogs.ConfirmAsync(
            Localizer[UiStringKeys.DriveForm.DiscardConfirmTitle],
            Localizer[UiStringKeys.DriveForm.DiscardConfirmText],
            Localizer[UiStringKeys.DriveForm.DiscardConfirmAction],
            Localizer[UiStringKeys.Common.Cancel]).ConfigureAwait(true);
        if (discard)
        {
            _operation?.Cancel();
        }

        return discard;
    }

    private async Task InitializeAsync()
    {
        await RefreshLettersAsync().ConfigureAwait(true);
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            _appSettings = await engine.Settings.GetAsync(_lifetime.Token).ConfigureAwait(true);
            if (IsNew && Descriptor is not null && !_userChanged)
            {
                // New drives start with the application's proxy once one is configured, and with its conflict rule.
                ApplyNewDriveDefaults(Descriptor);
            }

            ApplyCapabilities();
            if (IsEdit)
            {
                IReadOnlyList<string> stored = await engine.Drives.GetStoredSecretKeysAsync(DriveId, _lifetime.Token).ConfigureAwait(true);
                _storedSecretKeys.Clear();
                _storedSecretKeys.UnionWith(stored);
                HasVpnGatewayPassword = _storedSecretKeys.Contains(Drivio.Core.Security.DriveSecretKeys.ProxyPassword);
                OnPropertyChanged(nameof(HasWireGuardProfile));
                OnPropertyChanged(nameof(WireGuardProfileStatus));
                foreach (SecretFieldViewModel secret in _fields.OfType<SecretFieldViewModel>())
                {
                    secret.HasStoredValue = _storedSecretKeys.Contains(secret.Key);
                }
            }

            await RefreshAuthorizationAsync().ConfigureAwait(true);
            Recompute();
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // The form closed while it was loading.
        }
    }

    // ------------------------------------------------------------------ the storage kind

    private void OnTileSelected(StorageTileViewModel? tile)
    {
        if (tile is null)
        {
            return;
        }

        _services.LastSelectedStorageKey = tile.Key;
        ApplyDescriptor(tile.Descriptor);
    }

    /// <summary>Resets the form to a storage kind's presets: its fields with their defaults, the drive name proposed from the tile (DRV-002, DRV-006).</summary>
    private void ApplyDescriptor(ProviderDescriptor descriptor)
    {
        _loading = true;
        try
        {
            ErrorText = null;
            IReadOnlyList<string> names = [.. OtherDefinitions().Select(drive => drive.Name)];
            string name = DriveNaming.GetUniqueName(descriptor.DriveName, names);
            _base = DriveDefinition.CreateNew(descriptor, name, _services.Time.GetUtcNow(), DriveId, _appSettings);
            Descriptor = descriptor;
            _extraSettings.Clear();
            BuildFields(descriptor);
            LoadCommon(_base, keepMount: true);
            Name = name;
            _nameEdited = false;
            foreach (FormFieldViewModel field in _fields)
            {
                field.Load(InitialValue(field, _base), edited: false);
            }

            SignedInAccount = null;
            OnPropertyChanged(nameof(UsesBrowserSignIn));
        }
        finally
        {
            _loading = false;
        }

        ApplyCapabilities();
        Recompute();
        if (Step != DriveFormStep.Storage)
        {
            // Choosing in the storage list keeps the focus in the list; elsewhere the first field takes it.
            FocusFirstFieldRequested?.Invoke(this, EventArgs.Empty);
        }

        _ = RefreshAuthorizationAsync();
    }

    /// <summary>Raised when the form wants the focus on its first input (a storage was chosen while the fields are shown).</summary>
    public event EventHandler? FocusFirstFieldRequested;

    private bool _nameEdited;

    private void ApplyNewDriveDefaults(ProviderDescriptor descriptor)
    {
        DriveDefinition fresh = DriveDefinition.CreateNew(descriptor, Name, _services.Time.GetUtcNow(), DriveId, _appSettings);
        _base = _base with { Network = fresh.Network, Advanced = fresh.Advanced };
        _loading = true;
        try
        {
            UseWireGuard = false;
            UseProxy = fresh.Network.ProxyMode != DriveProxyMode.None;
            LoadVpnGateway(fresh);
            LoadAuthenticatedTunnel(fresh);
            Advanced.Load(fresh.Advanced);
        }
        finally
        {
            _loading = false;
        }
    }

    private static string? InitialValue(FormFieldViewModel field, DriveDefinition definition)
    {
        if (field.Field.IsSecret || !field.Field.IsPersisted)
        {
            return null;
        }

        string? stored = definition.Settings.TryGetValue(field.Key, out string? value) ? value : null;
        if (string.IsNullOrEmpty(stored) && field.Field.SuggestedSuffix is { } suffix && field.Field.DefaultValue is null)
        {
            // The vendor's domain suffix is pre-filled after the caret (".synology.me").
            return suffix;
        }

        return stored;
    }

    private void BuildFields(ProviderDescriptor descriptor)
    {
        Rows.Clear();
        AdvancedRows.Clear();
        _fields = [.. descriptor.Fields.Select(field => FormFieldFactory.Create(field, this))];
        IReadOnlyList<string>? addresses = _profile.Facts.Policy?.ForStorage(descriptor.Key)?.PredefinedAddresses;
        foreach (TextFieldViewModel text in _fields.OfType<TextFieldViewModel>()
            .Where(field => field.Key is FieldKeys.Host or FieldKeys.Endpoint))
        {
            text.SetPredefinedAddresses(addresses);
        }
        // The alternate addresses come after the primary address and the account and options of the connection, just
        // before the address preview (docs/UI.md, Connection; the same order as the cross-platform shell): the optional
        // second address is never asked for before the first one.
        IReadOnlyList<FormRowViewModel> rows = FormFieldFactory.GroupRows([.. _fields.Where(field => !IsAdvancedField(field.Field))]);
        foreach (FormRowViewModel row in rows.Where(row => row.Lead is not AddressListFieldViewModel).Concat(rows.Where(row => row.Lead is AddressListFieldViewModel)))
        {
            Rows.Add(row);
        }

        foreach (FormRowViewModel row in FormFieldFactory.GroupRows([.. _fields.Where(field => IsAdvancedField(field.Field))]))
        {
            AdvancedRows.Add(row);
        }

        OnPropertyChanged(nameof(Fields));
    }

    private static bool IsAdvancedField(ProviderField field) => field.IsAdvanced || field.Group == ProviderFieldGroup.Advanced;

    private void LoadDefinition(DriveDefinition definition, ProviderDescriptor? descriptor)
    {
        _loading = true;
        try
        {
            Descriptor = descriptor;
            if (descriptor is not null)
            {
                BuildFields(descriptor);
            }

            LoadCommon(definition, keepMount: false);
            Name = definition.Name;
            _nameEdited = true;
            SignedInAccount = definition.AccountDisplay;
            foreach (FormFieldViewModel field in _fields)
            {
                if (field is RemoteChoiceFieldViewModel remote)
                {
                    remote.LoadStored(definition.GetSetting(field.Key), definition.GetSetting(field.Field.DisplayValueKey));
                }
                else
                {
                    // A stored value that equals the field's (conditional) default keeps following the default, so
                    // that the stored port of a drive still moves with its secure switch.
                    string? value = InitialValue(field, definition);
                    string? defaultValue = field.Field.GetDefault(definition.Settings);
                    field.Load(value, edited: !string.IsNullOrEmpty(value) && !string.Equals(value, defaultValue, StringComparison.Ordinal));
                }
            }
        }
        finally
        {
            _loading = false;
        }

        UpdateDriveState();
        ApplyCapabilities();
        Recompute();
    }

    private void LoadCommon(DriveDefinition definition, bool keepMount)
    {
        if (!keepMount)
        {
            UseLetter = definition.Mount.Target == MountTargetKind.DriveLetter;
            FolderPath = definition.Mount.FolderPath ?? string.Empty;
            SelectLetter(definition.Mount.Letter);
            LocalDisk = definition.Mount.Appearance == MountAppearance.LocalDisk;
            IsPublic = definition.Mount.Scope == MountScope.Public;
            ShareOnLan = definition.Mount.LanShare is not null;
            LanShareName = definition.Mount.LanShare?.ShareName ?? string.Empty;
        }

        ConnectAtStart = definition.Behavior.ConnectAtStart || definition.Behavior.ConnectAtBoot;
        SignInEachTime = definition.Behavior.SignInOnEachConnection;
        ReadOnly = definition.Behavior.ReadOnly;
        FileLock = definition.Behavior.FileLock;
        UseWireGuard = definition.Network.ProxyMode == DriveProxyMode.WireGuard;
        UseProxy = definition.Network.ProxyMode is DriveProxyMode.Application or DriveProxyMode.Custom;
        LoadVpnGateway(definition);
        LoadAuthenticatedTunnel(definition);
        Advanced.Load(definition.Advanced);
    }

    // ------------------------------------------------------------------ capabilities

    private void ApplyCapabilities()
    {
        ProviderDescriptor? descriptor = Descriptor;
        string? key = descriptor?.Key;
        StorageKindPolicy? kindPolicy = _profile.Facts.Policy?.ForStorage(key);
        string policyReason = Localizer[CapabilityStringKeys.Reasons.DisabledByPolicy];

        CapabilityAnswer folder = _profile.Query(AppFeature.FolderMount);
        CanChooseFolder = folder.IsAvailable || !UseLetter;
        FolderReason = ReasonText(folder);

        // Local-disk appearance: an administrator policy may force it (locking the control at the forced value);
        // the restrict direction (force network drive) also makes Query return DisabledByPolicy.
        CapabilityAnswer local = _profile.Query(AppFeature.LocalDisk, new CapabilityQuery(key));
        if (kindPolicy?.ForceAppearance is { } appearance)
        {
            LocalDisk = appearance == MountAppearance.LocalDisk;
            CanLocalDisk = false;
            LocalDiskReason = policyReason;
        }
        else
        {
            CanLocalDisk = local.IsAvailable || LocalDisk;
            LocalDiskReason = ReasonText(local);
        }

        CapabilityAnswer publicScope = _profile.Query(AppFeature.PublicScope, new CapabilityQuery(key));
        CapabilityAnswer mountPublic = _profile.QueryMount(new MountKind(
            UseLetter ? MountTargetKind.DriveLetter : MountTargetKind.Folder,
            LocalDisk ? MountAppearance.LocalDisk : MountAppearance.NetworkDrive,
            MountScope.Public));
        if (kindPolicy?.ForceScope is { } scope)
        {
            IsPublic = scope == MountScope.Public;
            CanPublic = scope == MountScope.Public;
            CanChooseScope = false;
            PublicReason = policyReason;
        }
        else
        {
            CanPublic = publicScope.IsAvailable && mountPublic.IsAvailable || IsPublic;
            PublicReason = ReasonText(publicScope.IsAvailable ? mountPublic : publicScope);
            CanChooseScope = true;
        }
        UpdatePublicServiceAction(publicScope, mountPublic, kindPolicy?.ForceScope != MountScope.Private
            && key is not null && _profile.CanUseStorage(key).IsAvailable);

        CapabilityAnswer lanShare = _profile.Query(AppFeature.LanShare, new CapabilityQuery(key));
        CanShareOnLan = LocalDisk && IsPublic && lanShare.IsAvailable || ShareOnLan;
        LanShareReason = !LocalDisk || !IsPublic
            ? Localizer[DriveStringKeys.Validation.LanShareRequiresPublicLocalDisk]
            : ReasonText(lanShare);

        if (key is not null)
        {
            CapabilityAnswer write = _profile.CanWriteStorage(key);
            bool technicalForced = !write.IsAvailable && write.Reason == CapabilityReason.StorageReadOnly;
            if (technicalForced)
            {
                // The storage itself cannot be written to: read-only is fixed, whatever the policy says.
                ReadOnly = true;
                CanReadOnly = false;
                ReadOnlyReason = Localizer[DriveStringKeys.Options.ReadOnlyForced];
            }
            else if (kindPolicy?.ForceReadOnly is { } readOnly)
            {
                ReadOnly = readOnly;
                CanReadOnly = false;
                ReadOnlyReason = policyReason;
            }
            else
            {
                CanReadOnly = true;
                ReadOnlyReason = null;
            }

            CapabilityAnswer fileLock = _profile.Can(AppFeature.FileLock, key);
            if (kindPolicy?.ForceFileLock is { } forcedLock)
            {
                FileLock = forcedLock;
                CanFileLock = false;
                FileLockReason = policyReason;
            }
            else
            {
                CanFileLock = fileLock.IsAvailable || FileLock;
                FileLockReason = ReasonText(fileLock);
            }

            Advanced.ApplyCapabilities(_profile, key, _appSettings);
        }

        ConnectCaptionKey = DriveFormRules.IsConnectAtBootOffered(new DriveMountOptions
        {
            Appearance = LocalDisk ? MountAppearance.LocalDisk : MountAppearance.NetworkDrive,
            Scope = IsPublic ? MountScope.Public : MountScope.Private,
        })
            ? DriveStringKeys.Options.ConnectAtBoot
            : DriveStringKeys.Options.ConnectAtStart;
    }

    private string? ReasonText(CapabilityAnswer answer) => answer.IsAvailable
        ? null
        : answer.Argument is { } argument ? Localizer.Format(answer.ReasonKey!, argument) : Localizer[answer.ReasonKey!];

    // ------------------------------------------------------------------ values and validation

    /// <inheritdoc />
    void IFormFieldHost.OnFieldEdited(FormFieldViewModel field)
    {
        if (_loading)
        {
            return;
        }

        MarkChanged();
        foreach (RemoteChoiceFieldViewModel dependent in _fields.OfType<RemoteChoiceFieldViewModel>())
        {
            if (dependent.Field.DependsOn.Contains(field.Key))
            {
                dependent.Discard();
            }
        }

        if (field is RemoteChoiceFieldViewModel remote)
        {
            UpdateRemoteChoiceSettings(remote);
        }

        if (field.Key == FieldKeys.Location && Descriptor?.GetSubKind(field.Value) is { DriveName: { } subKindName } && !_nameEdited)
        {
            // A part of the account may come with its own default drive name.
            _loading = true;
            Name = DriveNaming.GetUniqueName(subKindName, OtherDefinitions().Select(drive => drive.Name));
            _loading = false;
        }

        Recompute();
    }

    /// <summary>The values of the storage-specific fields as the form shows them (secrets excluded).</summary>
    /// <returns>The values by field key.</returns>
    public Dictionary<string, string> GetValues()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (FormFieldViewModel field in _fields)
        {
            if (!field.Field.IsSecret && field.Field.IsPersisted)
            {
                values[field.Key] = field.Value;
            }
        }

        return values;
    }

    /// <summary>
    /// Puts values into the storage-specific fields as if the user had typed them (secrets included): a key that is
    /// absent leaves its field empty. Used by the AT-FORM tests to judge the primary button.
    /// </summary>
    /// <param name="values">The values by field key.</param>
    internal void SetValues(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _loading = true;
        try
        {
            foreach (FormFieldViewModel field in _fields)
            {
                values.TryGetValue(field.Key, out string? value);
                field.Load(value ?? string.Empty, edited: true);
            }
        }
        finally
        {
            _loading = false;
        }

        MarkChanged();
        Recompute();
    }

    /// <summary>Recomputes defaults, visibility, enabled state, requirement, validation and the address preview.</summary>
    public void Recompute()
    {
        if (_recomputing)
        {
            _recomputeAgain = true;
            return;
        }

        _recomputing = true;
        try
        {
            do
            {
                _recomputeAgain = false;
                RecomputeOnce();
            }
            while (_recomputeAgain);
        }
        finally
        {
            _recomputing = false;
        }
    }

    private void RecomputeOnce()
    {
        ProviderDescriptor? descriptor = Descriptor;
        bool fieldErrors = false;
        if (descriptor is not null)
        {
            // Fields the user has not touched follow their (conditional) defaults; edited ones keep what was typed.
            var edited = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (FormFieldViewModel field in _fields)
            {
                if (field.IsEdited && !field.Field.IsSecret && !string.IsNullOrWhiteSpace(field.Value))
                {
                    edited[field.Key] = field.Value;
                }
            }

            Dictionary<string, string> defaulted = ProviderForm.ApplyDefaults(descriptor.Fields, edited);
            _loading = true;
            try
            {
                foreach (FormFieldViewModel field in _fields)
                {
                    if (!field.IsEdited && !field.Field.IsSecret && field is not RemoteChoiceFieldViewModel
                        && defaulted.TryGetValue(field.Key, out string? value) && value != field.Value)
                    {
                        field.Load(value, edited: false);
                    }
                }
            }
            finally
            {
                _loading = false;
            }

            Dictionary<string, string> values = GetValues();
            IReadOnlyList<ProviderFieldState> states = ProviderForm.GetStates(descriptor.Fields, values);
            for (int index = 0; index < _fields.Count; index++)
            {
                _fields[index].ApplyState(states[index], !CanEditInputs);
            }

            foreach (FormFieldViewModel field in _fields)
            {
                if (field.Field.IsSecret && !string.IsNullOrEmpty(field.Value))
                {
                    values[field.Key] = field.Value;
                }
            }

            ProviderValidationResult validation = ProviderForm.Validate(descriptor.Fields, values, _storedSecretKeys);
            foreach (FormFieldViewModel field in _fields)
            {
                FieldValidationError? error = validation.GetError(field.Key);
                if (error is not null && SignInEachTime && error.Code == FieldValidationCode.Required && field.Field.Group == ProviderFieldGroup.SignIn)
                {
                    // Sign-in values are asked for at every connection (DRV-017): the drive can be saved without them.
                    error = null;
                }

                string? message = error is null ? null : Localizer.Format(error.MessageKey, error.Arguments);
                if (message is null && field is PathFieldViewModel { IsKeyFile: true } keyFile && _unreadableKeyFile is { } unreadable
                    && string.Equals(keyFile.Text.Trim(), unreadable, StringComparison.OrdinalIgnoreCase))
                {
                    // The file could not be read at the last attempt; reading is tried again with the next one.
                    message = Localizer[DriveStringKeys.Validation.InvalidValue];
                }

                field.SetError(message);
                fieldErrors |= error is not null;
            }

            UpdateRemoteLoadability();
            UpdateAddressPreview(descriptor, values);
            foreach (BooleanFieldViewModel secure in _fields.OfType<BooleanFieldViewModel>().Where(field => field.IsSecureSwitch))
            {
                secure.TrailingText = DrivePresentation.GetScheme(descriptor.Family, secure.IsChecked);
            }
        }

        DriveValidationResult common = DriveDefinitionValidator.Validate(BuildDefinition(), new DriveValidationContext
        {
            Drives = OtherDefinitions(),
            Descriptor = descriptor,
            ValidateProviderSettings = false,
        });
        NameError = Message(common.GetIssue(DriveOptionKeys.Name));
        FolderError = UseLetter ? null : Message(common.GetIssue(DriveOptionKeys.MountFolder));
        LetterError = UseLetter && SelectedLetter is { IsSelectable: false } ? Localizer[EngineError.GetMessageKey(EngineErrorKind.MountPointInUse)] : null;
        Advanced.ApplyValidation(common);
        VpnGatewayError = UseVpnGateway
            ? SignInEachTime ? Localizer[UiStringKeys.DriveForm.WireGuardRemember]
                : Message(common.GetIssue(DriveOptionKeys.UseProxy))
                ?? Message(common.GetIssue(DriveOptionKeys.ProxyType))
                ?? Message(common.GetIssue(DriveOptionKeys.ProxyHost))
                ?? Message(common.GetIssue(DriveOptionKeys.ProxyPort))
                ?? Message(common.GetIssue(DriveOptionKeys.ProxyUser))
            : null;
        AuthenticatedTunnelError = UseCloudflareAccess || UseTailscale
            ? IsPublic ? Localizer[UiStringKeys.DriveForm.TunnelPrivateRequired]
                : UseCloudflareAccess && (!DriveNetworkRoutes.IsCloudflareHost(GetValues().GetValueOrDefault(FieldKeys.Host))
                    || BuildDefinition().GetAlternateAddresses().Count != 0)
                    ? Localizer[UiStringKeys.DriveForm.CloudflareHostRequired]
                    : Message(common.GetIssue(DriveOptionKeys.UseProxy))
            : null;
        CommonWarning = common.Warnings.FirstOrDefault() is { } warning ? Localizer.Format(warning.MessageKey, warning.Arguments) : null;
        SharedItemsWarning = GraphSharedItemsWarning.IsSharedRoot(
            descriptor, _fields.FirstOrDefault(field => field.Key == FieldKeys.Location)?.Value)
            ? Localizer[UiStringKeys.DriveForm.SharedItemsWarning]
            : null;

        bool commonErrors = common.Errors.Any(issue => issue.Key != DriveOptionKeys.Storage && issue.Key != DriveOptionKeys.SubKind)
            || Advanced.HasErrors || (UseWireGuard && !HasWireGuardProfile);
        IsValid = descriptor is not null && !fieldErrors && !commonErrors && IsStorageUsable(descriptor);
        ValidationSummary = descriptor is not null && !IsValid ? Localizer[UiStringKeys.DriveForm.ValidationSummary] : null;
        IsDirty = IsNew ? _userChanged : _userChanged && !IsSameAsStored();
        OnPropertyChanged(nameof(ShowTailscaleSuggestion));
        ApplyTailscaleSuggestionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSubmit));
        NotifyCommands();
        UpdateSteps();
    }

    private bool IsStorageUsable(ProviderDescriptor descriptor) =>
        _profile.CanUseStorage(descriptor.Key).IsAvailable || _profile.Facts.GatheredUtc is null && _profile.Facts.ImplementedStorageKeys.Count == 0;

    private bool IsSameAsStored()
    {
        // A typed secret is a change even though it is not part of the definition.
        if ((UseWireGuard && _wireGuardProfile is not null) || (UseVpnGateway && VpnGatewayPassword.Length > 0)
            || _clearVpnGatewayPassword || _fields.Any(field => field.Field.IsSecret && field.Value.Length > 0))
        {
            return false;
        }

        return DriveDefinitionComparer.Instance.Equals(
            DriveDefinitionNormalizer.Normalize(BuildDefinition(), Descriptor),
            DriveDefinitionNormalizer.Normalize(_base, Descriptor));
    }

    private string? Message(DriveValidationError? issue) =>
        issue is { Severity: DriveValidationSeverity.Error } ? Localizer.Format(issue.MessageKey, issue.Arguments) : null;

    /// <summary>
    /// A remote list can be loaded once the fields it depends on are acceptable (STO-004): every visible field it
    /// names is free of errors and filled in when required, and the visible sign-in fields that are required
    /// have a value (typed or stored).
    /// </summary>
    private void UpdateRemoteLoadability()
    {
        foreach (RemoteChoiceFieldViewModel remote in _fields.OfType<RemoteChoiceFieldViewModel>())
        {
            bool ready = true;
            foreach (string dependency in remote.Field.DependsOn)
            {
                if (_fields.FirstOrDefault(field => field.Key == dependency) is { IsVisible: true } source && !IsSatisfied(source))
                {
                    ready = false;
                    break;
                }
            }

            foreach (FormFieldViewModel credential in _fields.Where(field => field.Field.Group == ProviderFieldGroup.SignIn && field.IsVisible && field.IsRequired))
            {
                ready &= IsSatisfied(credential);
            }

            remote.CanLoad = ready;
        }

        bool IsSatisfied(FormFieldViewModel field) =>
            !field.HasErrors && (!string.IsNullOrWhiteSpace(field.Value) || _storedSecretKeys.Contains(field.Key) || !field.IsRequired);
    }

    private void UpdateAddressPreview(ProviderDescriptor descriptor, IReadOnlyDictionary<string, string> values)
    {
        string? preview = DrivePresentation.GetAddressPreview(descriptor, values);
        AddressPreview = preview;
        AddressUri = preview is not null && Uri.TryCreate(preview, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" ? uri : null;
    }

    private void UpdateRemoteChoiceSettings(RemoteChoiceFieldViewModel remote)
    {
        if (remote.SelectedOption is { } option)
        {
            foreach (KeyValuePair<string, string> pair in option.Settings)
            {
                _extraSettings[pair.Key] = pair.Value;
            }
        }
    }

    private void MarkChanged()
    {
        if (_loading)
        {
            return;
        }

        _userChanged = true;
        ErrorText = null;
    }

    private void OnCommonEdited()
    {
        if (_loading)
        {
            return;
        }

        MarkChanged();
        Recompute();
    }

    private void NotifyCommands()
    {
        ConnectCommand.NotifyCanExecuteChanged();
        OkCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
    }

    partial void OnUseLetterChanged(bool value)
    {
        ApplyCapabilities();
        OnCommonEdited();
    }

    partial void OnSelectedLetterChanged(DriveLetterOption? value) => OnCommonEdited();

    partial void OnFolderPathChanged(string value) => OnCommonEdited();

    partial void OnNameChanged(string value)
    {
        if (!_loading)
        {
            _nameEdited = true;
        }

        OnCommonEdited();
    }

    partial void OnConnectAtStartChanged(bool value) => OnCommonEdited();

    partial void OnUseProxyChanged(bool value)
    {
        if (value)
        {
            UseVpnGateway = false;
            UseCloudflareAccess = false;
            UseTailscale = false;
        }
        OpenProxySettingsCommand.NotifyCanExecuteChanged();
        OnCommonEdited();
    }

    partial void OnSignInEachTimeChanged(bool value)
    {
        OnPropertyChanged(nameof(WireGuardProfileStatus));
        OnCommonEdited();
    }

    partial void OnReadOnlyChanged(bool value) => OnCommonEdited();

    partial void OnLocalDiskChanged(bool value)
    {
        ApplyCapabilities();
        OnCommonEdited();
    }

    partial void OnIsPublicChanged(bool value)
    {
        ApplyCapabilities();
        OnCommonEdited();
    }

    partial void OnFileLockChanged(bool value) => OnCommonEdited();

    partial void OnShareOnLanChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(LanShareName))
        {
            string shareName = UncPrefix.SanitizeComponent(Name);
            LanShareName = shareName[..Math.Min(shareName.Length, 80)];
        }
        ApplyCapabilities();
        OnCommonEdited();
    }

    partial void OnLanShareNameChanged(string value) => OnCommonEdited();

    partial void OnIsLockedChanged(bool value) => Recompute();

    partial void OnIsApplicationMissingChanged(bool value) => UpdateSteps();

    partial void OnIsBusyChanged(bool value) => Recompute();

    // ------------------------------------------------------------------ validation messages of the "Drive" block

    /// <inheritdoc />
    public event EventHandler<System.ComponentModel.DataErrorsChangedEventArgs>? ErrorsChanged;

    /// <inheritdoc />
    public bool HasErrors => NameError is not null || FolderError is not null || LetterError is not null;

    /// <inheritdoc />
    public System.Collections.IEnumerable GetErrors(string? propertyName)
    {
        string? error = propertyName switch
        {
            nameof(Name) => NameError,
            nameof(FolderPath) => FolderError,
            nameof(SelectedLetter) => LetterError,
            _ => null,
        };
        return error is null ? Array.Empty<string>() : new[] { error };
    }

    partial void OnNameErrorChanged(string? value)
    {
        ErrorsChanged?.Invoke(this, new System.ComponentModel.DataErrorsChangedEventArgs(nameof(Name)));
        UpdateSteps();
    }

    partial void OnFolderErrorChanged(string? value)
    {
        ErrorsChanged?.Invoke(this, new System.ComponentModel.DataErrorsChangedEventArgs(nameof(FolderPath)));
        UpdateSteps();
    }

    partial void OnLetterErrorChanged(string? value)
    {
        ErrorsChanged?.Invoke(this, new System.ComponentModel.DataErrorsChangedEventArgs(nameof(SelectedLetter)));
        UpdateSteps();
    }

    // ------------------------------------------------------------------ the definition

    /// <summary>Builds the drive definition from the form: the stored (or new) definition with every value of the form applied.</summary>
    /// <returns>The definition. Secrets are never part of it.</returns>
    public DriveDefinition BuildDefinition()
    {
        DriveDefinition source = _base;
        ProviderDescriptor? descriptor = Descriptor;
        var changes = new List<KeyValuePair<string, string?>>();
        foreach (FormFieldViewModel field in _fields)
        {
            if (field.Field.IsSecret || !field.Field.IsPersisted)
            {
                continue;
            }

            string value = field.Value;
            if (field.Field.SuggestedSuffix is { } suffix && string.Equals(value.Trim(), suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = string.Empty;
            }

            changes.Add(new(field.Key, string.IsNullOrWhiteSpace(value) ? null : value));
            if (field is RemoteChoiceFieldViewModel remote)
            {
                changes.Add(new(field.Field.DisplayValueKey, remote.DisplayValue));
            }
        }

        foreach (KeyValuePair<string, string> extra in _extraSettings)
        {
            changes.Add(new(extra.Key, extra.Value));
        }

        DriveDefinition definition = source.WithSettings(changes);
        bool bootOffered = DriveFormRules.IsConnectAtBootOffered(new DriveMountOptions
        {
            Appearance = LocalDisk ? MountAppearance.LocalDisk : MountAppearance.NetworkDrive,
            Scope = IsPublic ? MountScope.Public : MountScope.Private,
        });

        definition = definition with
        {
            Name = Name.Trim(),
            StorageKey = descriptor?.Key ?? source.StorageKey,
            Mount = source.Mount with
            {
                Target = UseLetter ? MountTargetKind.DriveLetter : MountTargetKind.Folder,
                Letter = SelectedLetter?.Letter,
                FolderPath = string.IsNullOrWhiteSpace(FolderPath) ? null : FolderPath.Trim().TrimEnd('\\'),
                Appearance = LocalDisk ? MountAppearance.LocalDisk : MountAppearance.NetworkDrive,
                Scope = IsPublic ? MountScope.Public : MountScope.Private,
                LanShare = ShareOnLan
                    ? source.Mount.LanShare is { } existingShare
                        ? existingShare with { ShareName = LanShareName.Trim() }
                        : new DriveLanShare { ShareName = LanShareName.Trim() }
                    : null,
            },
            Behavior = source.Behavior with
            {
                ConnectAtStart = ConnectAtStart,
                ConnectAtBoot = bootOffered && ConnectAtStart,
                SignInOnEachConnection = SignInEachTime,
                ReadOnly = ReadOnly,
                FileLock = FileLock,
            },
            Network = source.Network with
            {
                ProxyMode = UseWireGuard ? DriveProxyMode.WireGuard
                    : UseVpnGateway ? DriveProxyMode.VpnGateway
                    : UseCloudflareAccess ? DriveProxyMode.CloudflareAccess
                    : UseTailscale ? DriveProxyMode.Tailscale
                    : UseProxy ? (source.Network.ProxyMode == DriveProxyMode.Custom ? DriveProxyMode.Custom : DriveProxyMode.Application)
                    : DriveProxyMode.None,
                CustomProxy = BuildVpnGateway(source.Network.CustomProxy),
            },
            Advanced = Advanced.Apply(source.Advanced),
        };

        return descriptor is null ? definition : definition with { SubKind = definition.ResolveSubKind(descriptor) };
    }

    /// <summary>The secrets the form carries: what the user typed into the secret fields, and the content of a chosen key file.</summary>
    /// <param name="cancellationToken">Cancels reading the key file.</param>
    /// <returns>The secrets to store, and those for this connection only (one-time codes; everything with "sign in on every connection").</returns>
    private async Task<(DriveSecrets Stored, DriveSecrets Session)> CollectSecretsAsync(CancellationToken cancellationToken)
    {
        var secrets = new Dictionary<string, string?>(StringComparer.Ordinal);
        var session = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (FormFieldViewModel field in _fields)
        {
            if (!field.IsVisible)
            {
                continue;
            }

            if (field.Field.Kind == ProviderFieldKind.OneTimeCode)
            {
                if (field.Value.Length > 0)
                {
                    session[field.Key] = field.Value;
                }
            }
            else if (field.Field.IsSecret)
            {
                if (field.Value.Length > 0)
                {
                    secrets[field.Key] = field.Value;
                }
            }
            else if (field is PathFieldViewModel { IsKeyFile: true } keyFile && keyFile.Field.ContentSecretKey is { } contentKey)
            {
                string path = keyFile.Text.Trim();
                string? storedPath = _base.GetSetting(field.Key);
                if (path.Length == 0)
                {
                    if (storedPath is not null)
                    {
                        secrets[contentKey] = null;
                    }
                }
                else if (IsNew || !string.Equals(path, storedPath, StringComparison.OrdinalIgnoreCase) || keyFile.IsEdited)
                {
                    secrets[contentKey] = await _services.Shell.ReadKeyFileAsync(path, cancellationToken).ConfigureAwait(true);
                    _unreadableKeyFile = null;
                }
            }
        }

        if (SignInEachTime)
        {
            // No credential of such a drive is stored (DRV-017): what was typed serves the connection only.
            foreach (KeyValuePair<string, string?> pair in secrets.Where(pair => pair.Value is not null))
            {
                session[pair.Key] = pair.Value;
            }

            secrets.Clear();
        }

        AddWireGuardSecret(secrets);
        AddVpnGatewaySecret(secrets);
        return (new DriveSecrets { Values = secrets }, new DriveSecrets { Values = session });
    }

    private DriveDraft CreateDraft(DriveSecrets? secrets = null)
    {
        if (secrets is null)
        {
            var typed = _fields.Where(field => field.Field.IsSecret && field.Value.Length > 0)
                .ToDictionary(field => field.Key, field => (string?)field.Value, StringComparer.Ordinal);
            AddWireGuardSecret(typed);
            AddVpnGatewaySecret(typed);
            secrets = new DriveSecrets { Values = typed };
        }

        return new DriveDraft { Definition = BuildDefinition(), Secrets = secrets, IsNew = IsNew };
    }

    /// <summary>The other drives (all drives except this one), for the uniqueness rules.</summary>
    /// <returns>The definitions.</returns>
    private IReadOnlyList<DriveDefinition> OtherDefinitions() =>
        [.. _services.Session.Drives.Select(drive => drive.Definition).Where(definition => definition.Id != DriveId)];
}

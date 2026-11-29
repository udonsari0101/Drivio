using System.Collections.ObjectModel;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MahApps.Metro.Controls.Dialogs;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.App.Shell.Dialogs;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>What the user entered in the dialog of an application registration. Secrets are confidential; <see cref="ToString"/> hides them.</summary>
/// <param name="Values">The non-secret fields by field key, as typed (blank removes a value).</param>
/// <param name="Secrets">The secret fields the user typed a new value into, by field key; a field left empty keeps its stored value.</param>
internal sealed record ApplicationEntry(IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, string> Secrets)
{
    /// <summary>Hides the secrets.</summary>
    /// <returns>A text without the secrets.</returns>
    public override string ToString() => $"ApplicationEntry {{ Values = {Values.Count}, Secrets = {Secrets.Count} (hidden) }}";
}

/// <summary>A request for the dialog of one application registration.</summary>
internal sealed record ApplicationDialogRequest
{
    /// <summary>The registration's form.</summary>
    public required ProviderApplicationDescriptor Descriptor { get; init; }

    /// <summary>The stored non-secret values by field key.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

    /// <summary>The keys of the secret fields that have a stored value.</summary>
    public IReadOnlySet<string> StoredSecrets { get; init; } = new HashSet<string>();

    /// <summary>Stores the entry: <see langword="null"/> when done, otherwise the problem to show (the dialog stays open).</summary>
    public required Func<ApplicationEntry, Task<string?>> Submit { get; init; }
}

/// <summary>The dialog that enters or changes an application registration. Replaced in tests.</summary>
internal interface IApplicationDialogs
{
    /// <summary>Shows the dialog until the entry was stored or the user cancelled.</summary>
    /// <param name="request">The registration.</param>
    /// <returns><see langword="true"/> when the entry was stored.</returns>
    Task<bool> ShowAsync(ApplicationDialogRequest request);
}

/// <summary>Opens the editor for one registration without replacing the drive form that requested it.</summary>
internal interface IApplicationRegistrationFlow
{
    Task<bool> OpenAsync(string applicationKey);
}

/// <summary>Uses the same settings validation and secret store path as the Applications settings section.</summary>
internal sealed class ApplicationRegistrationFlow(SettingsServices services) : IApplicationRegistrationFlow
{
    public async Task<bool> OpenAsync(string applicationKey)
    {
        if (services.Session.Engine is null || StorageCatalog.FindApplication(applicationKey) is null)
            return false;

        var editor = new SettingsEditor(services.Session, services.Localizer,
            services.LoggerFactory.CreateLogger<ApplicationRegistrationFlow>());
        await editor.LoadAsync(CancellationToken.None).ConfigureAwait(true);
        var section = new ApplicationsSection(services, editor);
        await section.InitializeAsync(CancellationToken.None).ConfigureAwait(true);
        return await section.EditRegistrationAsync(applicationKey).ConfigureAwait(true);
    }
}

/// <summary>The dialog over the main window.</summary>
/// <param name="host">Shows in-window dialogs.</param>
/// <param name="localizer">The texts.</param>
internal sealed class MetroApplicationDialogs(IScreenDialogHost host, ILocalizer localizer,
    IDialogService dialogs, ISystemLauncher launcher) : IApplicationDialogs
{
    /// <inheritdoc />
    public Task<bool> ShowAsync(ApplicationDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return host.ShowAsync(settings => new ApplicationRegistrationDialog(settings, localizer, request, dialogs, launcher));
    }
}

/// <summary>The form of one application registration: the service's instructions, then each field of its descriptor; secret fields are masked and say when a value is stored.</summary>
internal sealed class ApplicationRegistrationDialog : ScreenDialog<bool>
{
    private static readonly Uri GoogleDesktopGuide = new("https://developers.google.com/identity/protocols/oauth2/native-app");
    private static readonly Uri GoogleCloudClients = new("https://console.cloud.google.com/auth/clients");
    private static readonly Uri GoogleCloudAudience = new("https://console.cloud.google.com/auth/audience");
    private readonly ApplicationDialogRequest _request;
    private readonly IDialogService _dialogs;
    private readonly ISystemLauncher _launcher;
    private readonly Dictionary<string, TextBox> _texts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PasswordBox> _secrets = new(StringComparer.Ordinal);
    private Button? _importButton;
    private bool _importing;

    /// <summary>Creates the dialog.</summary>
    /// <param name="settings">The dialog settings.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="request">The registration.</param>
    /// <param name="dialogs">The file picker.</param>
    /// <param name="launcher">Opens official setup pages.</param>
    public ApplicationRegistrationDialog(MetroDialogSettings settings, ILocalizer localizer, ApplicationDialogRequest request,
        IDialogService dialogs, ISystemLauncher launcher)
        : base(settings, localizer, localizer.Format(UiStringKeys.Settings.ApplicationsDialogTitle, request.Descriptor.DisplayName), "Dialog_Application")
    {
        _request = request;
        _dialogs = dialogs;
        _launcher = launcher;
        if (request.Descriptor.HelpKey is { } help)
        {
            AddText(localizer[help], dim: true, automationId: "Dialog_Application_Help");
        }

        if (request.Descriptor.Key == ApplicationKeys.Google)
        {
            AddText(localizer[UiStringKeys.Settings.GoogleDesktopJsonHint], dim: true,
                automationId: "Dialog_Application_GoogleJsonHint");
            var links = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            links.Children.Add(CreateGoogleButton(localizer[UiStringKeys.Settings.GoogleOpenClients],
                "Dialog_Application_GoogleClients", () => OpenGooglePage(GoogleCloudClients)));
            links.Children.Add(CreateGoogleButton(localizer[UiStringKeys.Settings.GoogleOpenAudience],
                "Dialog_Application_GoogleAudience", () => OpenGooglePage(GoogleCloudAudience)));
            links.Children.Add(CreateGoogleButton(localizer[UiStringKeys.Settings.GoogleOpenGuide],
                "Dialog_Application_GoogleGuide", () => OpenGooglePage(GoogleDesktopGuide)));
            _importButton = CreateGoogleButton(localizer[UiStringKeys.Settings.GoogleImportJson],
                "Dialog_Application_GoogleImport", () => ImportGoogleClientFileAsync());
            links.Children.Add(_importButton);
            Body.Children.Add(links);
            Body.Background = Brushes.Transparent;
            Body.AllowDrop = true;
            Body.PreviewDragEnter += OnGoogleJsonDragOver;
            Body.PreviewDragOver += OnGoogleJsonDragOver;
            Body.PreviewDrop += OnGoogleJsonDrop;
        }

        foreach (ProviderField field in request.Descriptor.Fields)
        {
            string caption = localizer[field.LabelKey];
            string id = "Dialog_Application_" + field.Key;
            if (field.IsSecret)
            {
                PasswordBox box = AddSecretBox(caption, id);
                if (request.StoredSecrets.Contains(field.Key))
                {
                    MahApps.Metro.Controls.TextBoxHelper.SetWatermark(box, localizer[UiStringKeys.Settings.ApplicationsSecretStored]);
                }

                _secrets[field.Key] = box;
            }
            else
            {
                _texts[field.Key] = AddTextBox(caption, request.Values.GetValueOrDefault(field.Key) ?? string.Empty, id);
            }
        }
    }

    private Button CreateGoogleButton(string caption, string automationId, Func<Task> action)
    {
        var button = new Button
        {
            Content = caption,
            MinWidth = 90,
            Margin = new Thickness(0, 0, 8, 4),
            Style = FindStyle("Drivio.Button"),
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, caption);
        button.Click += async (_, _) => await action().ConfigureAwait(true);
        return button;
    }

    private Task OpenGooglePage(Uri address)
    {
        if (!_launcher.OpenWebPage(address))
            ShowProblem(Localizer[UiStringKeys.Settings.GoogleOpenFailed]);
        return Task.CompletedTask;
    }

    private void OnGoogleJsonDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false))
            return;

        e.Effects = !_importing && GetDroppedGoogleJson(e.Data) is not null && (e.AllowedEffects & DragDropEffects.Copy) != 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnGoogleJsonDrop(object sender, DragEventArgs e)
    {
        OnGoogleJsonDragOver(sender, e);
        if (e.Handled && e.Effects == DragDropEffects.Copy && GetDroppedGoogleJson(e.Data) is { } path)
            await ImportGoogleClientFileAsync(path).ConfigureAwait(true);
    }

    internal static string? GetDroppedGoogleJson(IDataObject data) =>
        data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] { Length: 1 } files
        && string.Equals(Path.GetExtension(files[0]), ".json", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    private async Task ImportGoogleClientFileAsync(string? path = null)
    {
        if (_importing)
            return;

        _importing = true;
        if (_importButton is not null)
            _importButton.IsEnabled = false;
        try
        {
            path ??= _dialogs.PickOpenFile(new FileDialogRequest
            {
                Title = Localizer[UiStringKeys.Settings.GoogleImportJson],
                Filters = [new FileFilter(Localizer[UiStringKeys.Settings.GoogleJsonFiles], ["*.json"])],
            });
            if (path is null)
                return;

            GoogleDesktopOAuthClientFile? file = await GoogleDesktopOAuthClientFile.TryReadAsync(path).ConfigureAwait(true);
            if (file is null)
            {
                ShowProblem(Localizer[UiStringKeys.Settings.GoogleJsonInvalid]);
                return;
            }

            if (!Result.IsCompleted)
            {
                Fill(new ApplicationEntry(
                    new Dictionary<string, string> { [ApplicationFieldKeys.ClientId] = file.ClientId },
                    new Dictionary<string, string> { [ApplicationFieldKeys.ClientSecret] = file.ClientSecret }));
                ShowProblem(null);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            ShowProblem(Localizer[UiStringKeys.Settings.GoogleJsonUnreadable]);
        }
        finally
        {
            _importing = false;
            if (_importButton is not null)
                _importButton.IsEnabled = true;
        }
    }

    /// <inheritdoc />
    protected override bool CancelResult => false;

    /// <summary>Fills the boxes (tests and the self-test).</summary>
    /// <param name="entry">The entry.</param>
    internal void Fill(ApplicationEntry entry)
    {
        foreach ((string key, string value) in entry.Values)
        {
            if (_texts.TryGetValue(key, out TextBox? box))
            {
                box.Text = value;
            }
        }

        foreach ((string key, string value) in entry.Secrets)
        {
            if (_secrets.TryGetValue(key, out PasswordBox? box))
            {
                box.Password = value;
            }
        }
    }

    /// <inheritdoc />
    protected override async Task<(bool Done, bool Value, string? Problem)> AcceptAsync()
    {
        if (_importing)
            return (false, false, Localizer[UiStringKeys.Settings.GoogleImportInProgress]);

        var entry = new ApplicationEntry(
            _texts.ToDictionary(pair => pair.Key, pair => pair.Value.Text ?? string.Empty, StringComparer.Ordinal),
            _secrets.Where(pair => pair.Value.Password.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value.Password, StringComparer.Ordinal));
        string? problem = await _request.Submit(entry).ConfigureAwait(true);
        return problem is null ? (true, true, null) : (false, false, problem);
    }
}

/// <summary>One registration of the list.</summary>
internal sealed partial class ApplicationRow : ObservableObject
{
    /// <summary>Creates the row.</summary>
    /// <param name="descriptor">The registration's form.</param>
    public ApplicationRow(ProviderApplicationDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Descriptor = descriptor;
    }

    /// <summary>The registration's form.</summary>
    public ProviderApplicationDescriptor Descriptor { get; }

    /// <summary>The key of the registration.</summary>
    public string Key => Descriptor.Key;

    /// <summary>The service's name. Not translated.</summary>
    public string Name => Descriptor.DisplayName;

    /// <summary>True when a value or a secret is entered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateKey))]
    public partial bool IsConfigured { get; set; }

    /// <summary>The key of the state text.</summary>
    public string StateKey => IsConfigured
        ? SettingsStringKeys.Applications.Configured
        : Descriptor.IsOptional ? UiStringKeys.Settings.ApplicationsOptional : SettingsStringKeys.Applications.NotConfigured;

    /// <summary>True when the storage kinds that name this registration also work without it (<see cref="ProviderApplicationDescriptor.IsOptional"/>).</summary>
    public bool IsOptional => Descriptor.IsOptional;

    /// <summary>What a screen reader announces for the row (never the type name): the service's name.</summary>
    /// <returns>The name.</returns>
    public override string ToString() => Name;
}

/// <summary>
/// "Application registrations": some storage services let a program sign in only with an application the user
/// registered with them; the user enters those identifiers (client id, secret, tenant, redirect port, API keys)
/// here. Identifiers are stored in the settings, secrets in the secret store through the engine; nothing of the
/// kind is built into the product.
/// </summary>
internal sealed partial class ApplicationsSection : SettingsSection
{
    private IReadOnlySet<string> _storedSecrets = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public ApplicationsSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Applications, SettingsStringKeys.Sections.Applications, "Applications")
    {
        Rows = [.. StorageCatalog.Applications.Select(descriptor => new ApplicationRow(descriptor))];
    }

    /// <summary>One row per registration the catalogue knows.</summary>
    public ObservableCollection<ApplicationRow> Rows { get; }

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken) => await RefreshSecretsAsync(cancellationToken).ConfigureAwait(true);

    /// <summary>Asks which secrets are stored (values are never returned).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    public async Task RefreshSecretsAsync(CancellationToken cancellationToken)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            _storedSecrets = await engine.Settings.GetStoredSecretKeysAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }

        Load(Editor.Current);
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        foreach (ApplicationRow row in Rows)
        {
            ApplicationRegistration? registration = settings.GetApplication(row.Key);
            bool hasValue = registration is not null && registration.Values.Values.Any(value => !string.IsNullOrWhiteSpace(value));
            bool hasSecret = ApplicationRegistration.GetSecretFieldKeys(row.Descriptor)
                .Any(field => _storedSecrets.Contains(AppSecretKeys.ForApplication(row.Key, field)));
            row.IsConfigured = hasValue || hasSecret;
        }
    }

    /// <summary>Opens the dialog of a registration and stores what the user entered.</summary>
    /// <param name="row">The registration.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    public async Task EditAsync(ApplicationRow? row)
    {
        if (row is null)
        {
            return;
        }

        await EditRegistrationAsync(row.Key).ConfigureAwait(true);
    }

    /// <summary>Opens one exact registration and returns whether it was stored.</summary>
    internal async Task<bool> EditRegistrationAsync(string applicationKey)
    {
        ApplicationRow? row = Rows.FirstOrDefault(candidate => candidate.Key == applicationKey);
        if (row is null)
            return false;

        ApplicationDescriptorState state = GetState(row);
        bool stored = await Services.Applications.ShowAsync(new ApplicationDialogRequest
        {
            Descriptor = row.Descriptor,
            Values = state.Values,
            StoredSecrets = state.StoredSecrets,
            Submit = entry => StoreAsync(row, entry),
        }).ConfigureAwait(true);
        await RefreshSecretsAsync(CancellationToken.None).ConfigureAwait(true);
        return stored;
    }

    /// <summary>Removes a registration and its secrets after a confirmation.</summary>
    /// <param name="row">The registration.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    public async Task RemoveAsync(ApplicationRow? row)
    {
        if (row is null)
        {
            return;
        }

        bool confirmed = await Services.Dialogs.ConfirmAsync(
            Localizer[SettingsStringKeys.Applications.Remove],
            Localizer.Format(UiStringKeys.Settings.ApplicationsRemoveConfirm, row.Name),
            Localizer[SettingsStringKeys.Applications.Remove]).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        SettingsChangeOutcome outcome = await Editor.ApplyAsync(Section, settings => settings with
        {
            Applications = settings.Applications.Where(pair => !string.Equals(pair.Key, row.Key, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        }).ConfigureAwait(true);
        if (outcome == SettingsChangeOutcome.Applied)
        {
            foreach (string field in ApplicationRegistration.GetSecretFieldKeys(row.Descriptor))
            {
                string key = AppSecretKeys.ForApplication(row.Key, field);
                if (_storedSecrets.Contains(key))
                {
                    await Editor.SetSecretAsync(key, null).ConfigureAwait(true);
                }
            }

            Logger.LogInformation("Application registration {Key} removed.", row.Key);
        }

        await RefreshSecretsAsync(CancellationToken.None).ConfigureAwait(true);
    }

    /// <summary>Stores the entry of the dialog: identifiers into the settings, typed secrets into the secret store.</summary>
    /// <param name="row">The registration.</param>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="null"/> when stored; otherwise the problem to show.</returns>
    public async Task<string?> StoreAsync(ApplicationRow row, ApplicationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entry);
        var values = entry.Values
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Trim(), StringComparer.Ordinal);
        Func<AppSettings, AppSettings> change = settings =>
        {
            var applications = new Dictionary<string, ApplicationRegistration>(settings.Applications, StringComparer.Ordinal);
            if (values.Count == 0)
            {
                applications.Remove(row.Key);
            }
            else
            {
                applications[row.Key] = new ApplicationRegistration { Values = values.AsReadOnly() };
            }

            return settings with { Applications = applications.AsReadOnly() };
        };

        SettingsValidationResult validation = Editor.Check(Section, change);
        if (!validation.IsValid)
        {
            SettingValidationError first = validation.Errors[0];
            return Localizer.Format(first.MessageKey, first.Arguments);
        }

        SettingsChangeOutcome outcome = await Editor.ApplyAsync(Section, change).ConfigureAwait(true);
        if (outcome != SettingsChangeOutcome.Applied)
        {
            return Editor.StatusText.Length > 0 ? Editor.StatusText : Localizer[SettingsStringKeys.Validation.InvalidValue];
        }

        foreach ((string field, string secret) in entry.Secrets)
        {
            if (await Editor.SetSecretAsync(AppSecretKeys.ForApplication(row.Key, field), secret).ConfigureAwait(true) != SettingsChangeOutcome.Applied)
            {
                return Editor.StatusText;
            }
        }

        Logger.LogInformation("Application registration {Key} stored ({Values} values, {Secrets} secrets).", row.Key, values.Count, entry.Secrets.Count);
        return null;
    }

    private ApplicationDescriptorState GetState(ApplicationRow row)
    {
        ApplicationRegistration? registration = Editor.Current.GetApplication(row.Key);
        var stored = new HashSet<string>(
            ApplicationRegistration.GetSecretFieldKeys(row.Descriptor).Where(field => _storedSecrets.Contains(AppSecretKeys.ForApplication(row.Key, field))),
            StringComparer.Ordinal);
        return new ApplicationDescriptorState(registration?.Values ?? new Dictionary<string, string>(), stored);
    }

    private sealed record ApplicationDescriptorState(IReadOnlyDictionary<string, string> Values, IReadOnlySet<string> StoredSecrets);
}

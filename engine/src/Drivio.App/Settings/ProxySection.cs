using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>
/// "Proxy": type (none, HTTP, SOCKS5), server, port, user name and password, the addresses that bypass the
/// proxy and the loopback switch. Unlike the other sections it applies with its own button: Apply checks the
/// values, tries the proxy, and only then stores it (the password goes to the secret store); "Use Windows
/// proxy" fills the boxes with the proxy Windows is configured with.
/// </summary>
internal sealed partial class ProxySection : SettingsSection
{
    private static readonly char[] RuleSeparators = [';', ',', '\n', '\r'];

    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public ProxySection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Proxy, SettingsStringKeys.Sections.Proxy, "Proxy")
    {
        Kinds = BuildKinds(ProxyKind.None);
    }

    /// <summary>The proxy types to choose from.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<ProxyKind>> Kinds { get; private set; }

    /// <summary>The proxy type.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerEnabled))]
    public partial ProxyKind Kind { get; set; }

    /// <summary>True when a proxy type other than none is chosen (the server fields are used).</summary>
    public bool IsServerEnabled => Kind != ProxyKind.None;

    /// <summary>The proxy server's host name or address.</summary>
    [ObservableProperty]
    public partial string Host { get; set; } = string.Empty;

    /// <summary>The port, as typed.</summary>
    [ObservableProperty]
    public partial string PortText { get; set; } = string.Empty;

    /// <summary>The account at the proxy.</summary>
    [ObservableProperty]
    public partial string UserName { get; set; } = string.Empty;

    /// <summary>A new password typed by the user; empty keeps the stored one. Confidential; never logged.</summary>
    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    /// <summary>True when a password is stored for the proxy.</summary>
    [ObservableProperty]
    public partial bool HasStoredPassword { get; private set; }

    /// <summary>The bypass rules, separated by semicolons.</summary>
    [ObservableProperty]
    public partial string BypassText { get; set; } = string.Empty;

    /// <summary>Reach loopback addresses directly.</summary>
    [ObservableProperty]
    public partial bool BypassLocal { get; set; } = true;

    /// <summary>The result line of Apply and "Use Windows proxy".</summary>
    [ObservableProperty]
    public partial string ResultText { get; private set; } = string.Empty;

    /// <summary>True when <see cref="ResultText"/> reports a failure.</summary>
    [ObservableProperty]
    public partial bool IsResultError { get; private set; }

    /// <summary>True while the proxy is being tried.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand), nameof(UseSystemProxyCommand))]
    public partial bool IsChecking { get; private set; }

    /// <summary>True when the boxes hold values that are not applied yet.</summary>
    [ObservableProperty]
    public partial bool IsDirty { get; private set; }

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            IReadOnlySet<string> stored = await engine.Settings.GetStoredSecretKeysAsync(cancellationToken).ConfigureAwait(true);
            HasStoredPassword = stored.Contains(AppSecretKeys.ProxyPassword);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <inheritdoc />
    public override void RefreshTexts() => Refresh(Kinds);

    /// <summary>Builds the proxy settings from the boxes. Pure.</summary>
    /// <param name="port">The port read from the box; 0 when the box is empty.</param>
    /// <returns>The settings.</returns>
    public ProxySettings Build(int port) => new()
    {
        Server = new ProxyEndpoint
        {
            Kind = Kind,
            Host = (Host ?? string.Empty).Trim(),
            Port = port,
            UserName = (UserName ?? string.Empty).Trim(),
            KeyFilePath = Editor.Current.Proxy.Server.KeyFilePath,
        },
        BypassRules = [.. (BypassText ?? string.Empty).Split(RuleSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
        BypassLocalAddresses = BypassLocal,
    };

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        ProxySettings proxy = settings.Proxy;
        Show(Kinds, proxy.Server.Kind, () => BuildKinds(proxy.Server.Kind), list => Kinds = list, value => Kind = value, nameof(Kind));
        Host = proxy.Server.Host;
        PortText = proxy.Server.Port == 0 ? string.Empty : proxy.Server.Port.ToString(CultureInfo.InvariantCulture);
        UserName = proxy.Server.UserName;
        Password = string.Empty;
        BypassText = string.Join("; ", proxy.BypassRules);
        BypassLocal = proxy.BypassLocalAddresses;
        IsDirty = false;
    }

    partial void OnKindChanged(ProxyKind value) => MarkDirty();

    partial void OnHostChanged(string value) => MarkDirty();

    partial void OnPortTextChanged(string value) => MarkDirty();

    partial void OnUserNameChanged(string value) => MarkDirty();

    partial void OnPasswordChanged(string value) => MarkDirty();

    partial void OnBypassTextChanged(string value) => MarkDirty();

    partial void OnBypassLocalChanged(bool value) => MarkDirty();

    private bool CanApply() => !IsChecking;

    /// <summary>Checks the values, tries the proxy, and stores it when it answered.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanApply))]
    public async Task ApplyAsync()
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        if (!TryReadPort(out int port))
        {
            Errors.Set(new SettingValidationError
            {
                Key = SettingKeys.ProxyPort,
                Code = SettingValidationCode.OutOfRange,
                MessageKey = SettingsStringKeys.Validation.OutOfRange,
                Arguments = [ProxyEndpoint.MinPort.ToString(CultureInfo.InvariantCulture), ProxyEndpoint.MaxPort.ToString(CultureInfo.InvariantCulture)],
            });
            ShowResult(string.Empty, false);
            return;
        }

        ProxySettings proxy = Build(port);
        if (!Editor.Check(Section, settings => settings with { Proxy = proxy }).IsValid)
        {
            ShowResult(string.Empty, false);
            return;
        }

        string? password = string.IsNullOrEmpty(Password) ? null : Password;
        string? note = null;
        IsChecking = true;
        try
        {
            if (proxy.Server.Kind != ProxyKind.None)
            {
                ShowResult(Localizer[UiStringKeys.Settings.ProxyChecking], false);
                ProxyCheckResult check = await engine.Settings.CheckProxyAsync(proxy.Server, password, CancellationToken.None).ConfigureAwait(true);
                Logger.LogInformation("Proxy check ({Kind}): {Reachable}, credentials verified: {Verified}.", proxy.Server.Kind, check.Reachable, check.CredentialsVerified);
                if (!check.Reachable)
                {
                    ShowResult(Localizer[check.FailureKey ?? SettingsStringKeys.Proxy.ErrorUnreachable], true);
                    return;
                }

                note = NoteOf(check);
            }

            SettingsChangeOutcome outcome = await Editor.ApplyAsync(Section, settings => settings with { Proxy = proxy }).ConfigureAwait(true);
            if (outcome != SettingsChangeOutcome.Applied)
            {
                ShowResult(string.Empty, false);
                return;
            }

            if (password is not null)
            {
                if (await Editor.SetSecretAsync(AppSecretKeys.ProxyPassword, password).ConfigureAwait(true) != SettingsChangeOutcome.Applied)
                {
                    ShowResult(string.Empty, false);
                    return;
                }

                HasStoredPassword = true;
            }

            Load(Editor.Current);
            ShowResult(AppliedText(Localizer, note), false);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
            ShowResult(string.Empty, false);
        }
        finally
        {
            IsChecking = false;
        }
    }

    /// <summary>Forgets the stored proxy password.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task ClearPasswordAsync()
    {
        Password = string.Empty;
        if (await Editor.SetSecretAsync(AppSecretKeys.ProxyPassword, null).ConfigureAwait(true) == SettingsChangeOutcome.Applied)
        {
            HasStoredPassword = false;
        }
    }

    /// <summary>Fills the boxes with the proxy Windows is configured with (not applied until Apply).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanApply))]
    public async Task UseSystemProxyAsync()
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            ProxyEndpoint? system = await engine.Settings.ReadSystemProxyAsync(CancellationToken.None).ConfigureAwait(true);
            if (system is null || system.Kind == ProxyKind.None)
            {
                ShowResult(Localizer[SettingsStringKeys.Proxy.NoSystemProxy], false);
                return;
            }

            if (!Kinds.Any(choice => choice.Value == system.Kind))
            {
                Kinds = BuildKinds(system.Kind);
            }

            Kind = system.Kind;
            Host = system.Host;
            PortText = system.Port == 0 ? string.Empty : system.Port.ToString(CultureInfo.InvariantCulture);
            UserName = system.UserName;
            ShowResult(Localizer[UiStringKeys.Settings.ProxySystemLoaded], false);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    private void MarkDirty()
    {
        if (!IsLoading)
        {
            IsDirty = true;
        }
    }

    private bool TryReadPort(out int port)
    {
        string text = (PortText ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            port = 0;
            return true;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 0 and <= ProxyEndpoint.MaxPort;
    }

    /// <summary>
    /// The remark a successful check carries: its <see cref="ProxyCheckResult.NoteKey"/>, or "credentials not
    /// checked" when the check reached the proxy without verifying its credentials (an SSH tunnel) and named no
    /// remark of its own.
    /// </summary>
    /// <param name="check">The check's result.</param>
    /// <returns>The key of the remark; <see langword="null"/> for none.</returns>
    internal static string? NoteOf(ProxyCheckResult check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.NoteKey ?? (check.CredentialsVerified ? null : SettingsStringKeys.Proxy.CredentialsNotChecked);
    }

    /// <summary>The result line after the proxy settings were applied, with the check's remark when it has one.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="noteKey">The key of the remark (<see cref="NoteOf"/>); <see langword="null"/> for none.</param>
    /// <returns>The text.</returns>
    internal static string AppliedText(ILocalizer localizer, string? noteKey)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string applied = localizer[UiStringKeys.Settings.ProxyApplied];
        return noteKey is null ? applied : applied + " " + localizer[noteKey];
    }

    private void ShowResult(string text, bool isError)
    {
        ResultText = text;
        IsResultError = isError && text.Length > 0;
    }

    private IReadOnlyList<Choice<ProxyKind>> BuildKinds(ProxyKind stored) =>
    [
        .. ProxySettings.OfferedKinds.Append(stored).Distinct()
            .Select(kind => new Choice<ProxyKind>(kind, l => l[SettingsStringKeys.ProxyKindLabel(kind)], Localizer)),
    ];
}

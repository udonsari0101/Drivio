using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>What a connection field needs from the form it belongs to.</summary>
internal interface IFormFieldHost
{
    /// <summary>The texts.</summary>
    ILocalizer Localizer { get; }

    /// <summary>Called when the user changed a field's value.</summary>
    /// <param name="field">The field.</param>
    void OnFieldEdited(FormFieldViewModel field);

    /// <summary>Lets the user pick a local file or folder for a path field.</summary>
    /// <param name="field">The field.</param>
    /// <returns>The path; <see langword="null"/> when the user cancelled.</returns>
    string? BrowsePath(PathFieldViewModel field);

    /// <summary>Loads the entries of a remote-choice field from the storage.</summary>
    /// <param name="field">The field.</param>
    /// <returns>A task.</returns>
    Task LoadChoicesAsync(RemoteChoiceFieldViewModel field);

    /// <summary>Opens the cloud folder picker for a remote-folder field.</summary>
    /// <param name="field">The field.</param>
    /// <returns>A task.</returns>
    Task ChooseFolderAsync(RemoteFolderFieldViewModel field);
}

/// <summary>
/// One input of the storage-specific part of the drive form, rendered purely from its <see cref="ProviderField"/>
/// (UIS-032): value, visibility, enabled state, requirement and the validation message shown with a red outline.
/// </summary>
internal abstract partial class FormFieldViewModel : ObservableObject, INotifyDataErrorInfo
{
    private readonly IFormFieldHost _host;
    private bool _applying;

    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    protected FormFieldViewModel(ProviderField field, IFormFieldHost host)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(host);
        Field = field;
        _host = host;
    }

    /// <inheritdoc />
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    /// <summary>The metadata.</summary>
    public ProviderField Field { get; }

    /// <summary>The field's key.</summary>
    public string Key => Field.Key;

    /// <summary>The caption's string key.</summary>
    public string LabelKey => Field.LabelKey;

    /// <summary>The string key of the hint inside an empty input; <see langword="null"/> for none.</summary>
    public string? PlaceholderKey => Field.PlaceholderKey;

    /// <summary>The untranslated sample shown as the hint when there is no placeholder key.</summary>
    public string? Example => Field.Example;

    /// <summary>The string key of the explanation below the input; <see langword="null"/> for none.</summary>
    public string? DescriptionKey => Field.DescriptionKey;

    /// <summary>The string key of the help text behind the field's help glyph; <see langword="null"/> for none.</summary>
    public string? HelpKey => Field.HelpKey;

    /// <summary>The string key of the unit after the input; <see langword="null"/> for none.</summary>
    public string? UnitKey => Field.Unit.GetLabelKey();

    /// <summary>The automation id of the input: <c>Field_&lt;key&gt;</c> (UIS-008).</summary>
    public string AutomationId => "Field_" + Key;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The field's caption in the language in force.</returns>
    public override string ToString() => Localizer[LabelKey];

    /// <summary>
    /// True when the field shares the row of the field before it: as the catalogue says (host and port, a switch and
    /// its list), or a password after the account name it belongs to (docs/UI.md: user and password on one row).
    /// </summary>
    public bool JoinsPreviousRow => Field.JoinsPreviousRow || PairsWithAccount;

    /// <summary>True for a password that the form shows next to the account name before it.</summary>
    public bool PairsWithAccount { get; internal set; }

    /// <summary>True for the first field of its row.</summary>
    public bool IsLead { get; internal set; } = true;

    /// <summary>True when the row's caption in the label column is this field's caption.</summary>
    public bool IsRowCaption { get; internal set; }

    /// <summary>The caption shown inline before a joined field; <see langword="null"/> for the field whose caption is in the label column, for check boxes (which carry their own caption) and for a port after its host (shown as ":").</summary>
    public string? InlineLabelKey => IsRowCaption || IsPortAfterHost || Field.Kind == ProviderFieldKind.Boolean ? null : LabelKey;

    /// <summary>
    /// The caption shown above this field's input in its row (labels above inputs): the row's caption on the field
    /// it belongs to, the inline caption on a joined field; <see langword="null"/> for check boxes (they carry their
    /// own caption) and for a port after its host (shown after a colon).
    /// </summary>
    public string? CellLabelKey => IsRowCaption ? LabelKey : InlineLabelKey;

    /// <summary>True when another field of the row has a caption above it and this one has none: the caption's line stays empty so that the inputs line up.</summary>
    public bool ReservesLabelLine { get; internal set; }

    /// <summary>True when the field is the only one of its row.</summary>
    public bool IsAloneInRow { get; internal set; }

    /// <summary>
    /// The tool-tip of the input: the field's help text; <see langword="null"/> for none. The validation message is
    /// not put in its place: it stands under the input, so that an invalid field keeps its explanation too.
    /// </summary>
    public string? ToolTipText => HelpKey is null ? null : Localizer[HelpKey];

    /// <summary>
    /// What a screen reader hears after the input's name (its help text): the validation message first, then the
    /// field's help text; <see langword="null"/> when there is neither.
    /// </summary>
    public string? AccessibleHelpText => (ErrorText, ToolTipText) switch
    {
        (null, null) => null,
        ({ } error, null) => error,
        (null, { } help) => help,
        ({ } error, { } help) => error + Environment.NewLine + help,
    };

    /// <summary>True for a check box that shows its caption next to the box (every check box but the "secure connection" switch of an address row, which shows the scheme instead).</summary>
    public bool ShowsOwnCaption { get; internal set; } = true;

    /// <summary>True for a port that follows its host on the same row (drawn after a colon).</summary>
    public bool IsPortAfterHost => !IsLead && Key == FieldKeys.Port;

    /// <summary>True when the input shows its explanation itself, so that the row does not repeat it below.</summary>
    public virtual bool ShowsOwnDescription => false;

    /// <summary>True when the input takes the remaining width of its row.</summary>
    public virtual bool Stretches => true;

    /// <summary>True when the field is shown (its visibility condition holds).</summary>
    [ObservableProperty]
    public partial bool IsVisible { get; private set; } = true;

    /// <summary>True when the field can be edited (visible, not read-only, its enabled condition holds, the form is not locked).</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; private set; } = true;

    /// <summary>True when the field needs a value right now.</summary>
    [ObservableProperty]
    public partial bool IsRequired { get; private set; }

    /// <summary>The validation message; <see langword="null"/> when the value is acceptable.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors), nameof(AccessibleHelpText))]
    public partial string? ErrorText { get; private set; }

    /// <inheritdoc />
    public bool HasErrors => ErrorText is not null;

    /// <summary>True once the user changed the value.</summary>
    public bool IsEdited { get; private set; }

    /// <summary>The value as stored: text, <c>true</c> / <c>false</c>, the chosen entry, the encoded folder or address list.</summary>
    public abstract string Value { get; }

    /// <summary>The name of the bound property that carries the validation message.</summary>
    protected abstract string ValueProperty { get; }

    /// <summary>The texts.</summary>
    protected ILocalizer Localizer => _host.Localizer;

    /// <summary>The form.</summary>
    protected IFormFieldHost Host => _host;

    /// <inheritdoc />
    public IEnumerable GetErrors(string? propertyName) =>
        ErrorText is { } error && (string.IsNullOrEmpty(propertyName) || propertyName == ValueProperty) ? new[] { error } : Array.Empty<string>();

    /// <summary>Puts a value into the field without counting it as the user's change.</summary>
    /// <param name="value">The value; <see langword="null"/> for empty.</param>
    /// <param name="edited">Whether the value counts as the user's own (a stored value of an edited drive).</param>
    public void Load(string? value, bool edited)
    {
        _applying = true;
        try
        {
            ApplyValue(value ?? string.Empty);
            IsEdited = edited;
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>Applies the field's state for the current values of the form.</summary>
    /// <param name="state">The state from <see cref="ProviderForm.GetStates"/>.</param>
    /// <param name="locked">True while the whole form is read-only (the drive is connected, or busy).</param>
    public virtual void ApplyState(ProviderFieldState state, bool locked)
    {
        ArgumentNullException.ThrowIfNull(state);
        IsVisible = state.IsVisible;
        IsEnabled = state.IsEnabled && !locked;
        IsRequired = state.IsRequired;
    }

    /// <summary>Sets or clears the validation message.</summary>
    /// <param name="error">The message; <see langword="null"/> for none.</param>
    public void SetError(string? error)
    {
        if (ErrorText == error)
        {
            return;
        }

        ErrorText = error;
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(ValueProperty));
    }

    /// <summary>Puts a value into the field's own properties.</summary>
    /// <param name="value">The value.</param>
    protected abstract void ApplyValue(string value);

    /// <summary>Tells the form that the user changed the value (ignored while the form itself sets values).</summary>
    protected void NotifyEdited()
    {
        if (_applying)
        {
            return;
        }

        IsEdited = true;
        _host.OnFieldEdited(this);
    }
}

/// <summary>A single-line text box, an address box or a multi-line box (<see cref="ProviderFieldKind.Text"/>, <see cref="ProviderFieldKind.Url"/>, <see cref="ProviderFieldKind.Multiline"/>).</summary>
internal sealed partial class TextFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public TextFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The text.</summary>
    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    /// <summary>Administrator-provided server addresses offered in an editable list.</summary>
    public IReadOnlyList<string> PredefinedAddresses { get; private set; } = [];

    /// <summary>True when the text field has administrator-provided addresses to pick from.</summary>
    public bool HasPredefinedAddresses => PredefinedAddresses.Count > 0;

    public void SetPredefinedAddresses(IReadOnlyList<string>? addresses)
    {
        PredefinedAddresses = addresses is null ? [] : [.. addresses.Where(address => !string.IsNullOrWhiteSpace(address)).Distinct(StringComparer.OrdinalIgnoreCase)];
        OnPropertyChanged(nameof(PredefinedAddresses));
        OnPropertyChanged(nameof(HasPredefinedAddresses));
    }

    /// <summary>True for a multi-line box.</summary>
    public bool IsMultiline => Field.Kind == ProviderFieldKind.Multiline;

    /// <summary>True for a value the application fills in (accepted host key, pinned certificate): shown, selectable, not editable.</summary>
    public bool IsReadOnlyValue => Field.IsReadOnly;

    /// <summary>The longest accepted text; 0 for no limit.</summary>
    public int MaxLength => Field.MaxLength ?? 0;

    /// <inheritdoc />
    public override string Value => Text;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(Text);

    /// <inheritdoc />
    protected override void ApplyValue(string value) => Text = value;

    partial void OnTextChanged(string value) => NotifyEdited();
}

/// <summary>A masked box (<see cref="ProviderFieldKind.Password"/>): its value goes to the secret store and is never shown back.</summary>
internal sealed partial class SecretFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public SecretFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The secret typed so far; empty to keep a stored one. Confidential: never logged.</summary>
    [ObservableProperty]
    public partial string Secret { get; set; } = string.Empty;

    /// <summary>True when a value is stored for the drive: an empty box keeps it.</summary>
    [ObservableProperty]
    public partial bool HasStoredValue { get; set; }

    /// <inheritdoc />
    public override string Value => Secret;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(Secret);

    /// <inheritdoc />
    protected override void ApplyValue(string value) => Secret = value;

    partial void OnSecretChanged(string value) => NotifyEdited();
}

/// <summary>A one-time code box (<see cref="ProviderFieldKind.OneTimeCode"/>): used for one connection and never stored.</summary>
internal sealed partial class OneTimeCodeFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public OneTimeCodeFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The code typed so far. Confidential: never logged.</summary>
    [ObservableProperty]
    public partial string Code { get; set; } = string.Empty;

    /// <inheritdoc />
    public override bool Stretches => false;

    /// <inheritdoc />
    public override string Value => Code;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(Code);

    /// <inheritdoc />
    protected override void ApplyValue(string value) => Code = value;

    partial void OnCodeChanged(string value) => NotifyEdited();
}

/// <summary>A number box (<see cref="ProviderFieldKind.Number"/>): digits only while typing, with its unit.</summary>
internal sealed partial class NumberFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public NumberFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The number as typed.</summary>
    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    /// <summary>True when a decimal point may be typed.</summary>
    public bool AllowsDecimal => Field.DecimalPlaces > 0;

    /// <summary>True when a minus sign may be typed.</summary>
    public bool AllowsNegative => Field.Minimum is < 0;

    /// <inheritdoc />
    public override bool Stretches => false;

    /// <inheritdoc />
    public override string Value => Text;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(Text);

    /// <inheritdoc />
    protected override void ApplyValue(string value) => Text = value;

    partial void OnTextChanged(string value) => NotifyEdited();
}

/// <summary>A check box (<see cref="ProviderFieldKind.Boolean"/>).</summary>
internal sealed partial class BooleanFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public BooleanFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>True when ticked.</summary>
    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    /// <summary>A fixed text shown after the box: the scheme of the address for the "secure connection" box (<c>https://</c>).</summary>
    [ObservableProperty]
    public partial string? TrailingText { get; set; }

    /// <summary>True for the "secure connection" box, drawn with the scheme it selects.</summary>
    public bool IsSecureSwitch => Key == FieldKeys.Secure;

    /// <inheritdoc />
    /// <remarks>A switch alone on its row takes the row's width, so that a long caption wraps instead of running out of the page.</remarks>
    public override bool Stretches => IsAloneInRow;

    /// <inheritdoc />
    public override string Value => IsChecked ? "true" : "false";

    /// <inheritdoc />
    protected override string ValueProperty => nameof(IsChecked);

    /// <inheritdoc />
    protected override void ApplyValue(string value) => IsChecked = bool.TryParse(value, out bool on) && on;

    partial void OnIsCheckedChanged(bool value) => NotifyEdited();
}

/// <summary>One entry of a fixed choice list.</summary>
internal sealed partial class ChoiceOptionViewModel : ObservableObject
{
    private readonly ChoiceFieldViewModel _owner;

    /// <summary>Creates the entry.</summary>
    /// <param name="choice">The metadata.</param>
    /// <param name="owner">The field.</param>
    public ChoiceOptionViewModel(ProviderFieldChoice choice, ChoiceFieldViewModel owner)
    {
        Choice = choice;
        _owner = owner;
    }

    /// <summary>The metadata.</summary>
    public ProviderFieldChoice Choice { get; }

    /// <summary>The stored value.</summary>
    public string Value => Choice.Value;

    /// <summary>The caption's key, for translated captions.</summary>
    public string? LabelKey => Choice.LabelKey;

    /// <summary>The caption as is, for untranslated ones.</summary>
    public string? Label => Choice.Label;

    /// <summary>The key of the secondary text.</summary>
    public string? DescriptionKey => Choice.DescriptionKey;

    /// <summary>The untranslated secondary text.</summary>
    public string? Detail => Choice.Detail;

    /// <summary>The automation id of the entry's radio button.</summary>
    public string AutomationId => _owner.AutomationId + "_" + Value;

    /// <summary>The name of the radio group of the owning field.</summary>
    public string GroupName => _owner.AutomationId;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The choice's caption in the language in force.</returns>
    public override string ToString() => Label ?? (LabelKey is { } key ? Drivio.App.Localization.LocalizationSource.Current.Localizer[key] : Value);

    /// <summary>True when this entry is chosen.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value)
        {
            _owner.SelectedOption = this;
        }
    }
}

/// <summary>A fixed choice (<see cref="ProviderFieldKind.Choice"/>), as a drop-down or a radio group.</summary>
internal sealed partial class ChoiceFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public ChoiceFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
        Options = [.. field.Choices.Select(choice => new ChoiceOptionViewModel(choice, this))];
    }

    /// <summary>The entries in display order.</summary>
    public IReadOnlyList<ChoiceOptionViewModel> Options { get; }

    /// <summary>True for a radio group.</summary>
    public bool IsRadioGroup => Field.ChoicePresentation == ChoicePresentation.RadioGroup;

    /// <summary>The chosen entry; <see langword="null"/> for none.</summary>
    [ObservableProperty]
    public partial ChoiceOptionViewModel? SelectedOption { get; set; }

    /// <inheritdoc />
    public override bool Stretches => IsLead && !IsRadioGroup;

    /// <inheritdoc />
    public override string Value => SelectedOption?.Value ?? string.Empty;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(SelectedOption);

    /// <inheritdoc />
    protected override void ApplyValue(string value) =>
        SelectedOption = Options.FirstOrDefault(option => string.Equals(option.Value, value, StringComparison.Ordinal));

    partial void OnSelectedOptionChanged(ChoiceOptionViewModel? value)
    {
        foreach (ChoiceOptionViewModel option in Options)
        {
            option.IsSelected = ReferenceEquals(option, value);
        }

        NotifyEdited();
    }
}

/// <summary>A local file or folder with a browse button (<see cref="ProviderFieldKind.FilePath"/>, <see cref="ProviderFieldKind.FolderPath"/>, <see cref="ProviderFieldKind.KeyFile"/>).</summary>
internal sealed partial class PathFieldViewModel : FormFieldViewModel
{
    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public PathFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The path.</summary>
    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    /// <summary>True for a folder path.</summary>
    public bool IsFolder => Field.Kind == ProviderFieldKind.FolderPath;

    /// <summary>True for a private-key file, whose content is stored with the drive.</summary>
    public bool IsKeyFile => Field.Kind == ProviderFieldKind.KeyFile;

    /// <summary>The automation id of the browse button.</summary>
    public string BrowseAutomationId => AutomationId + "_Browse";

    /// <inheritdoc />
    public override string Value => Text;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(Text);

    /// <inheritdoc />
    protected override void ApplyValue(string value) => Text = value;

    partial void OnTextChanged(string value) => NotifyEdited();

    /// <summary>Lets the user pick the file or folder.</summary>
    [RelayCommand]
    private void Browse()
    {
        if (Host.BrowsePath(this) is { Length: > 0 } path)
        {
            Text = path;
        }
    }
}

/// <summary>One entry of a remote choice list.</summary>
/// <param name="Value">The stored value.</param>
/// <param name="Label">The text from the service.</param>
/// <param name="Detail">Secondary text from the service.</param>
/// <param name="Settings">Further settings stored with the choice.</param>
internal sealed record RemoteChoiceOption(string Value, string Label, string? Detail, IReadOnlyDictionary<string, string> Settings)
{
    /// <summary>The text of the drop-down entry.</summary>
    public string DisplayText => string.IsNullOrEmpty(Detail) ? Label : Label + "  " + Detail;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns><see cref="DisplayText"/>.</returns>
    public override string ToString() => DisplayText;
}

/// <summary>
/// A list loaded from the storage (<see cref="ProviderFieldKind.RemoteChoice"/>, STO-004): a drop-down that stays
/// disabled until it is loaded, a refresh button with a busy state, the count of entries, and a typed value when
/// manual entry is chosen.
/// </summary>
internal sealed partial class RemoteChoiceFieldViewModel : FormFieldViewModel
{
    private string _storedValue = string.Empty;

    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public RemoteChoiceFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The entries loaded so far (or the stored choice before the first load).</summary>
    public ObservableCollection<RemoteChoiceOption> Options { get; } = [];

    /// <summary>The chosen entry.</summary>
    [ObservableProperty]
    public partial RemoteChoiceOption? SelectedOption { get; set; }

    /// <summary>The value typed while manual entry is chosen.</summary>
    [ObservableProperty]
    public partial string ManualText { get; set; } = string.Empty;

    /// <summary>True while the value is typed instead of picked.</summary>
    [ObservableProperty]
    public partial bool IsManualEntry { get; private set; }

    /// <summary>True while the list loads.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial bool IsLoading { get; private set; }

    /// <summary>True once the list was loaded from the storage.</summary>
    [ObservableProperty]
    public partial bool IsLoaded { get; private set; }

    /// <summary>The number of entries loaded (the counter badge).</summary>
    [ObservableProperty]
    public partial int Count { get; private set; }

    /// <summary>A note under the list: loading, nothing found, fill in the sign-in fields, or the failure.</summary>
    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    /// <summary>True when <see cref="StatusText"/> reports a failure.</summary>
    [ObservableProperty]
    public partial bool IsStatusError { get; private set; }

    /// <summary>True when the fields the list depends on are valid, so that it can be loaded.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial bool CanLoad { get; set; } = true;

    /// <summary>True when the drop-down can be opened: loaded (or holding the stored choice) and enabled.</summary>
    public bool CanPick => IsEnabled && Options.Count > 0 && !IsLoading;

    /// <summary>The automation id of the refresh button.</summary>
    public string RefreshAutomationId => AutomationId + "_Refresh";

    /// <summary>The automation id of the manual-entry box.</summary>
    public string ManualAutomationId => AutomationId + "_Manual";

    /// <inheritdoc />
    public override string Value => IsManualEntry ? ManualText : SelectedOption?.Value ?? _storedValue;

    /// <summary>The display text stored next to the value; <see langword="null"/> for a typed value.</summary>
    public string? DisplayValue => IsManualEntry ? null : SelectedOption?.Label;

    /// <inheritdoc />
    protected override string ValueProperty => IsManualEntry ? nameof(ManualText) : nameof(SelectedOption);

    /// <inheritdoc />
    public override void ApplyState(ProviderFieldState state, bool locked)
    {
        base.ApplyState(state, locked);
        if (IsManualEntry != state.IsManualEntry)
        {
            IsManualEntry = state.IsManualEntry;
            if (IsManualEntry && ManualText.Length == 0)
            {
                ManualText = SelectedOption?.Value ?? _storedValue;
            }
        }

        OnPropertyChanged(nameof(CanPick));
        RefreshCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Shows a stored choice before the list was loaded.</summary>
    /// <param name="value">The stored value.</param>
    /// <param name="display">The stored display text; <see langword="null"/> to show the value.</param>
    public void LoadStored(string? value, string? display)
    {
        Options.Clear();
        if (!string.IsNullOrEmpty(value))
        {
            Options.Add(new RemoteChoiceOption(value, string.IsNullOrEmpty(display) ? value : display, null, System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty));
        }

        Load(value, edited: !string.IsNullOrEmpty(value));
        Count = 0;
        IsLoaded = false;
        OnPropertyChanged(nameof(CanPick));
    }

    /// <summary>Drops a loaded list because a field it depends on changed.</summary>
    public void Discard()
    {
        if (!IsLoaded && Options.Count == 0)
        {
            return;
        }

        IsLoaded = false;
        Options.Clear();
        SelectedOption = null;
        _storedValue = string.Empty;
        Count = 0;
        StatusText = null;
        IsStatusError = false;
        OnPropertyChanged(nameof(CanPick));
    }

    /// <summary>Marks the start of a load.</summary>
    /// <param name="loadingText">The note shown while loading.</param>
    public void BeginLoad(string loadingText)
    {
        IsLoading = true;
        StatusText = loadingText;
        IsStatusError = false;
        OnPropertyChanged(nameof(CanPick));
    }

    /// <summary>Puts the loaded entries in, keeping the chosen value when it is among them.</summary>
    /// <param name="entries">The entries.</param>
    /// <param name="emptyText">The note for an empty list.</param>
    public void CompleteLoad(IReadOnlyList<RemoteChoice> entries, string emptyText)
    {
        ArgumentNullException.ThrowIfNull(entries);
        string current = Value;
        Options.Clear();
        foreach (RemoteChoice entry in entries)
        {
            Options.Add(new RemoteChoiceOption(entry.Value, entry.Label, entry.Detail, entry.Settings));
        }

        IsLoading = false;
        IsLoaded = true;
        Count = Options.Count;
        StatusText = Options.Count == 0 ? emptyText : null;
        IsStatusError = false;
        RemoteChoiceOption? keep = Options.FirstOrDefault(option => string.Equals(option.Value, current, StringComparison.Ordinal));
        if (!ReferenceEquals(keep, SelectedOption))
        {
            SelectedOption = keep;
        }

        OnPropertyChanged(nameof(CanPick));
    }

    /// <summary>Ends a load that failed.</summary>
    /// <param name="message">The note to show.</param>
    public void FailLoad(string message)
    {
        IsLoading = false;
        StatusText = message;
        IsStatusError = true;
        OnPropertyChanged(nameof(CanPick));
    }

    /// <summary>Ends a load that was cancelled or superseded.</summary>
    public void CancelLoad()
    {
        IsLoading = false;
        StatusText = null;
        IsStatusError = false;
        OnPropertyChanged(nameof(CanPick));
    }

    /// <inheritdoc />
    protected override void ApplyValue(string value)
    {
        _storedValue = value;
        ManualText = value;
        SelectedOption = Options.FirstOrDefault(option => string.Equals(option.Value, value, StringComparison.Ordinal));
    }

    partial void OnSelectedOptionChanged(RemoteChoiceOption? value) => NotifyEdited();

    partial void OnManualTextChanged(string value)
    {
        if (IsManualEntry)
        {
            NotifyEdited();
        }
    }

    private bool CanRefresh() => IsEnabled && CanLoad && !IsLoading && !IsManualEntry;

    /// <summary>Loads (or reloads) the list from the storage.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => Host.LoadChoicesAsync(this);
}

/// <summary>A folder of the remote store (<see cref="ProviderFieldKind.RemoteFolder"/>), picked in the cloud folder picker or from a pasted link.</summary>
internal sealed partial class RemoteFolderFieldViewModel : FormFieldViewModel
{
    private string _raw = string.Empty;

    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public RemoteFolderFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The chosen folder; <see langword="null"/> for none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText), nameof(WebAddress))]
    public partial RemoteFolderLink? Link { get; set; }

    /// <summary>The chosen folder's name, for the read-only display.</summary>
    public string DisplayText => Link?.Name is { Length: > 0 } name ? name : Link?.Id ?? string.Empty;

    /// <summary>The folder's web address, when known.</summary>
    public string? WebAddress => Link?.WebUrl;

    /// <summary>The automation id of the choose button.</summary>
    public string ChooseAutomationId => AutomationId + "_Choose";

    /// <inheritdoc />
    public override string Value => Link?.ToSettingValue() ?? _raw;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(DisplayText);

    /// <inheritdoc />
    protected override void ApplyValue(string value)
    {
        _raw = value;
        Link = RemoteFolderLink.TryParse(value, out RemoteFolderLink? link) ? link : null;
    }

    partial void OnLinkChanged(RemoteFolderLink? value)
    {
        if (value is not null)
        {
            _raw = string.Empty;
        }

        NotifyEdited();
    }

    /// <summary>Opens the cloud folder picker.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task ChooseAsync() => Host.ChooseFolderAsync(this);
}

/// <summary>One alternate address of an address-list field: host and port.</summary>
internal sealed partial class AlternateAddressViewModel : ObservableObject
{
    private readonly AddressListFieldViewModel _owner;

    /// <summary>Creates the entry.</summary>
    /// <param name="owner">The field.</param>
    /// <param name="index">The entry's position (for its automation ids).</param>
    public AlternateAddressViewModel(AddressListFieldViewModel owner, int index)
    {
        _owner = owner;
        Index = index;
    }

    /// <summary>The entry's position.</summary>
    public int Index { get; }

    /// <summary>The automation id of the host box.</summary>
    public string HostAutomationId => string.Create(CultureInfo.InvariantCulture, $"{_owner.AutomationId}_{Index}_Host");

    /// <summary>The automation id of the port box.</summary>
    public string PortAutomationId => string.Create(CultureInfo.InvariantCulture, $"{_owner.AutomationId}_{Index}_Port");

    /// <summary>The automation id of the remove button.</summary>
    public string RemoveAutomationId => string.Create(CultureInfo.InvariantCulture, $"{_owner.AutomationId}_{Index}_Remove");

    /// <summary>The host name or address.</summary>
    [ObservableProperty]
    public partial string Host { get; set; } = string.Empty;

    /// <summary>The port; empty to use the primary address's port.</summary>
    [ObservableProperty]
    public partial string Port { get; set; } = string.Empty;

    /// <summary>The scheme the entry carries (secure or plain); <see langword="null"/> to follow the primary address.</summary>
    public bool? Secure { get; set; }

    /// <summary>True while the owning field can be edited.</summary>
    public bool IsEnabled => _owner.IsEnabled;

    /// <summary>The line of the encoded value.</summary>
    /// <returns>The text; empty for an entry without host and port.</returns>
    public string ToLine()
    {
        string host = Host.Trim();
        string port = Port.Trim();
        if (host.Length == 0 && port.Length == 0)
        {
            return string.Empty;
        }

        string prefix = Secure switch { true => "secure://", false => "plain://", _ => string.Empty };
        string hostPart = host.Contains(':') && !host.StartsWith('[') ? "[" + host + "]" : host;
        return prefix + hostPart + (port.Length > 0 ? ":" + port : string.Empty);
    }

    internal void RaiseEnabled() => OnPropertyChanged(nameof(IsEnabled));

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The caption of the address list and the entry's address.</returns>
    public override string ToString()
    {
        string caption = _owner.ToString();
        string line = ToLine();
        return line.Length == 0 ? caption : caption + ": " + line;
    }

    partial void OnHostChanged(string value) => _owner.EntryEdited();

    partial void OnPortChanged(string value) => _owner.EntryEdited();
}

/// <summary>The alternate addresses (<see cref="ProviderFieldKind.AddressList"/>, STO-007): added with "+", each a host and a port, tried in order when the primary address fails.</summary>
internal sealed partial class AddressListFieldViewModel : FormFieldViewModel
{
    private bool _loading;

    /// <summary>Creates the field.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    public AddressListFieldViewModel(ProviderField field, IFormFieldHost host)
        : base(field, host)
    {
    }

    /// <summary>The entries.</summary>
    public ObservableCollection<AlternateAddressViewModel> Entries { get; } = [];

    /// <summary>The automation id of the "+" button.</summary>
    public string AddAutomationId => AutomationId + "_Add";

    /// <inheritdoc />
    public override string Value => string.Join("\n", Entries.Select(entry => entry.ToLine()).Where(line => line.Length > 0));

    /// <inheritdoc />
    /// <remarks>The explanation stands next to the "+" button.</remarks>
    public override bool ShowsOwnDescription => true;

    /// <inheritdoc />
    protected override string ValueProperty => nameof(Entries);

    /// <inheritdoc />
    public override void ApplyState(ProviderFieldState state, bool locked)
    {
        base.ApplyState(state, locked);
        foreach (AlternateAddressViewModel entry in Entries)
        {
            entry.RaiseEnabled();
        }

        AddCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    internal void EntryEdited()
    {
        if (!_loading)
        {
            NotifyEdited();
        }
    }

    /// <inheritdoc />
    protected override void ApplyValue(string value)
    {
        _loading = true;
        try
        {
            Entries.Clear();
            int index = 0;
            foreach (string line in value.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                var entry = new AlternateAddressViewModel(this, index++);
                if (AddressList.TryParse(trimmed, out IReadOnlyList<AddressEntry>? parsed) && parsed.Count == 1)
                {
                    entry.Host = parsed[0].Host;
                    entry.Port = parsed[0].Port?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                    entry.Secure = parsed[0].Secure;
                }
                else
                {
                    entry.Host = trimmed;
                }

                Entries.Add(entry);
            }
        }
        finally
        {
            _loading = false;
        }

        AddCommand.NotifyCanExecuteChanged();
    }

    private bool CanAdd() => IsEnabled && Entries.Count < Math.Max(1, Field.MaxEntries);

    private bool CanRemove(AlternateAddressViewModel? entry) => IsEnabled && entry is not null;

    /// <summary>Adds an empty alternate address.</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add()
    {
        Entries.Add(new AlternateAddressViewModel(this, Entries.Count == 0 ? 0 : Entries.Max(entry => entry.Index) + 1));
        AddCommand.NotifyCanExecuteChanged();
        NotifyEdited();
    }

    /// <summary>Removes an alternate address.</summary>
    /// <param name="entry">The entry.</param>
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove(AlternateAddressViewModel? entry)
    {
        if (entry is not null && Entries.Remove(entry))
        {
            AddCommand.NotifyCanExecuteChanged();
            NotifyEdited();
        }
    }
}

/// <summary>One row of the storage-specific part of the form: a field and the fields that join its row (host and port, a check box and its list).</summary>
internal sealed partial class FormRowViewModel : ObservableObject
{
    /// <summary>Creates the row.</summary>
    /// <param name="fields">The fields, the lead first.</param>
    public FormRowViewModel(IReadOnlyList<FormFieldViewModel> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
        {
            throw new ArgumentException("A row has at least one field.", nameof(fields));
        }

        Fields = fields;
        CaptionField = ChooseCaption(fields);
        bool hasHost = fields.Any(field => field.Key == FieldKeys.Host);
        for (int index = 0; index < fields.Count; index++)
        {
            FormFieldViewModel field = fields[index];
            field.IsLead = index == 0;
            field.IsRowCaption = ReferenceEquals(field, CaptionField);
            field.ShowsOwnCaption = !(field is BooleanFieldViewModel { IsSecureSwitch: true } && hasHost);
            field.PropertyChanged += OnFieldChanged;
        }

        bool labelled = fields.Any(field => field.CellLabelKey is not null);
        foreach (FormFieldViewModel field in fields)
        {
            field.ReservesLabelLine = labelled && field.CellLabelKey is null;
            field.IsAloneInRow = fields.Count == 1;
        }

        Refresh();
    }

    /// <summary>The fields, the lead first.</summary>
    public IReadOnlyList<FormFieldViewModel> Fields { get; }

    /// <summary>The lead field.</summary>
    public FormFieldViewModel Lead => Fields[0];

    /// <summary>The field whose caption stands in the label column; <see langword="null"/> for a row of check boxes, which carry their own captions.</summary>
    public FormFieldViewModel? CaptionField { get; }

    /// <summary>
    /// The caption key in the label column: the lead field's caption; for a row led by a check box with one
    /// main input after it (the secure switch before the host, "type the bucket name" before the bucket) that
    /// input's caption; none for a row of check boxes and lists.
    /// </summary>
    public string? LabelKey => CaptionField?.LabelKey;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The caption of the row: the caption field's label, otherwise the first field's.</returns>
    public override string ToString() => (CaptionField ?? Lead).ToString();

    private static FormFieldViewModel? ChooseCaption(IReadOnlyList<FormFieldViewModel> fields)
    {
        if (fields[0] is not BooleanFieldViewModel)
        {
            return fields[0];
        }

        FormFieldViewModel[] inputs = [.. fields.Where(field => field is not BooleanFieldViewModel)];
        FormFieldViewModel? host = inputs.FirstOrDefault(field => field.Key == FieldKeys.Host);
        if (host is not null)
        {
            return host;
        }

        return inputs.Length == 1 && inputs[0].Field.Kind is ProviderFieldKind.Text or ProviderFieldKind.Url or ProviderFieldKind.RemoteChoice
            ? inputs[0]
            : null;
    }

    /// <summary>True when one of the fields is visible.</summary>
    [ObservableProperty]
    public partial bool IsVisible { get; private set; }

    /// <summary>True when one of the visible fields needs a value (an asterisk on the caption).</summary>
    [ObservableProperty]
    public partial bool IsRequired { get; private set; }

    /// <summary>The explanations and help texts of the visible fields, by string key.</summary>
    public IEnumerable<string> DescriptionKeys => Fields.Where(candidate => candidate.IsVisible && !candidate.ShowsOwnDescription && candidate.DescriptionKey is not null).Select(candidate => candidate.DescriptionKey!);

    private void OnFieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FormFieldViewModel.IsVisible) or nameof(FormFieldViewModel.IsRequired))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        IsVisible = Fields.Any(field => field.IsVisible);
        IsRequired = Fields.Any(field => field.IsVisible && field.IsRequired);
        OnPropertyChanged(nameof(DescriptionKeys));
    }
}

/// <summary>Creates the view model of a connection field from its kind.</summary>
internal static class FormFieldFactory
{
    /// <summary>Creates the field's view model.</summary>
    /// <param name="field">The metadata.</param>
    /// <param name="host">The form.</param>
    /// <returns>The view model.</returns>
    public static FormFieldViewModel Create(ProviderField field, IFormFieldHost host)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.Kind switch
        {
            ProviderFieldKind.Password => new SecretFieldViewModel(field, host),
            ProviderFieldKind.Number => new NumberFieldViewModel(field, host),
            ProviderFieldKind.Boolean => new BooleanFieldViewModel(field, host),
            ProviderFieldKind.Choice => new ChoiceFieldViewModel(field, host),
            ProviderFieldKind.FilePath or ProviderFieldKind.FolderPath or ProviderFieldKind.KeyFile => new PathFieldViewModel(field, host),
            ProviderFieldKind.RemoteChoice => new RemoteChoiceFieldViewModel(field, host),
            ProviderFieldKind.RemoteFolder => new RemoteFolderFieldViewModel(field, host),
            ProviderFieldKind.AddressList => new AddressListFieldViewModel(field, host),
            ProviderFieldKind.OneTimeCode => new OneTimeCodeFieldViewModel(field, host),
            _ when field.IsSecret => new SecretFieldViewModel(field, host),
            _ => new TextFieldViewModel(field, host),
        };
    }

    /// <summary>Groups fields into rows by <see cref="ProviderField.JoinsPreviousRow"/>.</summary>
    /// <param name="fields">The fields in form order.</param>
    /// <returns>The rows.</returns>
    public static IReadOnlyList<FormRowViewModel> GroupRows(IReadOnlyList<FormFieldViewModel> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var rows = new List<FormRowViewModel>();
        var current = new List<FormFieldViewModel>();
        foreach (FormFieldViewModel field in fields)
        {
            // An account name alone on its row takes the password that follows it.
            field.PairsWithAccount = current.Count == 1 && IsAccountName(current[0]) && IsAccountPassword(field);
            if (current.Count > 0 && !field.JoinsPreviousRow)
            {
                rows.Add(new FormRowViewModel([.. current]));
                current.Clear();
            }

            current.Add(field);
        }

        if (current.Count > 0)
        {
            rows.Add(new FormRowViewModel([.. current]));
        }

        return rows;
    }

    private static bool IsAccountName(FormFieldViewModel field) =>
        field is TextFieldViewModel && field.Field is { Kind: ProviderFieldKind.Text, IsSecret: false, Group: ProviderFieldGroup.SignIn };

    private static bool IsAccountPassword(FormFieldViewModel field) =>
        field is SecretFieldViewModel && field.Field is { Kind: ProviderFieldKind.Password, Group: ProviderFieldGroup.SignIn, JoinsPreviousRow: false };
}

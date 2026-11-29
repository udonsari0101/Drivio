using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.App.Shell.Navigation;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>
/// The wizard of the drive form (docs/UI.md, "Add and edit drive"): the add form walks through Storage, Connection,
/// Mount and the optional Options step; the edit form shows Connection, Mount and Options as tabs. The steps only
/// decide what is shown: every value, rule and command of the form stays as it was, and going back never resets a
/// value (only choosing another storage does, as before).
/// </summary>
internal sealed partial class DriveFormViewModel : IPageHeader
{
    private readonly HashSet<DriveFormStep> _visited = [];

    /// <summary>The steps (add: Storage, Connection, Mount, Options; edit: Connection, Mount, Options). Options is left out when the administrator policy hides the advanced options.</summary>
    public IReadOnlyList<DriveFormStepViewModel> Steps { get; private set; } = [];

    /// <summary>The step shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStorageStep), nameof(IsConnectionStep), nameof(IsMountStep), nameof(IsOptionsStep))]
    [NotifyPropertyChangedFor(nameof(IsLastRequiredStep), nameof(SelectedStepItem), nameof(PrimaryCommand), nameof(StepCounterText))]
    [NotifyPropertyChangedFor(nameof(HeaderHint), nameof(ShowsValidationSummary), nameof(ShowsMoreOptions), nameof(ShowsNext), nameof(ShowsPrimary))]
    [NotifyCanExecuteChangedFor(nameof(NextStepCommand), nameof(PreviousStepCommand), nameof(MoreOptionsCommand))]
    public partial DriveFormStep Step { get; private set; }

    /// <summary>True while the Storage step is shown.</summary>
    public bool IsStorageStep => Step == DriveFormStep.Storage;

    /// <summary>True while the Connection step is shown.</summary>
    public bool IsConnectionStep => Step == DriveFormStep.Connection;

    /// <summary>True while the Mount step is shown.</summary>
    public bool IsMountStep => Step == DriveFormStep.Mount;

    /// <summary>True while the Options step is shown.</summary>
    public bool IsOptionsStep => Step == DriveFormStep.Options;

    /// <summary>True when the form has the Options step (an administrator policy can hide the advanced options).</summary>
    public bool HasOptionsStep => Steps.Any(item => item.Step == DriveFormStep.Options);

    /// <summary>
    /// True once the last required step (Mount) is reached, so on Mount and on the optional Options step: the add
    /// form's filled button is Connect there, Next before.
    /// </summary>
    public bool IsLastRequiredStep => Step is DriveFormStep.Mount or DriveFormStep.Options;

    /// <summary>True on the add form's Mount step when the Options step exists: the "More options" link leads to it.</summary>
    public bool ShowsMoreOptions => IsNew && IsMountStep && HasOptionsStep;

    /// <summary>True when the footer shows the filled Next button (the add form before the Mount step).</summary>
    public bool ShowsNext => IsNew && !IsLastRequiredStep;

    /// <summary>True when the footer shows the filled primary button: Connect on the add form's Mount and Options steps, OK in the edit form.</summary>
    public bool ShowsPrimary => IsEdit || IsLastRequiredStep;

    /// <summary>The entry of the step list that is shown; setting it opens that step (once a storage is chosen).</summary>
    public DriveFormStepViewModel? SelectedStepItem
    {
        get => Steps.FirstOrDefault(item => item.Step == Step);
        set
        {
            if (value is not null && value.Step != Step && CanGoToStep(value.Step))
            {
                ShowStep(value.Step, moveFocus: false);
            }

            OnPropertyChanged();
        }
    }

    /// <summary>
    /// The footer's leading text on the add form: "Step 2 of 3" on the required steps, the step's name with
    /// "(optional)" on the optional one ("Options (optional)"), so that the footer keeps its leading side;
    /// <see langword="null"/> in the edit form.
    /// </summary>
    public string? StepCounterText
    {
        get
        {
            if (!IsNew || Steps.FirstOrDefault(item => item.Step == Step) is not { } current)
            {
                return null;
            }

            return current.IsOptional
                ? Localizer[current.TextKey] + " " + Localizer[UiStringKeys.DriveForm.StepOptional]
                : Localizer.Format(UiStringKeys.DriveForm.StepCounter, current.Number, Steps.Count(item => !item.IsOptional));
        }
    }

    /// <inheritdoc />
    /// <remarks>What the current step asks for; the edit form's Options tab has no line (nothing there may be skipped).</remarks>
    public string? HeaderHint => IsEdit && Step == DriveFormStep.Options ? null : Localizer[DriveFormSteps.HintKey(Step)];

    /// <summary>True when the validation summary is shown above the footer: in the edit form, and on the add form's steps that connect.</summary>
    public bool ShowsValidationSummary => ValidationSummary is not null && (IsEdit || IsLastRequiredStep);

    /// <summary>True when a field of the Connection step, the sign-in or the application registration needs attention.</summary>
    public bool ConnectionHasProblem =>
        _fields.Any(candidate => candidate.IsVisible && candidate.HasErrors && !IsAdvancedField(candidate.Field))
        || _fields.OfType<RemoteChoiceFieldViewModel>().Any(candidate => candidate.IsVisible && candidate.IsStatusError)
        || IsApplicationMissing;

    /// <summary>True when the name, the folder or the letter of the Mount step is not acceptable.</summary>
    public bool MountHasProblem => NameError is not null || FolderError is not null || LetterError is not null;

    /// <summary>True when an option, a program access rule or an advanced field of the storage is not acceptable.</summary>
    public bool OptionsHasProblem =>
        Advanced.HasErrors || _fields.Any(candidate => candidate.IsVisible && candidate.HasErrors && IsAdvancedField(candidate.Field));

    /// <summary>The storage's name (the edit form shows it at the top of the Connection tab).</summary>
    public string StorageDisplayName => Descriptor?.DisplayName ?? _base.StorageKey;

    /// <summary>True when the storage has advanced fields of its own (the Options step lists them under the storage's name).</summary>
    public bool HasAdvancedRows => AdvancedRows.Count > 0;

    /// <summary>Raised when a step was opened by Next, Back or a link: the view moves the keyboard focus into it.</summary>
    public event EventHandler? StepEntered;

    private void InitializeSteps()
    {
        bool options = ShowAdvancedOptions;
        List<DriveFormStepViewModel> steps = [];
        int number = 0;
        if (IsNew)
        {
            steps.Add(new DriveFormStepViewModel(DriveFormStep.Storage, ++number, isOptional: false, isNumbered: true));
        }

        steps.Add(new DriveFormStepViewModel(DriveFormStep.Connection, ++number, isOptional: false, isNumbered: IsNew));
        steps.Add(new DriveFormStepViewModel(DriveFormStep.Mount, ++number, isOptional: false, isNumbered: IsNew));
        if (options)
        {
            steps.Add(new DriveFormStepViewModel(DriveFormStep.Options, ++number, isOptional: IsNew, isNumbered: IsNew));
        }

        Steps = steps;
        Step = IsNew ? DriveFormStep.Storage : DriveFormStep.Connection;
        if (IsEdit)
        {
            // Every tab of a stored drive holds stored values: their problems are shown at once.
            _visited.UnionWith(steps.Select(item => item.Step));
        }

        _visited.Add(Step);
        IsAdvancedExpanded = IsEdit;
        UpdateSteps();
    }

    private int IndexOf(DriveFormStep step)
    {
        for (int index = 0; index < Steps.Count; index++)
        {
            if (Steps[index].Step == step)
            {
                return index;
            }
        }

        return -1;
    }

    private bool CanGoNext()
    {
        int index = IndexOf(Step);

        // On the storage step the chosen storage must be visible: a search that hides it must not let Next
        // continue with a storage the list no longer shows.
        bool chosenIsShown = Step != DriveFormStep.Storage || Gallery?.ListSelection is not null;
        return IsNew && HasDescriptor && chosenIsShown && index >= 0 && index < IndexOf(DriveFormStep.Mount);
    }

    /// <summary>The add form's Next: from Storage to Connection, from Connection to Mount (Enter runs it on those steps).</summary>
    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void NextStep() => ShowStep(Steps[IndexOf(Step) + 1].Step, moveFocus: true);

    private bool CanGoBack() => IndexOf(Step) > 0;

    /// <summary>Back: the step before the current one. Nothing typed is lost.</summary>
    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void PreviousStep() => ShowStep(Steps[IndexOf(Step) - 1].Step, moveFocus: true);

    private bool CanGoToStep(DriveFormStep step) => IndexOf(step) >= 0 && (step == DriveFormStep.Storage || HasDescriptor);

    /// <summary>Opens a step directly (the step list): any step of the form once a storage is chosen.</summary>
    /// <param name="step">The step.</param>
    [RelayCommand(CanExecute = nameof(CanGoToStep))]
    private void GoToStep(DriveFormStep step) => ShowStep(step, moveFocus: true);

    private bool CanShowMoreOptions() => ShowsMoreOptions && HasDescriptor;

    /// <summary>The Mount step's "More options" link: opens the optional Options step.</summary>
    [RelayCommand(CanExecute = nameof(CanShowMoreOptions))]
    private void MoreOptions() => ShowStep(DriveFormStep.Options, moveFocus: true);

    private void ShowStep(DriveFormStep step, bool moveFocus)
    {
        if (IndexOf(step) < 0)
        {
            return;
        }

        Step = step;
        if (moveFocus)
        {
            StepEntered?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnStepChanged(DriveFormStep value)
    {
        _visited.Add(value);
        if (value is DriveFormStep.Mount or DriveFormStep.Options)
        {
            // Connect is offered from here: a problem of any earlier step now matters, visited or skipped.
            _visited.UnionWith(Steps.Where(item => !item.IsOptional).Select(item => item.Step));
        }

        if (value == DriveFormStep.Options)
        {
            IsAdvancedExpanded = true;
        }

        UpdateSteps();
    }

    /// <summary>Refreshes the marks of the step list: current, finished, problem, enabled, the chosen storage.</summary>
    private void UpdateSteps()
    {
        int current = IndexOf(Step);
        for (int index = 0; index < Steps.Count; index++)
        {
            DriveFormStepViewModel item = Steps[index];
            item.IsCurrent = index == current;
            item.IsEnabled = item.Step == DriveFormStep.Storage || HasDescriptor;
            item.HasProblem = !item.IsCurrent && _visited.Contains(item.Step) && item.Step switch
            {
                DriveFormStep.Connection => ConnectionHasProblem,
                DriveFormStep.Mount => MountHasProblem,
                DriveFormStep.Options => OptionsHasProblem,
                _ => false,
            };
            item.IsFinished = IsNew && !item.IsOptional && index < current && !item.HasProblem;
            // The chosen storage under "Storage": once the step is left, and on the step itself when the list has no
            // entry for it (a kind asked for by key that the list does not offer).
            item.Detail = item.Step == DriveFormStep.Storage && (!item.IsCurrent || (Descriptor is not null && Gallery?.SelectedTile?.Key != Descriptor.Key))
                ? Descriptor?.DisplayName
                : null;
        }

        OnPropertyChanged(nameof(ConnectionHasProblem));
        OnPropertyChanged(nameof(MountHasProblem));
        OnPropertyChanged(nameof(OptionsHasProblem));
        OnPropertyChanged(nameof(ShowsValidationSummary));
        OnPropertyChanged(nameof(HasAdvancedRows));
        OnPropertyChanged(nameof(StorageDisplayName));
        NextStepCommand.NotifyCanExecuteChanged();
        PreviousStepCommand.NotifyCanExecuteChanged();
        GoToStepCommand.NotifyCanExecuteChanged();
        MoreOptionsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The add form's filled button: Next before the Mount step, Connect on Mount and Options; the edit form's OK.</summary>
    public override ICommand? PrimaryCommand => IsNew ? (IsLastRequiredStep ? ConnectCommand : NextStepCommand) : OkCommand;
}

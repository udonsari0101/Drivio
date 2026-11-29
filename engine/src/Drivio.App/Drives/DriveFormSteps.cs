using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>The steps of the add-drive wizard (docs/UI.md, "Add and edit drive"); the edit form shows the last three as tabs.</summary>
internal enum DriveFormStep
{
    /// <summary>Choose the storage kind (add only).</summary>
    Storage = 0,

    /// <summary>The storage's own fields: address, account, sign-in, remote folder.</summary>
    Connection = 1,

    /// <summary>Name, mount point and how the drive is used, as questions.</summary>
    Mount = 2,

    /// <summary>Transfers, files, quick operations, programs and the storage's advanced fields (optional in add).</summary>
    Options = 3,
}

/// <summary>One entry of the wizard's step list (or of the edit form's tab list).</summary>
internal sealed partial class DriveFormStepViewModel : ObservableObject
{
    /// <summary>Creates the entry.</summary>
    /// <param name="step">The step.</param>
    /// <param name="number">The step's number in the list (1-based).</param>
    /// <param name="isOptional">True for a step that may be skipped (Options in the add wizard).</param>
    /// <param name="isNumbered">True in the wizard (numbers, check marks); false for the edit form's tabs.</param>
    public DriveFormStepViewModel(DriveFormStep step, int number, bool isOptional, bool isNumbered)
    {
        Step = step;
        Number = number;
        IsOptional = isOptional;
        IsNumbered = isNumbered;
    }

    /// <summary>The step.</summary>
    public DriveFormStep Step { get; }

    /// <summary>The step's number in the list (1-based).</summary>
    public int Number { get; }

    /// <summary>True for a step that may be skipped: the list shows "(optional)" after its name.</summary>
    public bool IsOptional { get; }

    /// <summary>True in the add wizard: the entry shows its number, or a check mark once finished.</summary>
    public bool IsNumbered { get; }

    /// <summary>The string key of the step's name.</summary>
    public string TextKey => DriveFormSteps.TextKey(Step);

    /// <summary>The automation id of the entry: <c>DriveForm_Step_&lt;Step&gt;</c>.</summary>
    public string AutomationId => "DriveForm_Step_" + Step;

    /// <summary>True while the step is shown.</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>True for a step of the wizard that was passed (the list shows a check mark).</summary>
    [ObservableProperty]
    public partial bool IsFinished { get; set; }

    /// <summary>True when the step has a problem to look at (the list shows a warning mark).</summary>
    [ObservableProperty]
    public partial bool HasProblem { get; set; }

    /// <summary>True when the step can be opened (every step once a storage is chosen).</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = true;

    /// <summary>A short detail after the name: the chosen storage on the Storage step; <see langword="null"/> for none.</summary>
    [ObservableProperty]
    public partial string? Detail { get; set; }

    /// <summary>The visible label: what a screen reader announces for the entry (never the type name).</summary>
    /// <returns>The step's name in the language in force.</returns>
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];
}

/// <summary>Texts of the steps.</summary>
internal static class DriveFormSteps
{
    /// <summary>The string key of a step's name.</summary>
    /// <param name="step">The step.</param>
    /// <returns>The key.</returns>
    public static string TextKey(DriveFormStep step) => step switch
    {
        DriveFormStep.Storage => UiStringKeys.DriveForm.StepStorage,
        DriveFormStep.Connection => UiStringKeys.DriveForm.StepConnection,
        DriveFormStep.Mount => UiStringKeys.DriveForm.StepMount,
        _ => UiStringKeys.DriveForm.StepOptions,
    };

    /// <summary>The string key of the line under the title while a step is shown.</summary>
    /// <param name="step">The step.</param>
    /// <returns>The key.</returns>
    public static string HintKey(DriveFormStep step) => step switch
    {
        DriveFormStep.Storage => UiStringKeys.DriveForm.StepStorageHint,
        DriveFormStep.Connection => UiStringKeys.DriveForm.StepConnectionHint,
        DriveFormStep.Mount => UiStringKeys.DriveForm.StepMountHint,
        _ => UiStringKeys.DriveForm.StepOptionsHint,
    };
}

/// <summary>
/// Moves the keyboard focus into a step when the wizard shows it: to the first enabled, visible control that takes
/// the focus (an input, a choice, a list or a button) inside the element this is attached to. Attach it to the
/// panel that holds the steps' content and set it to the form's view model.
/// </summary>
internal static class StepFocus
{
    /// <summary>The form whose <see cref="DriveFormViewModel.StepEntered"/> moves the focus.</summary>
    public static readonly DependencyProperty FormProperty = DependencyProperty.RegisterAttached(
        "Form", typeof(DriveFormViewModel), typeof(StepFocus), new PropertyMetadata(null, OnFormChanged));

    private static readonly DependencyProperty HandlerProperty = DependencyProperty.RegisterAttached(
        "Handler", typeof(EventHandler<EventArgs>), typeof(StepFocus), new PropertyMetadata(null));

    /// <summary>Gets the form.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The form.</returns>
    public static DriveFormViewModel? GetForm(DependencyObject element) => (DriveFormViewModel?)element.GetValue(FormProperty);

    /// <summary>Sets the form.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The form.</param>
    public static void SetForm(DependencyObject element, DriveFormViewModel? value) => element.SetValue(FormProperty, value);

    private static void OnFormChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        if (e.OldValue is DriveFormViewModel old)
        {
            WeakEventManager<DriveFormViewModel, EventArgs>.RemoveHandler(old, nameof(DriveFormViewModel.StepEntered), Handler(element));
        }

        if (e.NewValue is DriveFormViewModel form)
        {
            WeakEventManager<DriveFormViewModel, EventArgs>.AddHandler(form, nameof(DriveFormViewModel.StepEntered), Handler(element));
        }
    }

    private static EventHandler<EventArgs> Handler(FrameworkElement element)
    {
        if (element.GetValue(HandlerProperty) is EventHandler<EventArgs> existing)
        {
            return existing;
        }

        EventHandler<EventArgs> handler = (_, _) => element.Dispatcher.BeginInvoke(
            () =>
            {
                // The focus already in a visible control of the new step stays where it is.
                if (element.IsKeyboardFocusWithin && System.Windows.Input.Keyboard.FocusedElement is UIElement { IsVisible: true })
                {
                    return;
                }

                // The steps that ask for values start at their first input; the others at their first control.
                bool inputFirst = GetForm(element)?.Step is DriveFormStep.Connection or DriveFormStep.Mount;
                (inputFirst ? FindFirst(element, inputsOnly: true) ?? FindFirst(element, inputsOnly: false) : FindFirst(element, inputsOnly: false))?.Focus();
            },
            System.Windows.Threading.DispatcherPriority.Input);
        element.SetValue(HandlerProperty, handler);
        return handler;
    }

    private static Control? FindFirst(DependencyObject root, bool inputsOnly)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is UIElement { IsVisible: false })
            {
                continue;
            }

            bool candidate = inputsOnly
                ? child is TextBoxBase { IsReadOnly: false } or PasswordBox or ComboBox
                : child is TextBoxBase or PasswordBox or Selector or ButtonBase;
            if (candidate && child is Control { IsEnabled: true, Focusable: true, IsTabStop: true } control)
            {
                return control;
            }

            if (FindFirst(child, inputsOnly) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

/// <summary>Keeps a list's selected entry in view: when the list is shown and whenever the selection changes (the storage list opens on the remembered storage).</summary>
internal static class SelectionInView
{
    /// <summary>Turns the behaviour on for a list.</summary>
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SelectionInView), new PropertyMetadata(false, OnIsEnabledChanged));

    /// <summary>Gets whether the behaviour is on.</summary>
    /// <param name="element">The list.</param>
    /// <returns>The value.</returns>
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    /// <summary>Sets whether the behaviour is on.</summary>
    /// <param name="element">The list.</param>
    /// <param name="value">The value.</param>
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        list.SelectionChanged -= OnSelectionChanged;
        list.IsVisibleChanged -= OnIsVisibleChanged;
        if (e.NewValue is true)
        {
            list.SelectionChanged += OnSelectionChanged;
            list.IsVisibleChanged += OnIsVisibleChanged;
        }
    }

    private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => Show((ListBox)sender);

    private static void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Show((ListBox)sender);
        }
    }

    private static void Show(ListBox list)
    {
        if (list.SelectedItem is { } selected && list.IsVisible)
        {
            list.Dispatcher.BeginInvoke(() => list.ScrollIntoView(selected), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }
}

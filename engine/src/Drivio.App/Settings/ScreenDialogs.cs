using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MahApps.Metro.Controls;
using MahApps.Metro.Controls.Dialogs;
using Microsoft.Extensions.Logging;
using Drivio.App.Hosting;
using Drivio.App.Lock;
using Drivio.App.Shell;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>
/// Shows the in-window dialogs of the settings, tools and lock screens (PIN set-up, application registration,
/// export, import, import report) modally over the main window's content, as the shell's dialog service does
/// for its own dialogs. The main window is shown first when it is hidden.
/// </summary>
internal interface IScreenDialogHost
{
    /// <summary>Shows a dialog and waits for its result.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="create">Creates the dialog with the settings of this host.</param>
    /// <returns>The dialog's result.</returns>
    Task<T> ShowAsync<T>(Func<MetroDialogSettings, ScreenDialog<T>> create);

    /// <summary>Closes the dialog on screen as cancelled (the application locks); nothing happens when none is open.</summary>
    void CancelOpen();
}

/// <summary>The host over the main window.</summary>
internal sealed class MetroScreenDialogHost : IScreenDialogHost
{
    private readonly MainWindow _window;
    private readonly IMainWindowController _controller;
    private readonly bool _animations;
    private readonly ILogger _logger;

    /// <summary>Creates the host.</summary>
    /// <param name="window">The main window.</param>
    /// <param name="controller">Shows the window when it is hidden.</param>
    /// <param name="plan">The start plan (no animations for automation and self-test runs).</param>
    /// <param name="logger">Logging.</param>
    public MetroScreenDialogHost(MainWindow window, IMainWindowController controller, StartupPlan plan, ILogger<MetroScreenDialogHost> logger)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(logger);
        _window = window;
        _controller = controller;
        _animations = !plan.NoAnimations;
        _logger = logger;
    }

    /// <summary>The dialog on screen, for the self-test; <see langword="null"/> when none is.</summary>
    internal IScreenDialog? OpenDialog { get; private set; }

    /// <inheritdoc />
    public async Task<T> ShowAsync<T>(Func<MetroDialogSettings, ScreenDialog<T>> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        _controller.ShowAndActivate();
        var settings = new MetroDialogSettings
        {
            AnimateShow = _animations,
            AnimateHide = _animations,
            ColorScheme = MetroDialogColorScheme.Theme,
            MaximumBodyHeight = 460,
        };
        ScreenDialog<T> dialog = create(settings);
        OpenDialog = dialog;
        try
        {
            await _window.ShowMetroDialogAsync(dialog, settings).ConfigureAwait(true);
            T result = await dialog.Result.ConfigureAwait(true);
            await _window.HideMetroDialogAsync(dialog, settings).ConfigureAwait(true);
            return result;
        }
        catch (InvalidOperationException exception)
        {
            // The window refused the dialog (it is closing, or another dialog is in the way).
            _logger.LogWarning(exception, "A dialog could not be shown.");
            dialog.Cancel();
            return await dialog.Result.ConfigureAwait(true);
        }
        finally
        {
            OpenDialog = null;
        }
    }

    /// <inheritdoc />
    public void CancelOpen() => OpenDialog?.Cancel();
}

/// <summary>A dialog of the screens that can be cancelled from outside.</summary>
internal interface IScreenDialog
{
    /// <summary>Closes the dialog as cancelled.</summary>
    void Cancel();
}

/// <summary>
/// The base of the in-window dialogs of the screens: an explanation, the dialog's own controls, a line for
/// problems, and OK / Cancel on the trailing side (the primary action first, Cancel last). OK runs
/// <see cref="AcceptAsync"/>, which either completes the dialog or shows a problem and keeps it open. The frame
/// is the shell's dialog frame (<c>Drivio.Dialog</c>: a centred box with 6 DIP corners); colours come from the
/// theme tokens.
/// </summary>
/// <typeparam name="T">The result type; Cancel completes with <see cref="CancelResult"/>.</typeparam>
internal abstract class ScreenDialog<T> : CustomDialog, IScreenDialog
{
    private readonly TaskCompletionSource<T> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TextBlock _problem;
    private readonly Button _ok;
    private readonly Button _cancel;
    private bool _busy;

    /// <summary>Creates the frame.</summary>
    /// <param name="settings">The dialog settings.</param>
    /// <param name="localizer">The texts of the buttons.</param>
    /// <param name="title">The title.</param>
    /// <param name="automationId">The automation id of the dialog (<c>Dialog_&lt;name&gt;</c>).</param>
    /// <param name="okText">The caption of the OK button; <see langword="null"/> for "OK".</param>
    protected ScreenDialog(MetroDialogSettings settings, ILocalizer localizer, string title, string automationId, string? okText = null)
        : base(settings)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        // The kit gives every dialog type its implicit style; a subclass takes the shell's frame by name.
        SetResourceReference(StyleProperty, "Drivio.Dialog");
        Localizer = localizer;
        Title = title;
        AutomationProperties.SetAutomationId(this, automationId);
        AutomationId = automationId;

        Body = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _problem = new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "Drivio.Brushes.Danger");
        AutomationProperties.SetAutomationId(_problem, automationId + "_Problem");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 12) };
        _ok = new Button { Content = okText ?? localizer[UiStringKeys.Common.Ok], IsDefault = true, MinWidth = 80, Style = FindStyle("Drivio.PrimaryButton") };
        AutomationProperties.SetAutomationId(_ok, automationId + "_Ok");
        _ok.Click += async (_, _) => await OnOkAsync().ConfigureAwait(true);
        _cancel = new Button { Content = localizer[UiStringKeys.Common.Cancel], IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), Style = FindStyle("Drivio.Button") };
        AutomationProperties.SetAutomationId(_cancel, automationId + "_Cancel");
        _cancel.Click += (_, _) => Cancel();
        buttons.Children.Add(_ok);
        buttons.Children.Add(_cancel);

        var root = new StackPanel();
        root.Children.Add(Body);
        root.Children.Add(_problem);
        root.Children.Add(buttons);
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 440 };
    }

    /// <summary>Completes when the dialog was accepted or cancelled.</summary>
    public Task<T> Result => _result.Task;

    /// <summary>The automation id of the dialog.</summary>
    public string AutomationId { get; }

    /// <summary>The problem shown, empty when none (for tests and the self-test).</summary>
    public string ProblemText => _problem.Text;

    /// <summary>The texts.</summary>
    protected ILocalizer Localizer { get; }

    /// <summary>The panel the dialog fills with its controls.</summary>
    protected StackPanel Body { get; }

    /// <summary>The result of Cancel.</summary>
    protected abstract T CancelResult { get; }

    /// <inheritdoc />
    public void Cancel() => _result.TrySetResult(CancelResult);

    /// <summary>Runs OK: completes the dialog, or keeps it open with a problem.</summary>
    /// <returns>A task.</returns>
    public async Task OnOkAsync()
    {
        if (_busy || _result.Task.IsCompleted)
        {
            return;
        }

        _busy = true;
        _ok.IsEnabled = false;
        try
        {
            (bool done, T value, string? problem) = await AcceptAsync().ConfigureAwait(true);
            if (done)
            {
                _result.TrySetResult(value);
                return;
            }

            ShowProblem(problem);
        }
        finally
        {
            _busy = false;
            _ok.IsEnabled = true;
        }
    }

    /// <summary>Checks the entries and decides: complete with a value, or stay open with a problem.</summary>
    /// <returns>Whether the dialog completes, its value, and the problem to show when it does not.</returns>
    protected abstract Task<(bool Done, T Value, string? Problem)> AcceptAsync();

    /// <summary>Shows a problem under the controls, or hides the line.</summary>
    /// <param name="problem">The text; <see langword="null"/> or empty hides it.</param>
    protected void ShowProblem(string? problem)
    {
        _problem.Text = problem ?? string.Empty;
        _problem.Visibility = string.IsNullOrEmpty(problem) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Adds an explanation line.</summary>
    /// <param name="text">The text.</param>
    /// <param name="dim">True for a secondary line.</param>
    /// <param name="automationId">The automation id; <see langword="null"/> for none.</param>
    /// <returns>The text block.</returns>
    protected TextBlock AddText(string text, bool dim = false, string? automationId = null)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        if (dim)
        {
            // A secondary line: the secondary text tone at the secondary size, not a faded copy of the text.
            block.FontSize = 12;
            block.SetResourceReference(TextBlock.ForegroundProperty, "Drivio.Brushes.TextSecondary");
        }

        if (automationId is not null)
        {
            AutomationProperties.SetAutomationId(block, automationId);
        }

        Body.Children.Add(block);
        return block;
    }

    /// <summary>Adds a check box.</summary>
    /// <param name="text">The caption.</param>
    /// <param name="isChecked">The initial state.</param>
    /// <param name="automationId">The automation id.</param>
    /// <returns>The check box.</returns>
    protected CheckBox AddCheckBox(string text, bool isChecked, string automationId)
    {
        var box = new CheckBox { Content = text, IsChecked = isChecked, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetAutomationId(box, automationId);
        AutomationProperties.SetName(box, text);
        Body.Children.Add(box);
        return box;
    }

    /// <summary>Adds a masked box with a caption above it.</summary>
    /// <param name="caption">The caption.</param>
    /// <param name="automationId">The automation id.</param>
    /// <param name="digitsOnly">True for a PIN box.</param>
    /// <param name="maxLength">The longest entry; 0 for no limit.</param>
    /// <returns>The box.</returns>
    protected PasswordBox AddSecretBox(string caption, string automationId, bool digitsOnly = false, int maxLength = 0)
    {
        Body.Children.Add(Label(caption));
        var box = new PasswordBox { MaxLength = maxLength, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12), FontSize = digitsOnly ? 16 : 13 };
        TextBoxHelper.SetWatermark(box, caption);
        AutomationProperties.SetAutomationId(box, automationId);
        AutomationProperties.SetName(box, caption);
        if (digitsOnly)
        {
            PinInput.SetIsDigitsOnly(box, true);
        }
        else
        {
            box.Style = FindStyle("Drivio.Settings.Password") ?? FindStyle("MahApps.Styles.PasswordBox.Button.Revealed");
            PasswordRevealToggle.SetEnabled(box, true);
            PasswordBoxAssist.SetNamesRevealedText(box, true);
        }

        Body.Children.Add(box);
        return box;
    }

    /// <summary>Adds a text box with a caption above it.</summary>
    /// <param name="caption">The caption.</param>
    /// <param name="text">The initial text.</param>
    /// <param name="automationId">The automation id.</param>
    /// <returns>The box.</returns>
    protected TextBox AddTextBox(string caption, string text, string automationId)
    {
        Body.Children.Add(Label(caption));
        var box = new TextBox { Text = text, MinWidth = 300, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 12) };
        AutomationProperties.SetAutomationId(box, automationId);
        AutomationProperties.SetName(box, caption);
        Body.Children.Add(box);
        return box;
    }

    /// <summary>A label above an input (labels above inputs; long translations wrap).</summary>
    /// <param name="caption">The text.</param>
    /// <returns>The label.</returns>
    protected static TextBlock Label(string caption)
    {
        var label = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        if (FindStyle("Drivio.FieldLabel") is { } style)
        {
            label.Style = style;
        }

        return label;
    }

    /// <summary>Gives an element a colour of the theme (it follows a theme switch).</summary>
    /// <param name="element">The text.</param>
    /// <param name="token">The token's name (<c>Warning</c>, <c>Danger</c>, <c>TextSecondary</c>).</param>
    protected static void Tint(FrameworkElement element, string token)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetResourceReference(TextBlock.ForegroundProperty, "Drivio.Brushes." + token);
    }

    /// <summary>Finds a style of the application, or <see langword="null"/> outside it.</summary>
    /// <param name="key">The resource key.</param>
    /// <returns>The style.</returns>
    protected static Style? FindStyle(string key) => Application.Current?.TryFindResource(key) as Style;
}

using System.Windows;
using System.Windows.Threading;
using MahApps.Metro.Controls;
using MahApps.Metro.Controls.Dialogs;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Drivio.Localization;
using Drivio.App.Drives;
using Drivio.Core.Drives;
using Drivio.Core.Providers;

namespace Drivio.App.Shell.Dialogs;

/// <summary>
/// The dialogs of the application over the control kit's in-window dialogs (modal over the main window's
/// content) and the operating system's file dialogs. The main window is shown first when it is hidden.
/// </summary>
internal sealed class MetroDialogService : IDialogService
{
    private readonly MetroWindow _window;
    private readonly Action _showAndActivate;
    private readonly ILocalizer _localizer;
    private readonly ILogger _logger;
    private readonly bool _animations;

    /// <summary>Creates the service.</summary>
    /// <param name="window">The main window that hosts the dialogs.</param>
    /// <param name="controller">Shows the window when it is hidden.</param>
    /// <param name="localizer">The texts of the default buttons and titles.</param>
    /// <param name="animations">Whether dialogs animate (off for automation and self-test runs).</param>
    /// <param name="logger">Logging.</param>
    public MetroDialogService(MainWindow window, IMainWindowController controller, ILocalizer localizer, bool animations, ILogger logger)
        : this(window, (controller ?? throw new ArgumentNullException(nameof(controller))).ShowAndActivate, localizer, animations, logger)
    {
    }

    private MetroDialogService(MetroWindow window, Action showAndActivate, ILocalizer localizer, bool animations, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(logger);
        _window = window;
        _showAndActivate = showAndActivate;
        _localizer = localizer;
        _animations = animations;
        _logger = logger;
    }

    /// <summary>Uses the same prompts with a different window when that window is modal.</summary>
    internal MetroDialogService ForWindow(MetroWindow window) =>
        new(window, () => window.Activate(), _localizer, _animations, _logger);

    /// <summary>The PIN dialog on screen, for the self-test; <see langword="null"/> when none is.</summary>
    internal PinDialog? OpenPinDialog { get; private set; }

    /// <inheritdoc />
    public Task<DialogButton> ShowMessageAsync(MessageRequest request) => ShowMessageAsync(request, CancellationToken.None);

    /// <inheritdoc />
    public async Task<DialogButton> ShowMessageAsync(MessageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return DialogButton.None;
        }

        _showAndActivate();

        MetroDialogSettings settings = CreateSettings();
        settings.CancellationToken = cancellationToken;
        settings.AffirmativeButtonText = request.PrimaryText ?? _localizer[UiStringKeys.Common.Ok];
        settings.NegativeButtonText = request.SecondaryText ?? _localizer[UiStringKeys.Common.Cancel];
        settings.FirstAuxiliaryButtonText = request.Auxiliary1Text ?? string.Empty;
        settings.SecondAuxiliaryButtonText = request.Auxiliary2Text ?? string.Empty;
        settings.DefaultButtonFocus = request.DefaultButton switch
        {
            DialogButton.Secondary => MessageDialogResult.Negative,
            DialogButton.Auxiliary1 => MessageDialogResult.FirstAuxiliary,
            DialogButton.Auxiliary2 => MessageDialogResult.SecondAuxiliary,
            _ => MessageDialogResult.Affirmative,
        };

        MessageDialogStyle style = request switch
        {
            { SecondaryText: null } => MessageDialogStyle.Affirmative,
            { Auxiliary1Text: null } => MessageDialogStyle.AffirmativeAndNegative,
            { Auxiliary2Text: null } => MessageDialogStyle.AffirmativeAndNegativeAndSingleAuxiliary,
            _ => MessageDialogStyle.AffirmativeAndNegativeAndDoubleAuxiliary,
        };

        // The dialog's template draws the severity's mark before the title (docs/UI.md); the value is inherited
        // from the window while this dialog is open, and the previous one (a dialog underneath) comes back after.
        // The button that cancels goes last in the row (DialogAssist.ArrangesButtons), inherited the same way.
        object previous = _window.ReadLocalValue(DialogAssist.SeverityProperty);
        object previousCancel = _window.ReadLocalValue(DialogAssist.CancelButtonProperty);
        object previousCheckBox = _window.ReadLocalValue(DialogAssist.CheckBoxProperty);
        DialogAssist.SetCheckBox(_window, request.CheckBox);
        DialogAssist.SetSeverity(_window, request.Severity);
        DialogAssist.SetCancelButton(_window, request.CancelButton);
        MessageDialogResult result;
        try
        {
            result = await _window.ShowMessageAsync(
                request.Title ?? GetTitle(request.Severity), Body(request.Message), style, settings).ConfigureAwait(true);
        }
        finally
        {
            Restore(DialogAssist.SeverityProperty, previous);
            Restore(DialogAssist.CancelButtonProperty, previousCancel);
            Restore(DialogAssist.CheckBoxProperty, previousCheckBox);
        }

        return result switch
        {
            MessageDialogResult.Affirmative => DialogButton.Primary,
            MessageDialogResult.Negative => DialogButton.Secondary,
            MessageDialogResult.FirstAuxiliary => DialogButton.Auxiliary1,
            MessageDialogResult.SecondAuxiliary => DialogButton.Auxiliary2,
            _ => DialogButton.None,
        };
    }

    /// <summary>
    /// The body text of an in-window dialog: Korean words are kept whole when it wraps (<see cref="KeepWordsConverter"/>,
    /// as in the details panel), so that a line never breaks inside a word ("삭/제됩니다").
    /// </summary>
    /// <param name="message">The text.</param>
    /// <returns>The text to show.</returns>
    internal static string Body(string? message) => KeepWordsConverter.Join(message) ?? string.Empty;

    /// <inheritdoc />
    public async Task<bool> ConfirmAsync(string title, string message, string? confirmText = null, string? cancelText = null)
    {
        DialogButton choice = await ShowMessageAsync(CreateConfirmRequest(title, message, confirmText, cancelText ?? _localizer[UiStringKeys.Common.Cancel]))
            .ConfigureAwait(true);
        return choice == DialogButton.Primary;
    }

    /// <summary>
    /// The question of <see cref="ConfirmAsync"/>. Every confirmation of the application guards something that cannot
    /// be undone (remove a drive, delete or restore items, revoke a link, discard changes or uploads, clear the cache,
    /// replace the configuration), so it carries the warning mark and the safe choice has the focus and Enter
    /// (docs/UI.md, "Dialogs and prompts"); the confirming button stays first and Cancel last.
    /// </summary>
    /// <param name="title">The title.</param>
    /// <param name="message">The question.</param>
    /// <param name="confirmText">The confirming button's text; <see langword="null"/> for "OK".</param>
    /// <param name="cancelText">The other button's text.</param>
    /// <returns>The request.</returns>
    internal static MessageRequest CreateConfirmRequest(string title, string message, string? confirmText, string cancelText) => new()
    {
        Title = title,
        Message = message,
        Severity = DialogSeverity.Warning,
        PrimaryText = confirmText,
        SecondaryText = cancelText,
        DefaultButton = DialogButton.Secondary,
        CancelButton = DialogButton.Secondary,
    };

    /// <inheritdoc />
    public Task<string?> ShowInputAsync(InputRequest request) => ShowInputAsync(request, CancellationToken.None);

    /// <inheritdoc />
    public async Task<string?> ShowInputAsync(InputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        _showAndActivate();
        if (request.IsSecret)
        {
            CredentialsResult? secret = await ShowCredentialsAsync(
                new CredentialsRequest
                {
                    Title = request.Title,
                    Message = request.Message,
                    SecretOnly = true,
                },
                cancellationToken).ConfigureAwait(true);
            return secret?.Secret;
        }

        MetroDialogSettings settings = CreateSettings();
        settings.CancellationToken = cancellationToken;
        settings.AffirmativeButtonText = request.PrimaryText ?? _localizer[UiStringKeys.Common.Ok];
        settings.NegativeButtonText = _localizer[UiStringKeys.Common.Cancel];
        settings.DefaultText = request.InitialText ?? string.Empty;
        string? text = await _window.ShowInputAsync(request.Title, Body(request.Message), settings).ConfigureAwait(true);
        return cancellationToken.IsCancellationRequested ? null : text;
    }

    /// <inheritdoc />
    public Task<CredentialsResult?> ShowCredentialsAsync(CredentialsRequest request) => ShowCredentialsAsync(request, CancellationToken.None);

    /// <inheritdoc />
    public async Task<CredentialsResult?> ShowCredentialsAsync(CredentialsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        _showAndActivate();
        var settings = new LoginDialogSettings
        {
            AnimateShow = _animations,
            AnimateHide = _animations,
            CancellationToken = cancellationToken,
            InitialUsername = request.InitialAccount ?? string.Empty,
            ShouldHideUsername = request.SecretOnly,
            EnablePasswordPreview = true,
            AffirmativeButtonText = _localizer[UiStringKeys.Common.Ok],
            NegativeButtonText = _localizer[UiStringKeys.Common.Cancel],
            NegativeButtonVisibility = Visibility.Visible,
            RememberCheckBoxVisibility = request.RememberText is null ? Visibility.Collapsed : Visibility.Visible,
            RememberCheckBoxText = request.RememberText ?? string.Empty,
        };

        // MahApps creates and styles the login PasswordBox while the dialog is opening. A later pass
        // covers the case where DialogOpened precedes the password template's first layout.
        bool dialogPending = true;
        EventHandler<DialogStateChangedEventArgs> onOpened = (sender, _) =>
        {
            if (ReferenceEquals(sender, _window))
            {
                PasswordRevealToggle.EnableExistingRevealButtons(_window);
                _window.Dispatcher.BeginInvoke(() =>
                {
                    if (dialogPending && !cancellationToken.IsCancellationRequested)
                    {
                        PasswordRevealToggle.EnableExistingRevealButtons(_window);
                    }
                }, DispatcherPriority.ContextIdle);
            }
        };
        DialogManager.DialogOpened += onOpened;
        LoginDialogData? data;
        try
        {
            data = await _window.ShowLoginAsync(request.Title, Body(request.Message), settings).ConfigureAwait(true);
        }
        finally
        {
            dialogPending = false;
            DialogManager.DialogOpened -= onOpened;
        }
        return data is null || cancellationToken.IsCancellationRequested
            ? null
            : new CredentialsResult(data.Username ?? string.Empty, data.Password ?? string.Empty, data.ShouldRemember);
    }

    /// <inheritdoc />
    public async Task<string?> ShowPinAsync(PinRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _showAndActivate();
        var dialog = new PinDialog(request, _localizer, CreateSettings());
        OpenPinDialog = dialog;
        try
        {
            await _window.ShowMetroDialogAsync(dialog, dialog.DialogSettings).ConfigureAwait(true);
            string? pin = await dialog.WaitForResultAsync().ConfigureAwait(true);
            await _window.HideMetroDialogAsync(dialog, dialog.DialogSettings).ConfigureAwait(true);
            return pin;
        }
        finally
        {
            OpenPinDialog = null;
        }
    }

    /// <inheritdoc />
    public async Task<IProgressHandle> ShowProgressAsync(ProgressRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _showAndActivate();
        MetroDialogSettings settings = CreateSettings();
        settings.NegativeButtonText = _localizer[UiStringKeys.Common.Cancel];
        ProgressDialogController controller = await _window.ShowProgressAsync(request.Title, Body(request.Message), request.Cancellable, settings).ConfigureAwait(true);
        controller.SetIndeterminate();
        return new ProgressHandle(controller, _window.Dispatcher, _localizer);
    }

    /// <inheritdoc />
    public string? PickOpenFile(FileDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dialog = new OpenFileDialog
        {
            Title = request.Title,
            Filter = BuildFilter(request.Filters),
            FileName = request.FileName ?? string.Empty,
            CheckFileExists = true,
        };
        SetInitialDirectory(dialog, request.InitialDirectory);
        return dialog.ShowDialog(GetOwner()) == true ? dialog.FileName : null;
    }

    /// <inheritdoc />
    public string? PickSaveFile(FileDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dialog = new SaveFileDialog
        {
            Title = request.Title,
            Filter = BuildFilter(request.Filters),
            FileName = request.FileName ?? string.Empty,
            DefaultExt = request.DefaultExtension ?? string.Empty,
            AddExtension = request.DefaultExtension is not null,
            OverwritePrompt = true,
        };
        SetInitialDirectory(dialog, request.InitialDirectory);
        return dialog.ShowDialog(GetOwner()) == true ? dialog.FileName : null;
    }

    /// <inheritdoc />
    public string? PickFolder(FileDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dialog = new OpenFolderDialog { Title = request.Title, Multiselect = false };
        if (!string.IsNullOrEmpty(request.InitialDirectory))
        {
            dialog.InitialDirectory = request.InitialDirectory;
        }

        return dialog.ShowDialog(GetOwner()) == true ? dialog.FolderName : null;
    }

    /// <summary>The filter text of a file dialog.</summary>
    /// <param name="filters">The filters.</param>
    /// <returns>For example <c>Language files (*.json)|*.json</c>; empty for none.</returns>
    internal static string BuildFilter(IReadOnlyList<FileFilter> filters) => string.Join(
        "|",
        filters.Select(filter => $"{filter.Description} ({string.Join(";", filter.Patterns)})|{string.Join(";", filter.Patterns)}"));

    DriveIconOptions? IDialogService.PickStorageIcon(ProviderDescriptor? descriptor, DriveIconOptions current) =>
        DriveIconPickerDialog.Pick(GetOwner(), descriptor, current);

    private Window? GetOwner() => _window.IsVisible ? _window : null;

    /// <summary>Puts back a value the window had before a dialog changed it.</summary>
    /// <param name="property">The property.</param>
    /// <param name="previous">The window's local value before (or <see cref="DependencyProperty.UnsetValue"/>).</param>
    private void Restore(DependencyProperty property, object previous)
    {
        if (previous == DependencyProperty.UnsetValue)
        {
            _window.ClearValue(property);
        }
        else
        {
            _window.SetValue(property, previous);
        }
    }

    private static void SetInitialDirectory(FileDialog dialog, string? directory)
    {
        if (!string.IsNullOrEmpty(directory))
        {
            dialog.InitialDirectory = directory;
        }
    }

    /// <summary>
    /// The settings of every dialog: the theme's colours (the kit's theme brushes follow the product's tokens,
    /// Themes/ThemePalette.cs), the product's type sizes (title 16, text and buttons 13) and the product's buttons
    /// (Themes/Shell.xaml restyles the kit's dialog buttons and frames every dialog as a centred box with 6 DIP
    /// corners, Drivio.Dialog.Template). The safe default button is chosen per request.
    /// </summary>
    private MetroDialogSettings CreateSettings() => new()
    {
        AnimateShow = _animations,
        AnimateHide = _animations,
        ColorScheme = MetroDialogColorScheme.Theme,
        // The kit gives the message this as its fixed height (not a maximum): a one-line question became a 360 DIP box.
        // Unset, the text takes its own height and scrolls only when the window is too small for it.
        MaximumBodyHeight = double.NaN,
        DialogTitleFontSize = DialogTitleFontSize,
        DialogMessageFontSize = DialogTextFontSize,
        DialogButtonFontSize = DialogTextFontSize,
    };

    /// <summary>The size of a dialog's title (docs/UI.md, Type).</summary>
    internal const double DialogTitleFontSize = 16;

    /// <summary>The size of a dialog's text and buttons.</summary>
    internal const double DialogTextFontSize = 13;

    private string GetTitle(DialogSeverity severity) => severity switch
    {
        DialogSeverity.Error => _localizer[UiStringKeys.Dialog.ErrorTitle],
        DialogSeverity.Warning => _localizer[UiStringKeys.Dialog.WarningTitle],
        DialogSeverity.Question => _localizer[UiStringKeys.Dialog.ConfirmTitle],
        _ => _localizer[UiStringKeys.Dialog.InformationTitle],
    };

    /// <summary>An open progress dialog; every member may be called from any thread.</summary>
    private sealed class ProgressHandle : IProgressHandle
    {
        private readonly ProgressDialogController _controller;
        private readonly Dispatcher _dispatcher;
        private readonly CancellationTokenSource _cancelled = new();
        private int _closed;

        public ProgressHandle(ProgressDialogController controller, Dispatcher dispatcher, ILocalizer localizer)
        {
            _controller = controller;
            _dispatcher = dispatcher;
            _controller.Canceled += (_, _) =>
            {
                _controller.SetMessage(Body(localizer[UiStringKeys.Dialog.ProgressCancelling]));
                _cancelled.Cancel();
            };
        }

        public CancellationToken Cancelled => _cancelled.Token;

        public void SetProgress(double fraction) => Run(() => _controller.SetProgress(Math.Clamp(fraction, 0, 1)));

        public void SetIndeterminate() => Run(_controller.SetIndeterminate);

        public void SetMessage(string message) => Run(() => _controller.SetMessage(Body(message)));

        public async Task CloseAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            await _dispatcher.InvokeAsync(() => _controller.CloseAsync()).Task.Unwrap().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await CloseAsync().ConfigureAwait(false);
            _cancelled.Dispose();
        }

        private void Run(Action action)
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                _dispatcher.BeginInvoke(action);
            }
        }
    }
}

using Drivio.Core.Drives;
using Drivio.Core.Providers;

namespace Drivio.App.Shell.Dialogs;

/// <summary>How serious a message is; decides its title and icon.</summary>
public enum DialogSeverity
{
    /// <summary>Information.</summary>
    Information = 0,

    /// <summary>Something the user should know; nothing is lost.</summary>
    Warning = 1,

    /// <summary>Something failed.</summary>
    Error = 2,

    /// <summary>A question.</summary>
    Question = 3,
}

/// <summary>The button the user chose in a message dialog.</summary>
public enum DialogButton
{
    /// <summary>The dialog was closed without a choice (Escape, or the application closed it).</summary>
    None = 0,

    /// <summary>The primary (affirmative) button.</summary>
    Primary = 1,

    /// <summary>The secondary (negative) button.</summary>
    Secondary = 2,

    /// <summary>The first auxiliary button.</summary>
    Auxiliary1 = 3,

    /// <summary>The second auxiliary button.</summary>
    Auxiliary2 = 4,
}

/// <summary>An optional check box scoped to a single message dialog.</summary>
public sealed class DialogCheckBox(string caption)
{
    /// <summary>Caption shown beside the check box.</summary>
    public string Caption { get; } = caption;

    /// <summary>Whether the user checked the box.</summary>
    public bool IsChecked { get; set; }
}

/// <summary>A message dialog with up to four buttons. Texts are final texts (already localised).</summary>
public sealed record MessageRequest
{
    /// <summary>The title; <see langword="null"/> for the default title of <see cref="Severity"/>.</summary>
    public string? Title { get; init; }

    /// <summary>The message.</summary>
    public required string Message { get; init; }

    /// <summary>An optional check box read by the caller after the dialog closes.</summary>
    public DialogCheckBox? CheckBox { get; init; }

    /// <summary>How serious it is.</summary>
    public DialogSeverity Severity { get; init; }

    /// <summary>The primary button's text; <see langword="null"/> for "OK".</summary>
    public string? PrimaryText { get; init; }

    /// <summary>The secondary button's text; <see langword="null"/> for no secondary button.</summary>
    public string? SecondaryText { get; init; }

    /// <summary>The first auxiliary button's text; <see langword="null"/> for none.</summary>
    public string? Auxiliary1Text { get; init; }

    /// <summary>The second auxiliary button's text; <see langword="null"/> for none (requires <see cref="Auxiliary1Text"/>).</summary>
    public string? Auxiliary2Text { get; init; }

    /// <summary>The button that has the focus at first. Default <see cref="DialogButton.Primary"/>.</summary>
    public DialogButton DefaultButton { get; init; } = DialogButton.Primary;

    /// <summary>
    /// The button that cancels (Cancel, Reject, Deny, No): it comes last in the row, after the primary action and the
    /// auxiliary buttons (docs/UI.md, "Dialogs and prompts"). Default <see cref="DialogButton.Secondary"/>.
    /// </summary>
    public DialogButton CancelButton { get; init; } = DialogButton.Secondary;
}

/// <summary>A single-line input dialog.</summary>
public sealed record InputRequest
{
    /// <summary>The title.</summary>
    public required string Title { get; init; }

    /// <summary>The explanation above the box.</summary>
    public required string Message { get; init; }

    /// <summary>The text the box starts with.</summary>
    public string? InitialText { get; init; }

    /// <summary>True for a masked box (the answer is confidential and never logged).</summary>
    public bool IsSecret { get; init; }

    /// <summary>The primary button's text; <see langword="null"/> for "OK".</summary>
    public string? PrimaryText { get; init; }
}

/// <summary>A dialog that asks for an account and a secret.</summary>
public sealed record CredentialsRequest
{
    /// <summary>The title.</summary>
    public required string Title { get; init; }

    /// <summary>The explanation.</summary>
    public required string Message { get; init; }

    /// <summary>The account the box starts with.</summary>
    public string? InitialAccount { get; init; }

    /// <summary>True when only the secret is asked for.</summary>
    public bool SecretOnly { get; init; }

    /// <summary>The caption of the "remember" check box; <see langword="null"/> for none.</summary>
    public string? RememberText { get; init; }
}

/// <summary>What the user typed into a credentials dialog. Confidential: never logged.</summary>
/// <param name="Account">The account; empty when only the secret was asked for.</param>
/// <param name="Secret">The secret.</param>
/// <param name="Remember">Whether the "remember" box was ticked.</param>
public sealed record CredentialsResult(string Account, string Secret, bool Remember)
{
    /// <summary>Hides the secret.</summary>
    /// <returns>A text without the secret.</returns>
    public override string ToString() => $"CredentialsResult {{ Account = {Account}, Remember = {Remember} }}";
}

/// <summary>A dialog that asks for a PIN (digits only).</summary>
public sealed record PinRequest
{
    /// <summary>The title.</summary>
    public required string Title { get; init; }

    /// <summary>The explanation.</summary>
    public required string Message { get; init; }

    /// <summary>True for the set-up form with a second box that must match.</summary>
    public bool Confirm { get; init; }

    /// <summary>
    /// Checks the entry (or both entries) before the dialog closes; returns the text of the problem, or
    /// <see langword="null"/> when the entry is acceptable. <see langword="null"/> accepts every entry.
    /// </summary>
    public Func<string, string?, string?>? Validate { get; init; }
}

/// <summary>A progress dialog: determinate or indeterminate, optionally cancellable.</summary>
public sealed record ProgressRequest
{
    /// <summary>The title.</summary>
    public required string Title { get; init; }

    /// <summary>The message under the title.</summary>
    public required string Message { get; init; }

    /// <summary>True when the dialog has a cancel button.</summary>
    public bool Cancellable { get; init; }
}

/// <summary>An open progress dialog. Every member may be called from any thread.</summary>
public interface IProgressHandle : IAsyncDisposable
{
    /// <summary>Signalled when the user pressed cancel.</summary>
    CancellationToken Cancelled { get; }

    /// <summary>Shows a fraction (0 to 1).</summary>
    /// <param name="fraction">The fraction done.</param>
    void SetProgress(double fraction);

    /// <summary>Shows an unknown amount of progress.</summary>
    void SetIndeterminate();

    /// <summary>Replaces the message.</summary>
    /// <param name="message">The new message.</param>
    void SetMessage(string message);

    /// <summary>Closes the dialog.</summary>
    /// <returns>A task that completes when the dialog is gone.</returns>
    Task CloseAsync();
}

/// <summary>A filter of a file dialog.</summary>
/// <param name="Description">What the files are (localised).</param>
/// <param name="Patterns">The patterns, for example <c>*.json</c>.</param>
public sealed record FileFilter(string Description, IReadOnlyList<string> Patterns);

/// <summary>A file or folder dialog of the operating system.</summary>
public sealed record FileDialogRequest
{
    /// <summary>The title.</summary>
    public required string Title { get; init; }

    /// <summary>The folder to start in; <see langword="null"/> for the dialog's own choice.</summary>
    public string? InitialDirectory { get; init; }

    /// <summary>The file name to propose (save dialogs).</summary>
    public string? FileName { get; init; }

    /// <summary>The filters; empty for every file.</summary>
    public IReadOnlyList<FileFilter> Filters { get; init; } = [];

    /// <summary>The extension added when the user types none (save dialogs), without the dot.</summary>
    public string? DefaultExtension { get; init; }
}

/// <summary>
/// The dialogs of the application, view-model first: a view model asks for a dialog and awaits the answer;
/// tests replace the service. All in-window dialogs are modal over the main window's content; the main window
/// is shown first when it is hidden. Members are called on the user-interface thread.
/// </summary>
public interface IDialogService
{
    internal DriveIconOptions? PickStorageIcon(ProviderDescriptor? descriptor, DriveIconOptions current) => null;

    /// <summary>Shows a message with up to four buttons.</summary>
    /// <param name="request">The message.</param>
    /// <returns>The button chosen.</returns>
    Task<DialogButton> ShowMessageAsync(MessageRequest request);

    /// <summary>
    /// Shows a message with up to four buttons that closes by itself when <paramref name="cancellationToken"/>
    /// is cancelled - a question the engine withdrew (UIS-035) - and then answers <see cref="DialogButton.None"/>.
    /// </summary>
    /// <param name="request">The message.</param>
    /// <param name="cancellationToken">Closes the dialog unanswered.</param>
    /// <returns>The button chosen; <see cref="DialogButton.None"/> when the dialog was closed by the token.</returns>
    Task<DialogButton> ShowMessageAsync(MessageRequest request, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromResult(DialogButton.None) : ShowMessageAsync(request);

    /// <summary>
    /// Asks before something that cannot be undone (remove, delete, revoke, discard, replace): a warning with the
    /// confirming button first and Cancel last, where Cancel has the focus, so Enter does not confirm.
    /// </summary>
    /// <param name="title">The title.</param>
    /// <param name="message">The question.</param>
    /// <param name="confirmText">The text of the confirming button; <see langword="null"/> for "OK".</param>
    /// <param name="cancelText">The text of the other button; <see langword="null"/> for "Cancel".</param>
    /// <returns><see langword="true"/> when the user confirmed.</returns>
    Task<bool> ConfirmAsync(string title, string message, string? confirmText = null, string? cancelText = null);

    /// <summary>Asks for one line of text.</summary>
    /// <param name="request">The question.</param>
    /// <returns>The text; <see langword="null"/> when the user cancelled.</returns>
    Task<string?> ShowInputAsync(InputRequest request);

    /// <summary>Asks for one line of text; the dialog closes unanswered when <paramref name="cancellationToken"/> is cancelled.</summary>
    /// <param name="request">The question.</param>
    /// <param name="cancellationToken">Closes the dialog unanswered.</param>
    /// <returns>The text; <see langword="null"/> when the user cancelled or the token closed the dialog.</returns>
    Task<string?> ShowInputAsync(InputRequest request, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromResult<string?>(null) : ShowInputAsync(request);

    /// <summary>Asks for an account and a secret.</summary>
    /// <param name="request">The question.</param>
    /// <returns>The answer; <see langword="null"/> when the user cancelled.</returns>
    Task<CredentialsResult?> ShowCredentialsAsync(CredentialsRequest request);

    /// <summary>Asks for an account and a secret; the dialog closes unanswered when <paramref name="cancellationToken"/> is cancelled.</summary>
    /// <param name="request">The question.</param>
    /// <param name="cancellationToken">Closes the dialog unanswered.</param>
    /// <returns>The answer; <see langword="null"/> when the user cancelled or the token closed the dialog.</returns>
    Task<CredentialsResult?> ShowCredentialsAsync(CredentialsRequest request, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromResult<CredentialsResult?>(null) : ShowCredentialsAsync(request);

    /// <summary>Asks for a PIN.</summary>
    /// <param name="request">The question.</param>
    /// <returns>The PIN; <see langword="null"/> when the user cancelled.</returns>
    Task<string?> ShowPinAsync(PinRequest request);

    /// <summary>Shows a progress dialog.</summary>
    /// <param name="request">The dialog.</param>
    /// <returns>The open dialog; close it when the work is done.</returns>
    Task<IProgressHandle> ShowProgressAsync(ProgressRequest request);

    /// <summary>Lets the user pick a file to open.</summary>
    /// <param name="request">The dialog.</param>
    /// <returns>The path; <see langword="null"/> when the user cancelled.</returns>
    string? PickOpenFile(FileDialogRequest request);

    /// <summary>Lets the user pick a file to save to.</summary>
    /// <param name="request">The dialog.</param>
    /// <returns>The path; <see langword="null"/> when the user cancelled.</returns>
    string? PickSaveFile(FileDialogRequest request);

    /// <summary>Lets the user pick a folder.</summary>
    /// <param name="request">The dialog.</param>
    /// <returns>The path; <see langword="null"/> when the user cancelled.</returns>
    string? PickFolder(FileDialogRequest request);
}

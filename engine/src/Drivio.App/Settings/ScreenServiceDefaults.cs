using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Shell;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Hosting;

namespace Drivio.App.Settings;

/// <summary>
/// The services the settings, tools and lock screens take from the container, with safe stand-ins for a host
/// that has no window (the shell's tests compose the screens without dialogs, clock or environment): no dialog
/// can be shown there, so every question is answered "cancel".
/// </summary>
internal static class ScreenServiceDefaults
{
    /// <summary>The user-interface thread: the container's, or the dispatcher of the running application (or of this thread).</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The dispatcher seam.</returns>
    public static IUiDispatcher Ui(IServiceProvider provider) =>
        provider.GetService<IUiDispatcher>() ?? new WpfUiDispatcher(Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);

    /// <summary>The clock: the container's, or the system clock.</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The clock.</returns>
    public static TimeProvider Time(IServiceProvider provider) => provider.GetService<TimeProvider>() ?? TimeProvider.System;

    /// <summary>The shell's dialogs: the container's, or a stand-in that cancels every question.</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The dialogs.</returns>
    public static IDialogService Dialogs(IServiceProvider provider) => provider.GetService<IDialogService>() ?? new UnavailableDialogs();

    /// <summary>Logging: the container's factory, or none.</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The logger factory.</returns>
    public static ILoggerFactory Logging(IServiceProvider provider) => provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;

    /// <summary>The process environment: the container's, or the one detected for a plain command line.</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The environment.</returns>
    public static AppEnvironment Environment(IServiceProvider provider) =>
        provider.GetService<AppEnvironment>() ?? AppEnvironment.Detect(CommandLineParser.ParseApp([]), null);

    /// <summary>The host of the screens' dialogs: over the main window when the container has one, otherwise one that cancels every dialog.</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The host.</returns>
    public static IScreenDialogHost DialogHost(IServiceProvider provider) =>
        provider.GetService<MainWindow>() is { } window && provider.GetService<IMainWindowController>() is { } controller
            ? new MetroScreenDialogHost(
                window,
                controller,
                provider.GetService<StartupPlan>() ?? StartupPlan.Create(CommandLineParser.ParseApp([]), _ => null, false, System.Environment.ProcessId),
                Logging(provider).CreateLogger<MetroScreenDialogHost>())
            : new UnavailableScreenDialogHost();
}

/// <summary>A dialog host for a process without a window: every dialog ends as cancelled at once.</summary>
internal sealed class UnavailableScreenDialogHost : IScreenDialogHost
{
    /// <inheritdoc />
    public Task<T> ShowAsync<T>(Func<MahApps.Metro.Controls.Dialogs.MetroDialogSettings, ScreenDialog<T>> create) => Task.FromResult(default(T)!);

    /// <inheritdoc />
    public void CancelOpen()
    {
    }
}

/// <summary>The shell's dialogs for a process without a window: every question is answered "cancel", every picker returns nothing.</summary>
internal sealed class UnavailableDialogs : IDialogService
{
    /// <inheritdoc />
    public Task<DialogButton> ShowMessageAsync(MessageRequest request) => Task.FromResult(DialogButton.None);

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string title, string message, string? confirmText = null, string? cancelText = null) => Task.FromResult(false);

    /// <inheritdoc />
    public Task<string?> ShowInputAsync(InputRequest request) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<CredentialsResult?> ShowCredentialsAsync(CredentialsRequest request) => Task.FromResult<CredentialsResult?>(null);

    /// <inheritdoc />
    public Task<string?> ShowPinAsync(PinRequest request) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<IProgressHandle> ShowProgressAsync(ProgressRequest request) => Task.FromResult<IProgressHandle>(new SilentProgress());

    /// <inheritdoc />
    public string? PickOpenFile(FileDialogRequest request) => null;

    /// <inheritdoc />
    public string? PickSaveFile(FileDialogRequest request) => null;

    /// <inheritdoc />
    public string? PickFolder(FileDialogRequest request) => null;

    private sealed class SilentProgress : IProgressHandle
    {
        public CancellationToken Cancelled => CancellationToken.None;

        public void SetProgress(double fraction)
        {
        }

        public void SetIndeterminate()
        {
        }

        public void SetMessage(string message)
        {
        }

        public Task CloseAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

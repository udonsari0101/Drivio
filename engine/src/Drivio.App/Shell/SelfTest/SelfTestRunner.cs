using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Localization;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Navigation;
using Drivio.App.Themes;
using Drivio.App.Tray;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Localization;
using WinForms = System.Windows.Forms;

namespace Drivio.App.Shell.SelfTest;

/// <summary>The outcome of one self-test section.</summary>
internal sealed record SelfTestSectionResult
{
    /// <summary>The section's name.</summary>
    public required string Name { get; init; }

    /// <summary>Whether it passed.</summary>
    public required bool Passed { get; init; }

    /// <summary>The screenshot's file name; <see langword="null"/> when none was taken.</summary>
    public string? Screenshot { get; init; }

    /// <summary>What went wrong; <see langword="null"/> when it passed.</summary>
    public string? Error { get; init; }

    /// <summary>Further facts (state, counts).</summary>
    public IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>();
}

/// <summary>The result file of a self-test run (<c>selftest-result.json</c>).</summary>
internal sealed record SelfTestReport
{
    /// <summary>The product version.</summary>
    public required string ProductVersion { get; init; }

    /// <summary>The culture of the texts.</summary>
    public required string Culture { get; init; }

    /// <summary>The engine used.</summary>
    public required string Engine { get; init; }

    /// <summary>When the run started (UTC).</summary>
    public required DateTimeOffset StartedUtc { get; init; }

    /// <summary>How long the run took, in milliseconds.</summary>
    public long ElapsedMilliseconds { get; init; }

    /// <summary>Whether every section passed.</summary>
    public required bool Passed { get; init; }

    /// <summary>The sections in the order they ran.</summary>
    public required IReadOnlyList<SelfTestSectionResult> Sections { get; init; }

    /// <summary>Unhandled errors seen during the run.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>
/// The self-test (<c>--selftest</c>, CLI-003): drives the real window through every content state and every
/// page, takes a picture of the window at each step (in both themes and at the compact width too), checks the
/// automation ids, writes the pictures and a JSON result into the output folder, and ends the process with the
/// result as its exit code.
/// </summary>
/// <remarks>
/// Content states that depend on the engine (locked, saving, blocked, unavailable) are shown by forcing the
/// view model's state, so that every screen is photographed whatever engine the run uses. The window is set to
/// its default size first, so that the pictures do not depend on the screen. Sections can be chosen with
/// <c>--selftest-only</c>; the names are those of <see cref="AllSections"/>.
/// </remarks>
internal sealed class SelfTestRunner
{
    /// <summary>The file name of the result.</summary>
    public const string ResultFileName = "selftest-result.json";

    /// <summary>The fake-engine self-test's optional simulated WPF scale, in integer percent.</summary>
    internal const string VisualScaleVariable = "DRIVIO_SELFTEST_VISUAL_SCALE";

    /// <summary>The sections in the order they run.</summary>
    public static readonly IReadOnlyList<string> AllSections =
    [
        "start", "list", "empty", "connecting", "unavailable", "blocked", "locked", "saving",
        "add", "add-connection", "add-mount", "add-options", "folderpicker", "edit", "settings", "tools", "monitor", "keyboard",
        "dialog", "tray", "language", "automation", "themes", "compact", "details",
    ];

    /// <summary>The window size of the <c>compact</c> section, below <see cref="ShellLayout.CompactWidth"/>.</summary>
    internal static readonly Size CompactSize = new(700, 600);

    private static readonly TimeSpan OverallTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan EngineWait = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Application _application;
    private readonly IServiceProvider _services;
    private readonly SelfTestOptions _options;
    private readonly AppEnvironment _environment;
    private readonly ILogger _logger;
    private readonly List<SelfTestSectionResult> _results = [];
    private readonly List<string> _errors = [];
    private string _directory = string.Empty;
    private int? _visualScale;

    /// <summary>Creates the runner.</summary>
    /// <param name="application">The application.</param>
    /// <param name="services">The services.</param>
    /// <param name="options">The options of the run.</param>
    /// <param name="environment">The process environment.</param>
    /// <param name="logger">Logging.</param>
    public SelfTestRunner(Application application, IServiceProvider services, SelfTestOptions options, AppEnvironment environment, ILogger logger)
    {
        _application = application;
        _services = services;
        _options = options;
        _environment = environment;
        _logger = logger;
    }

    /// <summary>Records an unhandled error; it fails the run.</summary>
    /// <param name="exception">The error.</param>
    public void RecordError(Exception exception) => _errors.Add(exception.GetType().Name + ": " + exception.Message);

    /// <summary>Runs the self-test on the user-interface thread and ends the process.</summary>
    /// <returns>A task.</returns>
    public async Task RunAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var timeout = new DispatcherTimer { Interval = OverallTimeout };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            _logger.LogError("The self-test did not finish within {Timeout}.", OverallTimeout);
            _errors.Add("timeout");
            Finish(started, stopwatch, ExitCodes.SelfTestFailed);
        };
        timeout.Start();

        bool passed;
        try
        {
            _directory = Path.GetFullPath(_options.OutputDirectory
                ?? Path.Combine(_environment.Paths.LogsDirectory, "selftest-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
            Directory.CreateDirectory(_directory);
            await RunSectionsAsync().ConfigureAwait(true);
            passed = _results.All(result => result.Passed) && _errors.Count == 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The self-test failed.");
            _errors.Add(exception.GetType().Name + ": " + exception.Message);
            passed = false;
        }

        timeout.Stop();
        Finish(started, stopwatch, passed ? ExitCodes.Success : ExitCodes.SelfTestFailed);
    }

    private bool IsSelected(string section) =>
        _options.Sections.Count == 0 || section == "start" || _options.Sections.Contains(section, StringComparer.OrdinalIgnoreCase);

    private async Task RunSectionsAsync()
    {
        MainWindow window = _services.GetRequiredService<MainWindow>();
        MainWindowViewModel viewModel = _services.GetRequiredService<MainWindowViewModel>();
        EngineSession session = _services.GetRequiredService<EngineSession>();
        NavigationService navigation = _services.GetRequiredService<NavigationService>();
        IShellHost host = _services.GetRequiredService<IShellHost>();

        host.ShowMainWindow();
        window.Topmost = true;
        SetDefaultSize(window);
        await WaitForEngineAsync(session).ConfigureAwait(true);

        DpiScale windowDpi = VisualTreeHelper.GetDpi(window);
        _visualScale = GetVisualScale(session.SourceKind);

        await RunAsync("start", window, NoAction, () =>
        {
            Check(window.IsVisible, "the window is not visible");
            Check(Math.Abs(window.ActualWidth - ShellLayout.DefaultWidth) < 1 && Math.Abs(window.ActualHeight - ShellLayout.DefaultHeight) < 1,
                $"the window is {window.ActualWidth} x {window.ActualHeight}");
            Check(window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip, "the window cannot be resized");
            Check(window.ShowMinButton && window.ShowMaxRestoreButton, "the window offers no minimise or maximise");
            Check(window.MinWidth == ShellLayout.MinWidth && window.MinHeight == ShellLayout.MinHeight, $"the minimum size is {window.MinWidth} x {window.MinHeight}");
            DpiScale visualDpi = VisualTreeHelper.GetDpi(window);
            return Details(("connection", session.ConnectionState.ToString()), ("state", viewModel.ContentState.ToString()),
                ("drives", session.Drives.Count.ToString(CultureInfo.InvariantCulture)),
                ("windowScale", FormatScale(windowDpi)), ("visualScale", FormatScale(visualDpi)),
                ("visualScaleSimulated", (_visualScale is not null).ToString(CultureInfo.InvariantCulture)));
        }).ConfigureAwait(true);

        foreach ((string name, ShellContentState state) in new[]
        {
            ("list", ShellContentState.DriveList), ("empty", ShellContentState.Empty), ("connecting", ShellContentState.EngineConnecting),
            ("unavailable", ShellContentState.EngineUnavailable), ("blocked", ShellContentState.Blocked), ("locked", ShellContentState.Locked),
            ("saving", ShellContentState.Saving),
        })
        {
            IDrivioEngine? sampleEngine = name == "list" && session.SourceKind == EngineSourceKind.Fake ? session.Engine : null;
            Guid? sampleId = sampleEngine is null ? null : session.Drives.FirstOrDefault()?.Definition.Id;
            bool connectedSample = false;
            await RunAsync(name, window, async () =>
            {
                if (viewModel.LockScreen is Drivio.App.Lock.LockScreenViewModel lockScreen)
                {
                    // The forced lock screen has no engine lock behind it; it shows the idle lock's reason line.
                    lockScreen.SampleReason = state == ShellContentState.Locked ? Drivio.Core.Security.LockReason.Idle : null;
                }

                viewModel.ForceContentState(state);
                if (sampleEngine is not null && sampleId is { } id)
                {
                    var options = new DriveConnectOptions { Interactive = false, OpenFileManager = false };
                    DriveOperationResult result = await sampleEngine.Drives.ConnectAsync(id, options, CancellationToken.None).ConfigureAwait(true);
                    Check(result.Drive?.Status.IsConnected == true, "the sample drive could not connect");
                    connectedSample = true;
                }
            }, () =>
            {
                Check(viewModel.ContentState == state, $"the content shows {viewModel.ContentState}");
                int connected = session.Drives.Count(drive => drive.Status.IsConnected);
                Check(!connectedSample || connected == 1, "the list did not show both connected and disconnected drives");
                return Details(("state", state.ToString()), ("connectedDrives", connected.ToString(CultureInfo.InvariantCulture)));
            }, after: async () =>
            {
                if (connectedSample && sampleEngine is not null && sampleId is { } id)
                {
                    DriveOperationResult result = await sampleEngine.Drives.DisconnectAsync(id, null, CancellationToken.None).ConfigureAwait(true);
                    Check(result.Drive?.Status.State == DriveState.Disconnected, "the sample drive did not disconnect");
                }
            }).ConfigureAwait(true);
        }

        viewModel.ForceContentState(ShellContentState.DriveList);
        Guid driveId = session.Drives.FirstOrDefault()?.Definition.Id ?? Guid.NewGuid();
        await RunFlyoutAsync("add", window, navigation, () => navigation.OpenAddDriveAsync(), FlyoutKind.AddDrive).ConfigureAwait(true);
        foreach ((string name, Drivio.App.Drives.DriveFormStep step) in new[]
        {
            ("add-connection", Drivio.App.Drives.DriveFormStep.Connection),
            ("add-mount", Drivio.App.Drives.DriveFormStep.Mount),
            ("add-options", Drivio.App.Drives.DriveFormStep.Options),
        })
        {
            await RunWizardStepAsync(name, window, navigation, step).ConfigureAwait(true);
        }

        if (IsSelected("folderpicker"))
        {
            // A cloud storage kind with its folder sources (tabs), and - with the development engine - a few folders
            // in the draft's store, so that the screenshot shows a filled list rather than the empty state.
            Task<Drivio.Core.Providers.RemoteFolderLink?>? picker = null;
            int seeded = 0;
            await RunAsync("folderpicker", window, async () =>
            {
                await navigation.OpenAddDriveAsync().ConfigureAwait(true);
                Guid draftId = Guid.NewGuid();
                seeded = SeedFolders(session.Engine, draftId, SelfTestFolders);
                Drivio.Core.Providers.ProviderDescriptor descriptor = Drivio.Core.Providers.StorageCatalog.Find(Drivio.Core.Providers.StorageKeys.Dropbox)
                    ?? throw new InvalidOperationException("The catalogue has no Dropbox entry.");
                Drivio.Core.Providers.ProviderField? folder = descriptor.Fields.FirstOrDefault(field => field.Kind == Drivio.Core.Providers.ProviderFieldKind.RemoteFolder);
                var draft = new DriveDraft
                {
                    Definition = new DriveDefinition { Id = draftId, Name = "Self-test", StorageKey = descriptor.Key },
                    IsNew = true,
                };
                picker = navigation.OpenFolderPickerAsync(new FolderPickerRequest
                {
                    Draft = draft,
                    FieldKey = folder?.Key ?? Drivio.Core.Providers.FieldKeys.Folder,
                    Sources = folder?.FolderSources ?? [],
                });
                await WaitForFoldersAsync(navigation, seeded).ConfigureAwait(true);
            }, () =>
            {
                Check(navigation.CurrentKind == FlyoutKind.FolderPicker, $"the visible page is {navigation.CurrentKind}");
                CheckPageHost(window, FlyoutKind.FolderPicker);
                int shown = (navigation.Current as Drivio.App.Drives.FolderPickerViewModel)?.Folders.Count ?? 0;
                Check(seeded == 0 || shown >= seeded, $"the picker shows {shown} of {seeded} folders");
                return Details(
                    ("flyout", navigation.CurrentKind?.ToString() ?? "none"),
                    ("storage", Drivio.Core.Providers.StorageKeys.Dropbox),
                    ("folders", shown.ToString(CultureInfo.InvariantCulture)));
            }).ConfigureAwait(true);
            await navigation.CloseAsync().ConfigureAwait(true);
            if (picker is not null)
            {
                await picker.ConfigureAwait(true);
            }

            Check(navigation.CurrentKind == FlyoutKind.AddDrive, "the picker did not return to the add form");
            await navigation.CloseAsync().ConfigureAwait(true);
        }

        await RunFlyoutAsync("edit", window, navigation, () => navigation.OpenEditDriveAsync(driveId), FlyoutKind.EditDrive).ConfigureAwait(true);
        await RunFlyoutAsync("settings", window, navigation, () => navigation.OpenSettingsAsync(), FlyoutKind.Settings).ConfigureAwait(true);
        await RunFlyoutAsync("tools", window, navigation, () => navigation.OpenToolsAsync(), FlyoutKind.Tools).ConfigureAwait(true);
        await RunFlyoutAsync("monitor", window, navigation, () => navigation.OpenMonitorAsync(MonitorView.PendingUploads), FlyoutKind.Monitor).ConfigureAwait(true);

        if (IsSelected("keyboard"))
        {
            await RunAsync("keyboard", window, async () =>
            {
                await navigation.OpenSettingsAsync().ConfigureAwait(true);
                bool closed = viewModel.HandleKey(ShellKeyCommand.CloseFlyout);
                await IdleAsync().ConfigureAwait(true);
                Check(closed && !navigation.IsFlyoutOpen, "Escape did not close the page");
                Check(window.PageHosts.All(pageHost => !pageHost.IsVisible), "a page host is still visible");
            }, () => Details(("escape", "closes the page"))).ConfigureAwait(true);
        }

        if (IsSelected("dialog"))
        {
            MetroDialogService dialogs = _services.GetRequiredService<MetroDialogService>();
            Task<string?>? pin = null;
            await RunAsync("dialog", window, async () =>
            {
                pin = dialogs.ShowPinAsync(new PinRequest
                {
                    Title = _services.GetRequiredService<ILocalizer>()[Drivio.Core.Security.SecurityStringKeys.Pin.SetupTitle],
                    Message = _services.GetRequiredService<ILocalizer>().Format(Drivio.Core.Security.SecurityStringKeys.Pin.Rules, Drivio.Core.Security.PinPolicy.MinLength, Drivio.Core.Security.PinPolicy.MaxLength),
                    Confirm = true,
                });
                await Task.Delay(400).ConfigureAwait(true);
            }, () =>
            {
                Check(dialogs.OpenPinDialog is not null, "the PIN dialog did not open");
                return null;
            }).ConfigureAwait(true);
            dialogs.OpenPinDialog?.Cancel();
            if (pin is not null)
            {
                await pin.ConfigureAwait(true);
            }

            await CaptureMessageDialogAsync(window, dialogs, session).ConfigureAwait(true);
        }

        if (IsSelected("tray"))
        {
            await RunTraySectionAsync().ConfigureAwait(true);
        }

        if (IsSelected("language"))
        {
            await RunLanguageSectionAsync(window).ConfigureAwait(true);
        }

        if (IsSelected("automation"))
        {
            await RunAutomationSectionAsync(window, viewModel, navigation).ConfigureAwait(true);
        }

        if (IsSelected("themes"))
        {
            await RunThemesSectionAsync(window, viewModel, navigation).ConfigureAwait(true);
        }

        await RunAsync("compact", window, async () =>
        {
            viewModel.ForceContentState(ShellContentState.DriveList);
            window.Width = CompactSize.Width;
            window.Height = CompactSize.Height;
            await IdleAsync().ConfigureAwait(true);
        }, () =>
        {
            Check(Math.Abs(window.ActualWidth - CompactSize.Width) < 1 && Math.Abs(window.ActualHeight - CompactSize.Height) < 1,
                $"the window is {window.ActualWidth} x {window.ActualHeight}");
            Check(viewModel.IsCompact, "the window does not report the compact layout");
            return Details(("width", window.ActualWidth.ToString(CultureInfo.InvariantCulture)), ("compact", viewModel.IsCompact.ToString(CultureInfo.InvariantCulture)));
        }, after: () =>
        {
            SetDefaultSize(window);
            return Task.CompletedTask;
        }).ConfigureAwait(true);

        if (IsSelected("details"))
        {
            await RunDetailsSectionAsync(window, viewModel, session).ConfigureAwait(true);
        }

        viewModel.ForceContentState(null);
    }

    /// <summary>
    /// A message dialog of the control kit as the product frames it (dialog-message.png, beside the PIN dialog of
    /// dialog.png): the question before a drive is removed, with its mark, its text and the 28 DIP button row
    /// (Remove first, Cancel last). The dialog is closed again without an answer.
    /// </summary>
    private async Task CaptureMessageDialogAsync(MainWindow window, MetroDialogService dialogs, EngineSession session)
    {
        ILocalizer text = _services.GetRequiredService<ILocalizer>();
        string name = session.Drives.FirstOrDefault()?.Definition.Name ?? "Drivio";
        using var close = new CancellationTokenSource();
        // The same request as the confirmation before a drive is removed: the warning mark, Cancel focused.
        Task<DialogButton> answer = dialogs.ShowMessageAsync(
            MetroDialogService.CreateConfirmRequest(
                text[UiStringKeys.Drives.RemoveConfirmTitle],
                text.Format(UiStringKeys.Drives.RemoveConfirmText, name),
                text[DriveStringKeys.Commands.Remove],
                text[UiStringKeys.Common.Cancel]),
            close.Token);
        try
        {
            await Task.Delay(400).ConfigureAwait(true);
            await IdleAsync().ConfigureAwait(true);
            if (_visualScale is { } percent)
            {
                ApplyVisualScale(window, percent);
            }

            TryCapture(window, Path.Combine(_directory, "dialog-message.png"));
        }
        finally
        {
            close.Cancel();
            await answer.ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The drive table and its details with the hard cases (the development engine only): a long name on a folder
    /// mount with a long path, a drive that needs a sign-in and a drive that failed, the failed one selected so that
    /// the details show its error and the suggested actions (details.png); then the same details as the compact
    /// layout's page (details-compact.png). The drives added here are removed afterwards.
    /// </summary>
    private async Task RunDetailsSectionAsync(MainWindow window, MainWindowViewModel viewModel, EngineSession session)
    {
        Drivio.App.Drives.DriveListViewModel list = _services.GetRequiredService<Drivio.App.Drives.DriveListViewModel>();
        IDrivioEngine? engine = session.SourceKind == EngineSourceKind.Fake ? session.Engine : null;
        var added = new List<Guid>();
        Guid failedId = Guid.Empty;
        const string CompactPicture = "details-compact.png";
        await RunAsync("details", window, async () =>
        {
            viewModel.ForceContentState(ShellContentState.DriveList);
            if (engine is null)
            {
                return;
            }

            Drivio.Core.Providers.ProviderDescriptor webDav = Drivio.Core.Providers.StorageCatalog.Get(Drivio.Core.Providers.StorageKeys.WebDav);
            DriveDefinition Sample(string name, char? letter, string? folder, string host, string path)
            {
                DriveDefinition definition = DriveDefinition.CreateNew(webDav, name, DateTimeOffset.UtcNow).WithSettings(
                [
                    new KeyValuePair<string, string?>(Drivio.Core.Providers.FieldKeys.Host, host),
                    new KeyValuePair<string, string?>(Drivio.Core.Providers.FieldKeys.Path, path),
                    new KeyValuePair<string, string?>(Drivio.Core.Providers.FieldKeys.Anonymous, "true"),
                ]);
                return definition with
                {
                    Mount = folder is null
                        ? definition.Mount with { Letter = letter }
                        : definition.Mount with { Target = Drivio.Core.FileSystem.MountTargetKind.Folder, FolderPath = folder, Letter = null },
                };
            }

            DriveDefinition longName = Sample(
                "Marketing and communication team", null,
                @"C:\Users\Public\Drivio\Mounts\Marketing and communication archive of the regional offices",
                "files.example.test", "/departments/marketing-and-communication/archive/2026/regional-offices");
            DriveDefinition signIn = Sample("Personal archive", 'U', null, "personal.example.test", "/");
            DriveDefinition failed = Sample("Customer contracts", 'V', null, "contracts.example.test", "/contracts");
            failedId = failed.Id;
            foreach (DriveDefinition definition in new[] { longName, signIn, failed })
            {
                DriveOperationResult result = await engine.Drives.AddAsync(definition, null, null, CancellationToken.None).ConfigureAwait(true);
                Check(result.Succeeded, $"the sample drive {definition.Name} was not added: {result.Error?.Kind}");
                added.Add(definition.Id);
            }

            var options = new DriveConnectOptions { Interactive = false, OpenFileManager = false };
            if (FailNextConnect(engine, signIn.Id, Drivio.Core.Storage.StorageErrorKind.AuthenticationRequired))
            {
                await engine.Drives.ConnectAsync(signIn.Id, options, CancellationToken.None).ConfigureAwait(true);
            }

            if (FailNextConnect(engine, failed.Id, Drivio.Core.Storage.StorageErrorKind.AccessDenied))
            {
                await engine.Drives.ConnectAsync(failed.Id, options, CancellationToken.None).ConfigureAwait(true);
            }

            await IdleAsync().ConfigureAwait(true);

            // The engine announces the failed connects as notices; the shell may show them as dialogs over the window.
            await DismissDialogsAsync(window).ConfigureAwait(true);
            list.SelectedRow = list.Rows.FirstOrDefault(row => row.Id == failed.Id);
        }, () =>
        {
            Check(viewModel.ContentState == ShellContentState.DriveList, $"the content shows {viewModel.ContentState}");
            AutomationAuditResult audit = AutomationAudit.Inspect(window);
            Check(audit.Passed, $"duplicates: {string.Join(", ", audit.Duplicates)}; missing: {string.Join(", ", audit.Missing)}");
            if (engine is not null)
            {
                Drivio.App.Drives.DriveRowViewModel? failedRow = list.Rows.FirstOrDefault(row => row.Id == failedId);
                Check(failedRow is { Tone: StatusTone.Danger, ErrorActions.Count: > 0 }, "the failed drive does not show its error and actions");
                Check(list.DetailRow == failedRow, "the details do not show the failed drive");
            }

            return Details(("drives", list.Rows.Count.ToString(CultureInfo.InvariantCulture)), ("compactPicture", CompactPicture));
        }, after: async () =>
        {
            try
            {
                window.Width = CompactSize.Width;
                window.Height = CompactSize.Height;
                await IdleAsync().ConfigureAwait(true);
                list.ShowDetailsCommand.Execute(list.SelectedRow);
                await IdleAsync().ConfigureAwait(true);
                if (_visualScale is { } percent)
                {
                    ApplyVisualScale(window, percent);
                }

                TryCapture(window, Path.Combine(_directory, CompactPicture));
                list.CloseDetailsCommand.Execute(null);
            }
            finally
            {
                SetDefaultSize(window);
                foreach (Guid id in added)
                {
                    await engine!.Drives.RemoveAsync(id, null, CancellationToken.None).ConfigureAwait(true);
                }
            }
        }).ConfigureAwait(true);
    }

    /// <summary>Answers the in-window dialogs that are open (their Close or Cancel button, else their only button), at most a few in a row.</summary>
    /// <param name="window">The window.</param>
    /// <returns>A task.</returns>
    private static async Task DismissDialogsAsync(MainWindow window)
    {
        for (int round = 0; round < 4; round++)
        {
            await Task.Delay(150).ConfigureAwait(true);
            await IdleAsync().ConfigureAwait(true);
            if (await MahApps.Metro.Controls.Dialogs.DialogManager.GetCurrentDialogAsync<MahApps.Metro.Controls.Dialogs.BaseMetroDialog>(window).ConfigureAwait(true) is not { } dialog)
            {
                return;
            }

            System.Windows.Controls.Button? answer = FindNamedButton(dialog, "PART_NegativeButton") ?? FindNamedButton(dialog, "PART_AffirmativeButton");
            if (answer is null)
            {
                return;
            }

            var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(answer);
            ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
        }

        static System.Windows.Controls.Button? FindNamedButton(DependencyObject root, string name)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                if (child is System.Windows.Controls.Button { IsVisible: true } button && button.Name == name)
                {
                    return button;
                }

                if (FindNamedButton(child, name) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>Makes the development engine's next connect of a drive fail (its public <c>FailNextConnect(Guid, StorageErrorKind)</c>, reached by reflection).</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="driveId">The drive.</param>
    /// <param name="kind">The failure.</param>
    /// <returns><see langword="true"/> when the engine has the method.</returns>
    private static bool FailNextConnect(IDrivioEngine engine, Guid driveId, Drivio.Core.Storage.StorageErrorKind kind)
    {
        if (engine.GetType().GetMethod("FailNextConnect", [typeof(Guid), typeof(Drivio.Core.Storage.StorageErrorKind)]) is not { } method)
        {
            return false;
        }

        method.Invoke(engine, [driveId, kind]);
        return true;
    }

    /// <summary>Gives the window its default size (the pictures and the layout checks do not depend on the screen).</summary>
    /// <param name="window">The window.</param>
    private static void SetDefaultSize(Window window)
    {
        window.WindowState = WindowState.Normal;
        window.Width = ShellLayout.DefaultWidth;
        window.Height = ShellLayout.DefaultHeight;
        window.UpdateLayout();
    }

    /// <summary>Checks that the host of a page kind is the one visible page host.</summary>
    /// <param name="window">The window.</param>
    /// <param name="kind">The page kind.</param>
    private static void CheckPageHost(MainWindow window, FlyoutKind kind)
    {
        PageHost expected = window.GetPageHost(kind);
        Check(expected.IsVisible, $"the page host of {kind} is not visible");
        Check(window.PageHosts.Count(pageHost => pageHost.IsVisible) == 1, "more than one page host is visible");
    }

    /// <summary>
    /// Shows the list, the add form and the settings in the light and then the dark theme (list-light.png ...
    /// settings-dark.png), checking that the palette follows, and restores the theme of the run.
    /// </summary>
    private async Task RunThemesSectionAsync(MainWindow window, MainWindowViewModel viewModel, NavigationService navigation)
    {
        _logger.LogInformation("Self-test section {Section}.", "themes");
        if (_application is not App app)
        {
            _results.Add(new SelfTestSectionResult { Name = "themes", Passed = false, Error = "the application cannot switch themes" });
            return;
        }

        AppTheme previous = app.SelectedTheme;
        var pictures = new List<string>();
        string? failure = null;
        try
        {
            foreach ((AppTheme theme, string suffix) in new[] { (AppTheme.Light, "light"), (AppTheme.Dark, "dark") })
            {
                bool light = theme == AppTheme.Light;
                app.ApplyTheme(theme);
                viewModel.ForceContentState(ShellContentState.DriveList);
                await IdleAsync().ConfigureAwait(true);
                Check(app.IsLightTheme == light, $"the {suffix} theme was not applied");
                Color canvas = ThemePalette.GetColor(app.TryFindResource, "Canvas", light);
                Check(window.Background is SolidColorBrush { Color: var background } && background == canvas, $"the window background does not follow the {suffix} theme");
                await CaptureThemeAsync(window, "list-" + suffix, pictures).ConfigureAwait(true);

                Check(await navigation.OpenAddDriveAsync().ConfigureAwait(true), "the add form did not open");
                await IdleAsync().ConfigureAwait(true);
                CheckPageHost(window, FlyoutKind.AddDrive);
                await CaptureThemeAsync(window, "add-" + suffix, pictures).ConfigureAwait(true);
                await navigation.CloseAsync().ConfigureAwait(true);

                Check(await navigation.OpenSettingsAsync().ConfigureAwait(true), "the settings did not open");
                await IdleAsync().ConfigureAwait(true);
                CheckPageHost(window, FlyoutKind.Settings);
                await CaptureThemeAsync(window, "settings-" + suffix, pictures).ConfigureAwait(true);
                await navigation.CloseAsync().ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (exception is SelfTestCheckException or InvalidOperationException or IOException or ArgumentException)
        {
            _logger.LogError(exception, "Self-test section {Section} failed.", "themes");
            failure = exception.Message;
            navigation.CloseAll();
        }
        finally
        {
            app.ApplyTheme(previous);
            await IdleAsync().ConfigureAwait(true);
        }

        _results.Add(new SelfTestSectionResult
        {
            Name = "themes",
            Passed = failure is null,
            Screenshot = pictures.FirstOrDefault(),
            Error = failure,
            Details = new Dictionary<string, string>
            {
                ["pictures"] = string.Join(",", pictures),
                ["restored"] = previous.ToString(),
            },
        });
    }

    private async Task CaptureThemeAsync(MainWindow window, string name, List<string> pictures)
    {
        await IdleAsync().ConfigureAwait(true);
        if (_visualScale is { } percent)
        {
            ApplyVisualScale(window, percent);
        }

        string file = name + ".png";
        Capture(window, Path.Combine(_directory, file));
        pictures.Add(file);
    }

    private async Task WaitForEngineAsync(EngineSession session)
    {
        DateTime deadline = DateTime.UtcNow + EngineWait;
        while (DateTime.UtcNow < deadline
            && (session.ConnectionState is EngineConnectionState.NotStarted or EngineConnectionState.Connecting
                || (session.ConnectionState == EngineConnectionState.Connected && !session.Status.IsStarted)))
        {
            await Task.Delay(200).ConfigureAwait(true);
        }

        _logger.LogInformation("Self-test starts with the engine {State}.", session.ConnectionState);
    }

    /// <summary>
    /// Opens the add wizard with WebDAV, fills a sample address and account, and shows one of its later steps
    /// (add-connection.png, add-mount.png, add-options.png).
    /// </summary>
    private Task RunWizardStepAsync(string name, MainWindow window, NavigationService navigation, Drivio.App.Drives.DriveFormStep step) =>
        RunAsync(name, window, async () =>
        {
            Check(await navigation.OpenAddDriveAsync().ConfigureAwait(true), "the add form did not open");
            var form = navigation.Current as Drivio.App.Drives.DriveFormViewModel
                ?? throw new SelfTestCheckException("the add form is not the visible page");
            Check(form.Gallery?.SelectStorage(Drivio.Core.Providers.StorageKeys.WebDav) == true, "WebDAV could not be chosen");
            foreach ((string key, string value) in new[]
            {
                (Drivio.Core.Providers.FieldKeys.Host, "files.example.com"),
                (Drivio.Core.Providers.FieldKeys.Path, "/shared/documents"),
                (Drivio.Core.Providers.FieldKeys.UserName, "team"),
            })
            {
                if (form.Fields.FirstOrDefault(field => field.Key == key) is Drivio.App.Drives.TextFieldViewModel text)
                {
                    text.Text = value;
                }
            }

            form.GoToStepCommand.Execute(step);
            await IdleAsync().ConfigureAwait(true);
        }, () =>
        {
            var form = navigation.Current as Drivio.App.Drives.DriveFormViewModel;
            Check(navigation.CurrentKind == FlyoutKind.AddDrive, $"the visible page is {navigation.CurrentKind}");
            CheckPageHost(window, FlyoutKind.AddDrive);
            Check(form?.Step == step, $"the wizard shows {form?.Step}");
            return Details(("flyout", FlyoutKind.AddDrive.ToString()), ("step", step.ToString()), ("storage", form?.Descriptor?.Key ?? "none"));
        }, after: async () =>
        {
            // The sample values make the form dirty: close without the question.
            if (navigation.Current is Drivio.App.Drives.DriveFormViewModel)
            {
                navigation.CloseAll();
            }

            await IdleAsync().ConfigureAwait(true);
        });

    private Task RunFlyoutAsync(string name, MainWindow window, NavigationService navigation, Func<Task<bool>> open, FlyoutKind kind) =>
        RunAsync(name, window, async () =>
        {
            bool opened = await open().ConfigureAwait(true);
            Check(opened, $"the page {kind} did not open");
        }, () =>
        {
            Check(navigation.CurrentKind == kind, $"the visible page is {navigation.CurrentKind}");
            CheckPageHost(window, kind);
            IFlyoutPage? page = navigation.Current;
            return Details(("flyout", kind.ToString()), ("title", page?.TitleText ?? (page is null ? string.Empty : LocalizationSource.Current[page.TitleKey])));
        }, after: async () => await navigation.CloseAsync().ConfigureAwait(true));

    private async Task RunTraySectionAsync()
    {
        NotifyIconTrayHost tray = _services.GetRequiredService<NotifyIconTrayHost>();
        string file = "tray-menu.png";
        try
        {
            IReadOnlyList<TrayMenuItem> items = tray.Items;
            // docs/UI.md: drives first (or the "no drives" note), then Open Drivio as the bold default entry, the
            // commands, and Exit last; no header row.
            Check(items.Count >= 5 && (items[0].Kind is TrayItemKind.Drive or TrayItemKind.Note) && items[^1].Command == TrayCommand.Exit,
                "the tray menu does not start with the drives and end with Exit");
            Check(items.Count(item => item.IsDefault) == 1 && items.Single(item => item.IsDefault).Command == TrayCommand.Open,
                "Open Drivio is not the one default entry");
            await File.WriteAllTextAsync(Path.Combine(_directory, "tray-menu.json"), JsonSerializer.Serialize(items, JsonOptions)).ConfigureAwait(true);
            bool pictured = TryCaptureTrayMenu(tray, Path.Combine(_directory, file));
            _results.Add(new SelfTestSectionResult
            {
                Name = "tray",
                Passed = true,
                Screenshot = pictured ? file : null,
                Details = Details(("items", items.Count.ToString(CultureInfo.InvariantCulture)), ("tooltip", tray.Tooltip)) ?? new Dictionary<string, string>(),
            });
        }
        catch (Exception exception) when (exception is SelfTestCheckException or IOException or InvalidOperationException)
        {
            _results.Add(new SelfTestSectionResult { Name = "tray", Passed = false, Error = exception.Message });
        }
    }

    private async Task RunLanguageSectionAsync(MainWindow window)
    {
        PresentationApplier presentation = _services.GetRequiredService<PresentationApplier>();
        ILocalizer localizer = _services.GetRequiredService<ILocalizer>();
        if (presentation.CultureOverride is not null)
        {
            _results.Add(new SelfTestSectionResult { Name = "language", Passed = true, Details = new Dictionary<string, string> { ["skipped"] = "--lang forces the language" } });
            return;
        }

        string original = localizer.LanguageName;
        string other = original.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? "en" : "ko";
        string before = localizer[UiStringKeys.TitleBar.Add];
        await RunAsync("language", window, Sync(() => presentation.SelectLanguage(other)), () =>
        {
            string after = localizer[UiStringKeys.TitleBar.Add];
            Check(!string.Equals(before, after, StringComparison.Ordinal), "the title bar text did not change with the language");
            Check(window.Language.IetfLanguageTag.StartsWith(other, StringComparison.OrdinalIgnoreCase), $"the window language is {window.Language.IetfLanguageTag}");
            return Details(("language", other), ("add", after));
        }).ConfigureAwait(true);
        presentation.SelectLanguage(original);
    }

    private async Task RunAutomationSectionAsync(MainWindow window, MainWindowViewModel viewModel, NavigationService navigation)
    {
        var duplicates = new SortedSet<string>(StringComparer.Ordinal);
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (ShellContentState state in Enum.GetValues<ShellContentState>())
        {
            viewModel.ForceContentState(state);
            await IdleAsync().ConfigureAwait(true);
            Collect(AutomationAudit.Inspect(window));
        }

        viewModel.ForceContentState(ShellContentState.DriveList);
        foreach (Func<Task<bool>> open in new Func<Task<bool>>[]
        {
            () => navigation.OpenAddDriveAsync(), () => navigation.OpenSettingsAsync(), () => navigation.OpenToolsAsync(), () => navigation.OpenMonitorAsync(),
        })
        {
            await open().ConfigureAwait(true);
            await IdleAsync().ConfigureAwait(true);
            Collect(AutomationAudit.Inspect(window));
            await navigation.CloseAsync().ConfigureAwait(true);
        }

        bool passed = duplicates.Count == 0 && missing.Count == 0;
        _results.Add(new SelfTestSectionResult
        {
            Name = "automation",
            Passed = passed,
            Error = passed ? null : $"duplicates: {string.Join(", ", duplicates)}; missing: {string.Join(", ", missing)}",
            Details = new Dictionary<string, string> { ["ids"] = count.ToString(CultureInfo.InvariantCulture) },
        });

        void Collect(AutomationAuditResult result)
        {
            count += result.Ids.Count;
            duplicates.UnionWith(result.Duplicates);
            missing.UnionWith(result.Missing);
        }
    }

    private static Task NoAction() => Task.CompletedTask;

    private static Func<Task> Sync(Action action) => () =>
    {
        action();
        return Task.CompletedTask;
    };

    private async Task RunAsync(
        string name, Window window, Func<Task> act, Func<IReadOnlyDictionary<string, string>?> check, Func<Task>? after = null)
    {
        if (!IsSelected(name))
        {
            return;
        }

        _logger.LogInformation("Self-test section {Section}.", name);
        string file = name + ".png";
        try
        {
            await act().ConfigureAwait(true);
            await IdleAsync().ConfigureAwait(true);
            if (_visualScale is { } percent)
            {
                ApplyVisualScale(window, percent);
            }

            IReadOnlyDictionary<string, string>? details = check();
            Capture(window, Path.Combine(_directory, file));
            _results.Add(new SelfTestSectionResult { Name = name, Passed = true, Screenshot = file, Details = details ?? new Dictionary<string, string>() });
        }
        catch (Exception exception) when (exception is SelfTestCheckException or InvalidOperationException or IOException or ArgumentException)
        {
            _logger.LogError(exception, "Self-test section {Section} failed.", name);
            TryCapture(window, Path.Combine(_directory, file));
            _results.Add(new SelfTestSectionResult { Name = name, Passed = false, Screenshot = file, Error = exception.Message });
        }
        finally
        {
            if (after is not null)
            {
                await after().ConfigureAwait(true);
                await IdleAsync().ConfigureAwait(true);
            }
        }
    }

    /// <summary>The folders the folder-picker section puts into the draft's store of the development engine.</summary>
    private static readonly string[] SelfTestFolders = ["Documents", "Photos", "Projects", "Shared"];

    /// <summary>
    /// Puts folders into the in-memory store of a draft when the engine is the development fake engine (it has a
    /// public <c>GetStore(Guid)</c> whose store has <c>CreateFolder(string)</c>); does nothing for another engine.
    /// The application never references the test kit at compile time, so the kit is reached by reflection.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="names">The folder names.</param>
    /// <returns>The number of folders created.</returns>
    internal static int SeedFolders(IDrivioEngine? engine, Guid draftId, IReadOnlyList<string> names)
    {
        if (engine?.GetType().GetMethod("GetStore", [typeof(Guid)]) is not { } getStore
            || getStore.Invoke(engine, [draftId]) is not { } store
            || store.GetType().GetMethod("CreateFolder", [typeof(string)]) is not { } createFolder)
        {
            return 0;
        }

        foreach (string name in names)
        {
            createFolder.Invoke(store, ["/" + name]);
        }

        return names.Count;
    }

    private static async Task WaitForFoldersAsync(NavigationService navigation, int expected)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (navigation.Current is Drivio.App.Drives.FolderPickerViewModel { IsLoading: false } page && page.Folders.Count >= expected)
            {
                return;
            }

            await Task.Delay(100).ConfigureAwait(true);
        }
    }

    private static async Task IdleAsync()
    {
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(250).ConfigureAwait(true);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static int? GetVisualScale(EngineSourceKind engine)
    {
        string? value = Environment.GetEnvironmentVariable(VisualScaleVariable);
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (engine != EngineSourceKind.Fake)
        {
            throw new InvalidOperationException(VisualScaleVariable + " requires the fake-engine self-test.");
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int percent)
            || percent is not (100 or 150 or 200))
        {
            throw new ArgumentException(VisualScaleVariable + " must be 100, 150, or 200.");
        }

        return percent;
    }

    private static string FormatScale(DpiScale dpi) =>
        (dpi.DpiScaleX * 100).ToString("0.##", CultureInfo.InvariantCulture);

    private static void ApplyVisualScale(Window window, int percent)
    {
        double scale = percent / 100.0;
        var dpi = new DpiScale(scale, scale);
        if (PresentationSource.FromVisual(window)?.RootVisual is not { } root)
        {
            throw new InvalidOperationException("No WPF root visual is available for the layout check.");
        }

        // WPF uses this DPI for text measurement and layout rounding. The HWND remains on its actual monitor.
        VisualTreeHelper.SetRootDpi(root, dpi);
        window.InvalidateMeasure();
        window.UpdateLayout();
        Check(VisualTreeHelper.GetDpi(window).DpiScaleX == scale, "the window visual did not adopt the simulated DPI");
        if (window.Content is Visual content)
        {
            Check(VisualTreeHelper.GetDpi(content).DpiScaleX == scale, "the window content did not adopt the simulated DPI");
        }
    }

    /// <summary>Renders the window as it is laid out (title bar, tab strip, pages and status bar included) and writes it as a PNG file.</summary>
    /// <param name="window">The window.</param>
    /// <param name="path">The file.</param>
    internal static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        int width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX));
        int height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY));
        var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (DrawingContext context = backdrop.RenderOpen())
        {
            context.DrawRectangle(window.Background ?? Brushes.Black, null, new Rect(0, 0, window.ActualWidth, window.ActualHeight));
        }

        bitmap.Render(backdrop);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
    }

    private void TryCapture(Window window, string path)
    {
        try
        {
            Capture(window, path);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(exception, "No picture of the failed section.");
        }
    }

    private bool TryCaptureTrayMenu(NotifyIconTrayHost tray, string path)
    {
        WinForms.ContextMenuStrip menu = tray.Menu;
        try
        {
            menu.Show(new System.Drawing.Point(40, 40));
            using var bitmap = new System.Drawing.Bitmap(Math.Max(1, menu.Width), Math.Max(1, menu.Height));
            menu.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height));
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            _logger.LogWarning(exception, "No picture of the tray menu.");
            return false;
        }
        finally
        {
            menu.Close();
        }
    }

    private void Finish(DateTimeOffset started, Stopwatch stopwatch, int exitCode)
    {
        try
        {
            if (_directory.Length > 0)
            {
                var report = new SelfTestReport
                {
                    ProductVersion = _environment.ProductVersion,
                    Culture = LocalizationSource.Current.Localizer.Culture.Name,
                    Engine = _services.GetRequiredService<EngineSession>().SourceKind.ToString(),
                    StartedUtc = started,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
                    Passed = exitCode == ExitCodes.Success,
                    Sections = _results,
                    Errors = _errors,
                };
                File.WriteAllText(Path.Combine(_directory, ResultFileName), JsonSerializer.Serialize(report, JsonOptions));
                _logger.LogInformation("Self-test {Result}: {Directory}", report.Passed ? "passed" : "failed", _directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "The self-test result could not be written.");
            exitCode = ExitCodes.SelfTestFailed;
        }

        _services.GetRequiredService<IMainWindowController>().AllowClose();
        _application.Shutdown(exitCode);
    }

    private static IReadOnlyDictionary<string, string>? Details(params (string Key, string Value)[] entries) =>
        entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static void Check(bool condition, string failure)
    {
        if (!condition)
        {
            throw new SelfTestCheckException(failure);
        }
    }

    /// <summary>A check of the self-test failed.</summary>
    /// <param name="message">What failed.</param>
    private sealed class SelfTestCheckException(string message) : Exception(message);
}

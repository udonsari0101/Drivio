using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Drivio.App.Hosting;
using Drivio.Core.Capabilities;
using Drivio.Localization;

namespace Drivio.App.Drives;

internal sealed partial class DriveFormViewModel
{
    /// <summary>Only a service/elevation capability blocker, with public scope permitted by policy, offers setup.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EnablePublicServiceCommand))]
    public partial bool CanEnablePublicService { get; private set; }

    /// <summary>The technical service or elevation blocker shown below the public-scope choice.</summary>
    [ObservableProperty]
    public partial string PublicServiceReason { get; private set; } = string.Empty;

    /// <summary>The outcome of the optional per-machine service installation.</summary>
    [ObservableProperty]
    public partial string PublicServiceStatus { get; private set; } = string.Empty;

    /// <summary>True while the elevated Windows Installer process or capability refresh is in progress.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EnablePublicServiceCommand))]
    public partial bool IsEnablingPublicService { get; private set; }

    private void UpdatePublicServiceAction(CapabilityAnswer scope, CapabilityAnswer mount, bool policyPermits)
    {
        bool scopeNeedsService = scope.Reason is CapabilityReason.RequiresService or CapabilityReason.RequiresElevation;
        bool mountNeedsService = mount.Reason is CapabilityReason.RequiresService or CapabilityReason.RequiresElevation;
        CanEnablePublicService = policyPermits && (scopeNeedsService || mountNeedsService)
            && (scope.IsAvailable || scopeNeedsService) && (mount.IsAvailable || mountNeedsService);
        PublicServiceReason = CanEnablePublicService
            ? Localizer[CapabilityStringKeys.Reason(scopeNeedsService ? scope.Reason : mount.Reason)]
            : string.Empty;
    }

    private bool CanEnableServiceAction() => CanEnablePublicService && !IsEnablingPublicService;

    /// <summary>Runs only the optional Service feature of this registered MSI; the application stays unelevated.</summary>
    [RelayCommand(CanExecute = nameof(CanEnableServiceAction))]
    private async Task EnablePublicServiceAsync()
    {
        if (!CanEnableServiceAction())
        {
            return;
        }

        if (!TryGetInstalledProductCode(_services.Environment, out Guid productCode))
        {
            PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceSetupRequired];
            return;
        }

        bool confirmed = await _services.Dialogs.ConfirmAsync(
            Localizer[UiStringKeys.DriveForm.PublicServiceEnable],
            Localizer[UiStringKeys.DriveForm.PublicServiceConfirm],
            Localizer[UiStringKeys.DriveForm.PublicServiceEnable],
            Localizer[UiStringKeys.Common.Cancel]).ConfigureAwait(true);
        if (!confirmed || !CanEnableServiceAction())
        {
            return;
        }

        string msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        if (!Path.IsPathFullyQualified(msiexec) || !File.Exists(msiexec))
        {
            PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceSetupRequired];
            return;
        }

        IsEnablingPublicService = true;
        PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceInstalling];
        try
        {
            var start = new ProcessStartInfo(msiexec)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory,
            };
            start.ArgumentList.Add("/i");
            start.ArgumentList.Add(productCode.ToString("B"));
            start.ArgumentList.Add("ADDLOCAL=Service");
            start.ArgumentList.Add("/norestart");
            start.ArgumentList.Add("/qb");
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Windows Installer did not start.");
            await process.WaitForExitAsync(_lifetime.Token).ConfigureAwait(true);

            if (process.ExitCode is 1602 or 1223)
            {
                PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceCancelled];
            }
            else if (process.ExitCode is 1612 or 1706)
            {
                PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceSetupRequired];
            }
            else if (process.ExitCode is not (0 or 3010))
            {
                _logger.LogWarning("Service feature installer exited with code {ExitCode}.", process.ExitCode);
                PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceFailed];
            }
            else
            {
                await RefreshServiceCapabilityAsync(process.ExitCode == 3010, _lifetime.Token).ConfigureAwait(true);
            }
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceCancelled];
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Closing the form stops waiting; it does not terminate Windows Installer.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("Service feature installer failed ({Kind}).", exception.GetType().Name);
            PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceFailed];
        }
        finally
        {
            IsEnablingPublicService = false;
        }
    }

    private async Task RefreshServiceCapabilityAsync(bool restartRequired, CancellationToken cancellationToken)
    {
        if (_services.Session.Engine is not { } engine)
        {
            PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceRestart];
            return;
        }

        for (int attempt = 0; attempt < 15; attempt++)
        {
            MachineFacts facts = await engine.Lifetime.RefreshMachineFactsAsync(cancellationToken).ConfigureAwait(true);
            _profile = new CapabilityProfile(facts);
            ApplyCapabilities();
            Recompute();
            if (facts.ServiceAvailable)
            {
                PublicServiceStatus = Localizer[UiStringKeys.DriveForm.PublicServiceReady];
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(true);
        }

        PublicServiceStatus = Localizer[restartRequired
            ? UiStringKeys.DriveForm.PublicServiceRestart : UiStringKeys.DriveForm.PublicServiceNotReady];
    }

    private static bool TryGetInstalledProductCode(AppEnvironment? environment, out Guid productCode)
    {
        productCode = default;
        if (!OperatingSystem.IsWindows() || environment is null || environment.IsPortable || environment.Instance is not null
            || Environment.ProcessPath is not { } running)
        {
            return false;
        }

        try
        {
            string expected = Path.GetFullPath(Path.Combine(environment.BaseDirectory, "Drivio.App.exe"));
            string[] defaults =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Drivio", "Drivio.App.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Drivio", "Drivio.App.exe"),
            ];
            if (!defaults.Any(path => Path.IsPathFullyQualified(path)
                    && string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase))
                || !string.Equals(Path.GetFullPath(running), expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Drivio\Installation");
            return key?.GetValue("ApplicationPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string registered
                && Path.IsPathFullyQualified(registered)
                && string.Equals(Path.GetFullPath(registered), expected, StringComparison.OrdinalIgnoreCase)
                && key.GetValue("ProductCode", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value
                && Guid.TryParseExact(value, "B", out productCode);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}

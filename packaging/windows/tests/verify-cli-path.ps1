# This test modifies machine PATH only on an ephemeral Windows CI runner.
param([Parameter(Mandatory)][string] $Msi)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') { throw 'Requires a disposable Windows Actions runner.' }
$folder = Join-Path $env:ProgramFiles 'Drivio CLI'
$custom = Join-Path $env:ProgramFiles 'Drivio test installation'
$key = 'HKLM:\SOFTWARE\Drivio\Installation'
$system = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
$kind = $system.GetValueKind('Path')
function MachinePath { $system.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) }
$original = MachinePath
function Install([string] $mode, [string] $file, [string] $options = '') {
    $log = Join-Path $env:RUNNER_TEMP ("path-" + [guid]::NewGuid() + ".log")
    $p = Start-Process msiexec -WindowStyle Hidden -Wait -PassThru -ArgumentList "$mode ""$file"" /qn /norestart /l*v ""$log"" $options"
    if ($p.ExitCode -notin 0,3010) {
        Get-Content $log | Select-String -Pattern 'PlanCliPath|Return value 3' -Context 1,2 | Select-Object -Last 8 | Out-Host
        throw "msiexec $mode failed with $($p.ExitCode)"
    }
}
function Check([int] $entries, [int] $preference, [bool] $owned) {
    $paths = @((MachinePath) -split ';' | Where-Object { [Environment]::ExpandEnvironmentVariables($_.Trim().Trim('"')).TrimEnd('\') -ieq $folder })
    $marker = Get-ItemProperty $key
    if (!$marker.ProductCode -or $marker.RestartManagerDisabledFor -ne $marker.ProductCode) {
        throw 'Missing or stale Restart Manager policy marker for the installed product.'
    }
    if ($paths.Count -ne $entries -or [int]$marker.CliPathFeature -ne $preference -or [bool]$marker.CliPathOwned -ne $owned) {
        throw "PATH count=$($paths.Count), preference=$([int]$marker.CliPathFeature), owned=$($marker.CliPathOwned). Expected $entries/$preference/$owned."
    }
}
function CheckCommand {
    $env:Path = [Environment]::ExpandEnvironmentVariables((MachinePath)) + ';' + [Environment]::GetEnvironmentVariable('Path','User')
    if ((Get-Command drivio -CommandType Application).Source -ne "$folder\drivio.exe") { throw 'New terminal selected the wrong executable.' }
    $expected = [xml](Get-Content -Raw (Join-Path $PSScriptRoot '../../../Version.props'))
    if ((& drivio --version) -ne $expected.Project.PropertyGroup.Version -or $LASTEXITCODE) { throw 'CLI version/exit code mismatch.' }
    $ErrorActionPreference = 'Continue'
    & drivio unknown-command 2>$null
    if ($LASTEXITCODE -eq 0) { throw 'CLI error code was lost.' }
}
# A second product code exercises major-upgrade migration on the real installer.
$upgrade = Join-Path $env:RUNNER_TEMP 'Drivio-path-upgrade.msi'
Copy-Item -LiteralPath $Msi -Destination $upgrade
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($upgrade, 1)
$newId = '{' + [guid]::NewGuid().ToString().ToUpperInvariant() + '}'
$sql = "UPDATE ~Property~ SET ~Value~='$newId' WHERE ~Property~='ProductCode'".Replace('~',[char]96)
$view = $db.OpenView($sql)
$view.Execute()
$view.Close()
$info = $db.SummaryInformation(1)
$info.Property(9) = '{' + [guid]::NewGuid().ToString().ToUpperInvariant() + '}'
$info.Persist()
$db.Commit()
foreach ($o in @($info,$view,$db,$installer)) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($o) }
try {
    Install /i $Msi "INSTALLFOLDER=""$custom"""
    Check 1 1 $true
    CheckCommand
    Install /fa $Msi
    Check 1 1 $true
    Install /i $upgrade
    Check 1 1 $true
    CheckCommand
    Install /x $upgrade
    if ((MachinePath) -cne $original) { throw 'Uninstall changed other PATH entries.' }

    Install /i $Msi 'DRIVIO_INSTALL_CLI_PATH=0'
    Check 0 0 $false
    Install /i $upgrade
    Check 0 0 $false
    Install /x $upgrade

    $manual = $original.TrimEnd(';') + ';"%ProgramFiles%\DRIVIO CLI\"'
    $system.SetValue('Path', $manual, $kind)
    Install /i $Msi
    Check 1 1 $false
    Install /i $upgrade
    Check 1 1 $false
    Install /x $upgrade
    if ((MachinePath) -cne $manual) { throw 'A manually registered path was changed.' }
    $system.SetValue('Path', $original, $kind)

    # Simulate the missing policy marker on pre-0.1.33 installs. A standalone major upgrade
    # must fail before removal, but the guarded Setup EXE must still update this installation.
    Install /i $upgrade "DRIVIO_INSTALL_CLI_PATH=0 INSTALLFOLDER=""$custom"""
    Check 0 0 $false
    Remove-ItemProperty -LiteralPath $key -Name RestartManagerDisabledFor
    $blockedLog = Join-Path $env:RUNNER_TEMP 'drivio-legacy-blocked.log'
    $blocked = Start-Process msiexec -WindowStyle Hidden -Wait -PassThru -ArgumentList "/i ""$Msi"" /qn /norestart /l*v ""$blockedLog"""
    if ($blocked.ExitCode -ne 1603 -or (Get-ItemProperty $key).ProductCode -ne $newId -or
        !(Select-String -LiteralPath $blockedLog -SimpleMatch 'To keep Windows Explorer running' -Quiet)) {
        throw 'Standalone MSI did not safely reject the unguarded legacy upgrade.'
    }

    # Exercise the same unattended upgrade as a clean app exit, including a non-default location.
    $setup = (Get-ChildItem (Split-Path $Msi) -Filter 'Drivio-Setup-*.exe').FullName
    $setupLog = Join-Path $env:RUNNER_TEMP 'drivio-bundle-path.log'
    $p = Start-Process $setup -WindowStyle Hidden -PassThru -ArgumentList "/install /passive /norestart /log ""$setupLog"""
    if (!$p.WaitForExit(300000)) { throw 'Passive update did not finish in five minutes.' }
    if ($p.ExitCode -notin 0,3010) { throw "Bundle install failed with $($p.ExitCode)" }
    if ((Get-ItemProperty $key).ProductCode -eq $newId) { throw 'Setup skipped the legacy upgrade.' }
    if ((Get-ItemProperty $key).ApplicationPath -ne (Join-Path $custom 'Drivio.App.exe')) { throw 'Update changed install location.' }
    Check 0 0 $false
    $p = Start-Process $setup -WindowStyle Hidden -Wait -PassThru -ArgumentList '/uninstall /quiet /norestart'
    if ($p.ExitCode -notin 0,3010) { throw "Bundle removal failed with $($p.ExitCode)" }
    if (Test-Path $key) { # An empty key may remain after removal.
        if ((Get-ItemProperty $key).InstallFolder) { throw 'Bundle did not remove its application package.' }
    }
} finally {
    $system.SetValue('Path', $original, $kind)
    $system.Close()
}
Write-Host 'Passed default PATH, custom folder, repair, upgrade, opt-out, manual entry, bundle detection and removal.'
exit 0

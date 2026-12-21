# Verify the x64 build without executing the installer or changing the machine.
param([Parameter(Mandatory)][string] $BuildPath)
$ErrorActionPreference = 'Stop'
$installer = Join-Path (Resolve-Path -LiteralPath $BuildPath).Path 'installer'
$version = ([xml](Get-Content -LiteralPath "$PSScriptRoot\..\..\..\Version.props" -Raw)).Project.PropertyGroup.Version
$msi = Join-Path $installer "out\Drivio-$version-x64.msi"
$setup = Join-Path $installer "out\Drivio-Setup-$version-x64.exe"
$assets = Get-Content -LiteralPath "$installer\obj\bundle\project.assets.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$nuget = $assets.packageFolders.PSObject.Properties.Name | Select-Object -First 1
$wix = Join-Path $nuget 'wixtoolset.sdk\5.0.2\tools\net472\x64\wix.exe'
$work = Join-Path $installer ('policy-' + [guid]::NewGuid().ToString('N').Substring(0,8))
$ba = Join-Path $work 'ba'
& $wix burn extract $setup -oba $ba -o "$work\packages"
if ($LASTEXITCODE) { throw 'Failed to extract the setup bundle.' }
$embedded = Get-ChildItem -LiteralPath "$work\packages" -Recurse -Filter (Split-Path $msi -Leaf)
if (!$embedded -or (Get-FileHash -LiteralPath $embedded.FullName).Hash -ne (Get-FileHash -LiteralPath $msi).Hash) {
    throw 'The embedded MSI does not match the standalone MSI.'
}
[xml]$manifest = [IO.File]::ReadAllText("$ba\manifest.xml")
$package = $manifest.SelectSingleNode("//*[local-name()='MsiPackage' and @Id='Drivio']")
if (!$package.SelectSingleNode("*[local-name()='MsiProperty' and @Id='DRIVIO_SETUP_GUARDS_RM' and @Value='1']")) {
    throw 'Setup does not signal guarded legacy removal.'
}
if ($package.SelectSingleNode("*[local-name()='RelatedPackage' and @OnlyDetect='yes' and @MaxVersion]")) {
    throw 'Unexpected detection-only upgrade range for older Drivio products.'
}
[xml]$data = [IO.File]::ReadAllText("$ba\BootstrapperApplicationData.xml")
if (!$data.SelectSingleNode("//*[local-name()='WixBalBAFunctions' and @FilePath='Drivio.SetupFocus.dll']")) {
    throw 'Setup is not wired to the files-in-use handler.'
}
[xml]$theme = [IO.File]::ReadAllText("$ba\thm.wxl")
$strings = $theme.WixLocalization.String.Id
if ($strings -contains 'FilesInUseCloseRadioButton') { throw 'Setup offers to shut down the desktop.' }
foreach ($id in 'Title','Label','RetryButton','IgnoreButton','ExitButton','NetfxCloseRadioButton','DontCloseRadioButton') {
    if ($strings -notcontains "FilesInUse$id") { throw "Missing FilesInUse$id" }
}

# A safe MSI session (options=1) only evaluates the compiled condition. No install actions run.
$engine = New-Object -ComObject WindowsInstaller.Installer
$session = $engine.OpenPackage($msi, 1)
$db = $engine.OpenDatabase($msi, 0)
try {
    if ($session.Property('MSIRESTARTMANAGERCONTROL') -cne 'Disable') { throw 'Restart Manager is enabled.' }
    $view = $db.OpenView('SELECT `Condition` FROM `LaunchCondition`')
    $view.Execute()
    $guard = $null
    while ($row = $view.Fetch()) {
        if ($row.StringData(1) -match 'DRIVIO_SETUP_GUARDS_RM') { $guard = $row.StringData(1) }
    }
    $view.Close()
    if (!$guard) { throw 'Missing legacy MSI upgrade guard.' }
    $old = '{07BF388D-49A3-4F1F-87E1-584B33608AD5}' # 0.1.32 x64
    $other = '{F671DBDC-6A1F-48EC-BD57-3E0D33BF02C6}'
    function CheckGuard($name, $related, $marker, $setupFlag, $installed, $expected) {
        $session.Property('WIX_UPGRADE_DETECTED') = $related
        $session.Property('DRIVIO_RM_DISABLED_PRODUCT') = $marker
        $session.Property('DRIVIO_SETUP_GUARDS_RM') = $setupFlag
        $session.Property('Installed') = $installed
        if ($session.EvaluateCondition($guard) -ne $expected) { throw "MSI launch condition failed: $name" }
    }
    CheckGuard fresh '' '' '' '' 1
    CheckGuard legacy $old '' '' '' 0
    CheckGuard stale $old $other '' '' 0
    CheckGuard multiple "$old;$other" $other '' '' 0
    CheckGuard bundle $old '' '1' '' 1
    CheckGuard maintenance $old '' '' '1' 1
    CheckGuard protected $other $other '' '' 1
    Write-Host 'Passed packaged MSI, bundle wiring and seven MSI launch cases.'
} finally {
    foreach ($o in @($view,$db,$session,$engine)) {
        if ($o) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($o) }
    }
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
& "$vs\Common7\Tools\Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
Push-Location -LiteralPath $work
try {
    & cl /nologo /std:c++17 /MT /O1 /EHsc /W4 /WX /external:W0 `
        "/external:I$nuget\wixtoolset.bootstrapperapplicationapi\5.0.2\build\native\include" `
        "/external:I$nuget\wixtoolset.wixstandardbootstrapperapplicationfunctionapi\5.0.2\lib\native\include" `
        "$PSScriptRoot\SetupPolicy.cpp"
    if ($LASTEXITCODE) { throw 'Failed to compile the callback probe.' }
    & "$work\SetupPolicy.exe" "$ba\Drivio.SetupFocus.dll"
    if ($LASTEXITCODE) { throw "Callback probe failed with $LASTEXITCODE." }
} finally { Pop-Location }
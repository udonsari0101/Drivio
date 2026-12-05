#Requires -Version 5.1
<#
.SYNOPSIS
    Builds Drivio-<version>-<architecture>.msi and Drivio-Setup-<version>-<architecture>.exe.

.DESCRIPTION
    1. Reads the product version from the MSBuild properties of the repository (Version.props).
    2. Publishes Drivio.App, Drivio.Host, Drivio.Cli and Drivio.Service (Release, selected Windows RID,
       framework-dependent) and Drivio.ShellExtension (Release, same RID, native AOT).
    3. Stages the App, Host, CLI, Go network helpers, optional service files, shell\Drivio.ShellExtension.dll,
       LICENSE.txt and third-party notices. A file that two executables ship in different builds resolves
       to the higher file version. The build stops when it cannot determine which version is higher.
    4. Downloads the WinFsp MSI listed in prerequisites.psd1 into an ignored folder and checks its pinned SHA-256.
       The .NET Desktop Runtime is not downloaded: the setup program fetches it from Microsoft at install time,
       where it is missing, against the pinned size and SHA-512 (with -EmbedDotNetRuntime it is downloaded,
       checked and embedded instead).
    5. Builds the MSI and the setup bundle with WiX Toolset 5.0.2 (dotnet build; the WiX SDK and extensions
       come from nuget.org, nothing is installed globally). The product icon, assets/icons/drivio.ico,
       must exist (see -AllowMissingIcon).

    Needs Windows, the .NET 10 SDK, and - for the native-AOT shell extension - the Visual Studio C++ build
    tools (MSVC linker and Windows SDK), as every native-AOT publish does. See README.md.

.PARAMETER ArtifactsPath
    The artifacts folder. Default: engine/artifacts. Everything this script writes goes below
    <ArtifactsPath>\installer\, except the downloaded prerequisites.

.PARAMETER Architecture
    Native architecture of the target Windows installation: x64 (default), x86, or arm64. Each build produces
    a separate MSI and setup bundle. The host must have the C++ linker and Windows SDK libraries for this target.

.PARAMETER PrerequisitesPath
    Where the downloaded prerequisite installers are kept between builds. Default: engine/installer/prerequisites
    (ignored by git).

.PARAMETER MsiOnly
    Build the MSI only: no download, no bundle.

.PARAMETER EmbedDotNetRuntime
    Embed the .NET Desktop Runtime installer in the setup program, for installations without internet access.
    The default setup program downloads it from Microsoft when it is needed and redistributes nothing of it.

.PARAMETER AllowMissingIcon
    Build without the product icon when assets/icons/drivio.ico does not exist (Settings > Apps and the
    setup program then show Windows' generic icons). Without this switch a missing icon stops the build.

.PARAMETER PackageSigningCertificateThumbprint
    The thumbprint of a code-signing certificate with a private key in Cert:\CurrentUser\My. When supplied,
    build and sign the optional Windows 11 sparse shell package and include it in the MSI. The certificate's
    subject becomes the package publisher and the App's embedded identity metadata. No certificate is created
    or trusted by this script. Without this parameter, the MSI includes only the classic shell extension.

.PARAMETER CodeSigningCertificateThumbprint
    Thumbprint of the publisher's code-signing certificate in Cert:\CurrentUser\My. Authenticode-signs
    the Drivio EXEs and DLLs, MSI, and both the Burn engine and the final setup bundle.

.PARAMETER UseNativeAotEnvironment
    Use link.exe and lib.exe from PATH and the target libraries from LIB for the shell extension's NativeAOT
    step. Set up a matching MSVC and Windows SDK command environment first. Otherwise the build locates the
    installed Visual Studio component for the target architecture.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1

.EXAMPLE
    pwsh engine/installer/build.ps1 -ArtifactsPath D:\build\drivio -MsiOnly
#>
[CmdletBinding()]
param(
    [string] $ArtifactsPath,
    [string] $PrerequisitesPath,
    [ValidateSet('x64', 'x86', 'arm64')] [string] $Architecture = 'x64',
    [switch] $MsiOnly,
    [switch] $EmbedDotNetRuntime,
    [switch] $AllowMissingIcon,
    [string] $PackageSigningCertificateThumbprint,
    [string] $CodeSigningCertificateThumbprint = $env:DRIVIO_CODE_SIGNING_CERTIFICATE_THUMBPRINT,
    [switch] $UseNativeAotEnvironment
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 downloads very slowly while it draws a progress bar.
$ProgressPreference = 'SilentlyContinue'

$InstallerRoot = $PSScriptRoot
$DrivioRoot = Split-Path -Parent $InstallerRoot
$RepositoryRoot = Split-Path -Parent $DrivioRoot
. (Join-Path $RepositoryRoot 'packaging/windows/CodeSigning.ps1')
$codeSigning = Get-DrivioSigningContext $CodeSigningCertificateThumbprint
$runtimeId = "win-$Architecture"
$nativeMachine = @{ x86 = 332; x64 = 34404; arm64 = 43620 }[$Architecture]

if (-not $ArtifactsPath) { $ArtifactsPath = Join-Path $DrivioRoot 'artifacts' }
if (-not $PrerequisitesPath) { $PrerequisitesPath = Join-Path $InstallerRoot 'prerequisites' }
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
$PrerequisitesPath = [IO.Path]::GetFullPath($PrerequisitesPath)

# The native helper of the WiX build accepts no path longer than 260 characters, and the deepest intermediate file
# of the bundle lies about 120 characters below the artifacts folder.
if ($ArtifactsPath.Length -gt 135) {
    throw "The artifacts folder path has $($ArtifactsPath.Length) characters; the WiX build needs one of at most 135. Pass a shorter -ArtifactsPath."
}

$InstallerArtifacts = Join-Path $ArtifactsPath 'installer'
$PublishRoot = Join-Path $InstallerArtifacts 'publish'
$StagingRoot = Join-Path $InstallerArtifacts 'staging'
$OutputRoot = Join-Path $InstallerArtifacts 'out'

# ---------------------------------------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------------------------------------

function Write-Step([string] $Text) {
    Write-Host ''
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Invoke-Dotnet {
    param([Parameter(Mandatory)] [string[]] $Arguments)
    Write-Host ('dotnet ' + ($Arguments -join ' ')) -ForegroundColor DarkGray
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE."
    }
}

# Removes a folder this script owns. Refuses anything outside <ArtifactsPath>\installer.
function Reset-Folder([string] $Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $owned = [IO.Path]::GetFullPath($InstallerArtifacts).TrimEnd('\') + '\'
    if (-not $full.StartsWith($owned, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clear ${full}: it is not below $owned."
    }
    if (Test-Path -LiteralPath $full) {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
    New-Item -ItemType Directory -Path $full -Force | Out-Null
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
}

function Get-FileVersionOrNull([string] $Path) {
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($info.FileMajorPart -eq 0 -and $info.FileMinorPart -eq 0 -and $info.FileBuildPart -eq 0 -and $info.FilePrivatePart -eq 0) {
        return $null
    }
    New-Object Version $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart
}

# Text to RTF: escapes the control characters and writes everything outside ASCII as \uN.
function ConvertTo-RtfBody([string] $Text) {
    $builder = New-Object Text.StringBuilder
    foreach ($character in $Text.ToCharArray()) {
        $code = [int] $character
        if ($character -eq '\') { [void] $builder.Append('\\') }
        elseif ($character -eq '{') { [void] $builder.Append('\{') }
        elseif ($character -eq '}') { [void] $builder.Append('\}') }
        elseif ($character -eq "`n") { [void] $builder.Append("\par`r`n") }
        elseif ($character -eq "`r") { }
        elseif ($character -eq "`t") { [void] $builder.Append('\tab ') }
        elseif ($code -gt 127) {
            if ($code -gt 32767) { $code -= 65536 }
            [void] $builder.Append('\u' + $code + '?')
        }
        else { [void] $builder.Append($character) }
    }
    $builder.ToString()
}

# A licence page: the preamble in the dialog font, then each licence text under its heading in a fixed-width font.
function New-LicenseRtf([string] $Path, [string] $Preamble, [object[]] $Sections) {
    $rtf = New-Object Text.StringBuilder
    [void] $rtf.Append('{\rtf1\ansi\ansicpg1252\deff0\uc1{\fonttbl{\f0\fswiss\fcharset0 Segoe UI;}{\f1\fmodern\fcharset0 Consolas;}}' + "`r`n")
    [void] $rtf.Append('\viewkind4\pard\f0\fs18 ' + (ConvertTo-RtfBody $Preamble) + "\par`r`n")
    foreach ($section in $Sections) {
        [void] $rtf.Append('\pard\f0\fs18\b ' + (ConvertTo-RtfBody $section.Title) + "\b0\par`r`n")
        [void] $rtf.Append('\f1\fs16 ' + (ConvertTo-RtfBody $section.Text) + "\par`r`n")
    }
    [void] $rtf.Append("}`r`n")
    [IO.File]::WriteAllText($Path, $rtf.ToString(), (New-Object Text.ASCIIEncoding))
}

# ---------------------------------------------------------------------------------------------------------
# 0. Environment and version
# ---------------------------------------------------------------------------------------------------------

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'The installers are built on Windows.'
}

Write-Step 'Checking the .NET SDK'
$sdkVersion = (& dotnet --version) 2>$null
if ($LASTEXITCODE -ne 0 -or -not $sdkVersion) {
    throw 'The .NET SDK was not found. Install the .NET 10 SDK.'
}
if (-not ($sdkVersion -match '^(\d+)\.') -or [int] $Matches[1] -lt 10) {
    throw "The .NET 10 SDK is needed; dotnet --version reports $sdkVersion."
}
Write-Host ".NET SDK $sdkVersion"

Write-Step 'Reading the product version'
$appProject = Join-Path $DrivioRoot 'src\Drivio.App\Drivio.App.csproj'
$version = (& dotnet msbuild $appProject -nologo -getProperty:Version -p:Configuration=Release) 2>$null
if ($LASTEXITCODE -ne 0) { throw 'The version of Drivio.App could not be evaluated.' }
$version = "$version".Trim()
$versionFields = $version -split '\.'
if ($versionFields.Count -ne 3 -or
    ($versionFields | Where-Object { $_ -notmatch '^\d+$' }) -or
    [int]$versionFields[0] -gt 255 -or [int]$versionFields[1] -gt 255 -or [int]$versionFields[2] -gt 65535) {
    throw "The version '$version' is not major.minor.build within Windows Installer limits (major/minor at most 255, build at most 65535)."
}
Write-Host "Drivio $version"

$sparseCertificate = $null
$appManifestForPackage = $null
if ($PackageSigningCertificateThumbprint) {
    $thumbprint = ($PackageSigningCertificateThumbprint -replace '\s', '').ToUpperInvariant()
    if ($thumbprint -notmatch '^[0-9A-F]{40}$') {
        throw 'PackageSigningCertificateThumbprint must be a 40-digit SHA-1 certificate thumbprint.'
    }
    $sparseCertificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumbprint" -ErrorAction Stop
    if (-not $sparseCertificate.HasPrivateKey) { throw 'The sparse package signing certificate has no private key.' }
    if ([DateTime]::UtcNow -lt $sparseCertificate.NotBefore.ToUniversalTime() -or
        [DateTime]::UtcNow -gt $sparseCertificate.NotAfter.ToUniversalTime()) {
        throw 'The sparse package signing certificate is not currently valid.'
    }
    [xml] $sparseTemplate = Get-Content -LiteralPath (Join-Path $InstallerRoot 'sparse\AppxManifest.xml') -Raw
    $packageName = $sparseTemplate.Package.Identity.Name
    $applicationId = $sparseTemplate.Package.Applications.Application.Id
    if ($packageName -ne 'Drivio.Shell' -or $applicationId -ne 'DrivioApp') {
        throw 'The sparse package template identity does not match the shell registration.'
    }

    # The executable's fusion manifest must name the same publisher, package and application as AppxManifest.xml.
    # Generate a build-only copy: the repository's ordinary app.manifest continues to work without a package.
    $sparseBuild = Join-Path $InstallerArtifacts 'sparse-work'
    Reset-Folder $sparseBuild
    $appManifestForPackage = Join-Path $sparseBuild 'Drivio.App.manifest'
    [xml] $fusion = Get-Content -LiteralPath (Join-Path $DrivioRoot 'src\Drivio.App\app.manifest') -Raw
    $msix = $fusion.CreateElement('msix', 'urn:schemas-microsoft-com:msix.v1')
    $msix.SetAttribute('publisher', $sparseCertificate.Subject)
    $msix.SetAttribute('packageName', $packageName)
    $msix.SetAttribute('applicationId', $applicationId)
    [void] $fusion.DocumentElement.AppendChild($msix)
    $fusion.Save($appManifestForPackage)
    Write-Host "Sparse package publisher: $($sparseCertificate.Subject)"
}

$prerequisites = Import-PowerShellDataFile -LiteralPath (Join-Path $InstallerRoot 'prerequisites.psd1')

# The product icon: the MSI's icon in Settings > Apps and the setup program's icon. Checked before anything is built.
Write-Step 'Checking the product icon'
$appIcon = Join-Path $RepositoryRoot 'assets\icons\drivio.ico'
if (Test-Path -LiteralPath $appIcon) {
    Write-Host "Product icon: $appIcon"
}
elseif ($AllowMissingIcon) {
    Write-Host "The product icon $appIcon is missing; building without it (-AllowMissingIcon)." -ForegroundColor Yellow
}
else {
    throw "The product icon $appIcon is missing. Add it, or build without it with -AllowMissingIcon."
}

# ---------------------------------------------------------------------------------------------------------
# 1. Publish
# ---------------------------------------------------------------------------------------------------------

Write-Step 'Checking the C++ build tools for the native-AOT shell extension'
$nativeAotOptions = @()
$vcTools = '-'
if ($UseNativeAotEnvironment) {
    $nativeLinker = Get-Command link.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $nativeLibTool = Get-Command lib.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $nativeLinker -or -not $nativeLibTool -or [string]::IsNullOrWhiteSpace($env:LIB)) {
        throw '-UseNativeAotEnvironment needs MSVC link.exe and lib.exe on PATH and the target MSVC and Windows SDK libraries on LIB.'
    }
    Write-Host "C++ linker: $($nativeLinker.Source)"
    $nativeAotOptions += '-p:IlcUseEnvironmentalTools=true'
}
else {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vcTools = $null
    $vcComponent = if ($Architecture -eq 'arm64') {
        'Microsoft.VisualStudio.Component.VC.Tools.ARM64'
    } else {
        'Microsoft.VisualStudio.Component.VC.Tools.x86.x64'
    }
    if (Test-Path -LiteralPath $vswhere) {
        $vcTools = & $vswhere -latest -products * -requires $vcComponent -property installationPath
    }
    if (-not $vcTools) {
        throw ("Drivio.ShellExtension for $Architecture needs the MSVC linker and Windows SDK target libraries: " +
            "install Visual Studio C++ component $vcComponent and the matching Windows SDK " +
            '(https://aka.ms/nativeaot-prerequisites), then run this script again.')
    }
    Write-Host "C++ build tools: $vcTools"
}

$cliTools = Join-Path $InstallerArtifacts 'cli-tools'
New-Item -ItemType Directory -Force -Path $cliTools | Out-Null
& (Join-Path $InstallerRoot 'cli\build.cmd') $vcTools $Architecture $cliTools
if ($LASTEXITCODE) { throw "Building the CLI launcher and PATH planner failed ($LASTEXITCODE)." }
if ($codeSigning) { Protect-DrivioWindowsBinaries $codeSigning $cliTools }

Write-Step 'Publishing the executables'
Reset-Folder $PublishRoot
$common = @('-c', 'Release', '-r', $runtimeId, '--artifacts-path', $ArtifactsPath, '-nologo', '-v', 'q', '-nodeReuse:false')
$frameworkDependent = @(
    @{ Name = 'App'; Project = 'src\Drivio.App\Drivio.App.csproj' },
    @{ Name = 'Host'; Project = 'src\Drivio.Host\Drivio.Host.csproj' },
    @{ Name = 'Cli'; Project = 'src\Drivio.Cli\Drivio.Cli.csproj' },
    @{ Name = 'Service'; Project = 'src\Drivio.Service\Drivio.Service.csproj' }
)
foreach ($item in $frameworkDependent) {
    $project = Join-Path $DrivioRoot $item.Project
    $out = Join-Path $PublishRoot $item.Name
    $publishArguments = @('publish', $project, '-o', $out, '--self-contained', 'false') + $common
    if ($item.Name -eq 'App' -and $appManifestForPackage) {
        $publishArguments += "-p:ApplicationManifest=$appManifestForPackage"
    }
    Invoke-Dotnet $publishArguments
}
# The project sets PublishAot itself. Passing it on the command line would make it a global property that reaches
# the referenced libraries too, which then restore the SDK's own (older) native compiler package.
$shellOut = Join-Path $PublishRoot 'ShellExtension'
Invoke-Dotnet (@('publish', (Join-Path $DrivioRoot 'src\Drivio.ShellExtension\Drivio.ShellExtension.csproj'), '-o', $shellOut) + $common + $nativeAotOptions)

# ---------------------------------------------------------------------------------------------------------
# 2. Stage the installed layout
# ---------------------------------------------------------------------------------------------------------

Write-Step 'Staging the installed layout'
Reset-Folder $StagingRoot
$stagingMain = Join-Path $StagingRoot 'main'
$stagingService = Join-Path $StagingRoot 'service'
$stagingShell = Join-Path $StagingRoot 'shell'
foreach ($folder in @($stagingMain, $stagingService, $stagingShell)) { New-Item -ItemType Directory -Path $folder | Out-Null }

# What a publish folder contributes: every file except debug symbols and the documentation XML of an assembly.
function Get-PublishedFiles([string] $Root) {
    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    Get-ChildItem -LiteralPath $Root -Recurse -File | Where-Object {
        $_.Extension -ne '.pdb' -and
        -not ($_.Extension -eq '.xml' -and (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($_.FullName, '.dll'))))
    } | ForEach-Object {
        [pscustomobject] @{ Relative = $_.FullName.Substring($rootFull.Length); Path = $_.FullName }
    }
}

# relative path -> list of candidates (origin, path), for the shared folder of the four executables
$candidates = @{}
foreach ($name in @('App', 'Host', 'Cli', 'Service')) {
    foreach ($file in Get-PublishedFiles (Join-Path $PublishRoot $name)) {
        $key = $file.Relative.ToLowerInvariant()
        if (-not $candidates.ContainsKey($key)) { $candidates[$key] = New-Object Collections.ArrayList }
        [void] $candidates[$key].Add([pscustomobject] @{ Origin = $name; Path = $file.Path; Relative = $file.Relative })
    }
}

# One folder holds the four executables, so a file they share is installed once. When their builds of it differ,
# the higher file version is taken (the .NET host accepts a higher version of an application-local assembly).
$resolutions = New-Object Collections.ArrayList
foreach ($key in ($candidates.Keys | Sort-Object)) {
    $list = $candidates[$key]
    $winner = $list[0]
    $variants = @($list | Group-Object -Property { Get-Sha256 $_.Path } | ForEach-Object {
            [pscustomobject] @{
                Candidate = $_.Group[0]
                Origins   = ($_.Group | ForEach-Object Origin) -join '+'
                Version   = Get-FileVersionOrNull $_.Group[0].Path
            }
        })
    if ($variants.Count -gt 1) {
        $described = ($variants | ForEach-Object { "$($_.Origins) $($_.Version)" }) -join ', '
        if (@($variants | Where-Object { $null -eq $_.Version }).Count -gt 0) {
            throw "$($winner.Relative) differs between the publish outputs ($described) and has no file version to choose by."
        }
        $sorted = @($variants | Sort-Object -Property Version -Descending)
        if ($sorted[0].Version -eq $sorted[1].Version) {
            throw "$($winner.Relative) differs between the publish outputs with the same file version ($described)."
        }
        $winner = $sorted[0].Candidate
        [void] $resolutions.Add("$($winner.Relative): $described -> $($sorted[0].Version)")
    }

    # Files the App, Host or Cli ship belong to the main feature; files only the service ships, to the service feature.
    $inMain = @($list | Where-Object { $_.Origin -ne 'Service' }).Count -gt 0
    $target = if ($inMain) { Join-Path $stagingMain $winner.Relative } else { Join-Path $stagingService $winner.Relative }
    $targetFolder = Split-Path -Parent $target
    if (-not (Test-Path -LiteralPath $targetFolder)) { New-Item -ItemType Directory -Path $targetFolder | Out-Null }
    Copy-Item -LiteralPath $winner.Path -Destination $target
}
foreach ($line in $resolutions) { Write-Host "Resolved a shared file to its higher version: $line" -ForegroundColor Yellow }

$shellDll = Join-Path $shellOut 'Drivio.ShellExtension.dll'
if (-not (Test-Path -LiteralPath $shellDll)) { throw "The native-AOT publish did not produce $shellDll." }
Copy-Item -LiteralPath $shellDll -Destination $stagingShell

Write-Step 'Building the network helpers'
& (Join-Path $RepositoryRoot 'packaging/windows/Build-NetworkHelpers.ps1') -Architecture $Architecture -OutputDirectory $stagingMain

if ($codeSigning) {
    Write-Step 'Signing the Drivio binaries'
    Protect-DrivioWindowsBinaries $codeSigning $StagingRoot
}

# The apphost still locates Drivio.Cli.dll when invoked by its new name.
Copy-Item -LiteralPath (Join-Path $stagingMain 'Drivio.Cli.exe') -Destination (Join-Path $stagingMain 'drivio.exe')

$sparsePackage = $null
if ($sparseCertificate) {
    Write-Step 'Building the signed Windows 11 sparse package'
    $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $sdkVersion = @(Get-ChildItem -LiteralPath $sdkBin -Directory -ErrorAction Stop |
        Sort-Object Name -Descending | Where-Object {
            (Test-Path -LiteralPath (Join-Path $_.FullName 'x64\makeappx.exe')) -and
            (Test-Path -LiteralPath (Join-Path $_.FullName 'x64\signtool.exe'))
        } | Select-Object -First 1)
    if ($sdkVersion.Count -ne 1) { throw 'Windows SDK MakeAppx.exe and SignTool.exe were not found for x64.' }
    $makeAppx = Join-Path $sdkVersion[0].FullName 'x64\makeappx.exe'
    $signTool = Join-Path $sdkVersion[0].FullName 'x64\signtool.exe'
    $sparseInput = Join-Path $InstallerArtifacts 'sparse-input'
    Reset-Folder $sparseInput
    $packageVersion = "$version.0"
    $publisher = [Security.SecurityElement]::Escape($sparseCertificate.Subject)
    $manifestText = [IO.File]::ReadAllText((Join-Path $InstallerRoot 'sparse\AppxManifest.xml'))
    $manifestText = $manifestText.Replace('__PUBLISHER__', $publisher).Replace('__VERSION__', $packageVersion)
    [IO.File]::WriteAllText((Join-Path $sparseInput 'AppxManifest.xml'), $manifestText, (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText((Join-Path $stagingShell 'Drivio.Shell.identity.xml'), $manifestText, (New-Object Text.UTF8Encoding($false)))
    # The sparse package references these files at the MSI's external installation location.
    foreach ($logoSize in @(50, 150, 44)) {
        $sourceLogo = Join-Path $RepositoryRoot "assets\icons\drivio-$logoSize.png"
        $targetLogo = Join-Path $stagingShell "Drivio$logoSize.png"
        Copy-Item -LiteralPath $sourceLogo -Destination $targetLogo
    }
    $sparsePackage = Join-Path $stagingShell 'Drivio.Shell.msix'
    & $makeAppx pack /o /d $sparseInput /nv /p $sparsePackage
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed with exit code $LASTEXITCODE." }
    & $signTool sign /fd SHA256 /sha1 $sparseCertificate.Thumbprint /s My $sparsePackage
    if ($LASTEXITCODE -ne 0) { throw "SignTool failed with exit code $LASTEXITCODE." }
}

foreach ($required in @('Drivio.App.exe', 'Drivio.Host.exe', 'Drivio.Cli.exe', 'Drivio.WireGuard.exe', 'Drivio.Tailscale.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $stagingMain $required))) { throw "$required is missing from the staged layout." }
}
if (-not (Test-Path -LiteralPath (Join-Path $stagingService 'Drivio.Service.exe'))) { throw 'Drivio.Service.exe is missing from the staged layout.' }

# Licence and notices, next to the executables.
$licenseText = [IO.File]::ReadAllText((Join-Path $RepositoryRoot 'LICENSE'))
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'LICENSE') -Destination (Join-Path $stagingMain 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $DrivioRoot 'UPSTREAM.md') -Destination (Join-Path $stagingMain 'UPSTREAM.md')
Copy-Item -LiteralPath (Join-Path $DrivioRoot 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $stagingMain 'THIRD-PARTY-NOTICES.md')

# THIRD-PARTY-NOTICES.md incorporates the notice files of the .NET packages by reference and asks a
# distribution to carry them next to it: one copy of each distinct file, from the packages whose files are
# installed (their restore output names the files; the native-AOT extension's runtime notices are the same
# file as those of the 10.0 packages).
$noticesFolder = Join-Path $stagingMain 'notices'
New-Item -ItemType Directory -Path $noticesFolder | Out-Null
$installedNames = @{}
foreach ($file in Get-ChildItem -LiteralPath $StagingRoot -Recurse -File) { $installedNames[$file.Name.ToLowerInvariant()] = $true }
# content hash -> the installed package (first by name) whose THIRD-PARTY-NOTICES.TXT has that content
$notices = @{}
foreach ($name in @('Drivio.App', 'Drivio.Host', 'Drivio.Cli', 'Drivio.Service')) {
    $assetsFile = Join-Path $ArtifactsPath "obj\$name\project.assets.json"
    if (-not (Test-Path -LiteralPath $assetsFile)) { throw "The restore output $assetsFile is missing." }
    $assets = [IO.File]::ReadAllText($assetsFile) | ConvertFrom-Json
    $packageFolders = @($assets.packageFolders.PSObject.Properties | ForEach-Object Name)
    $target = @($assets.targets.PSObject.Properties | Where-Object { $_.Name -like "*/$runtimeId" })
    if ($target.Count -ne 1) { throw "$assetsFile has no single $runtimeId target." }
    foreach ($library in $target[0].Value.PSObject.Properties) {
        if ($library.Value.type -ne 'package') { continue }
        $assetNames = @(foreach ($group in @('runtime', 'native', 'runtimeTargets', 'resources')) {
                if ($library.Value.PSObject.Properties.Name -contains $group) {
                    $library.Value.$group.PSObject.Properties | ForEach-Object { Split-Path -Leaf $_.Name }
                }
            })
        if (-not ($assetNames | Where-Object { $_ -ne '_._' -and $installedNames.ContainsKey($_.ToLowerInvariant()) })) { continue }
        $packageId = $library.Name.Split('/')[0]
        $packagePath = $assets.libraries.($library.Name).path
        foreach ($packageFolder in $packageFolders) {
            $notice = Join-Path (Join-Path $packageFolder $packagePath) 'THIRD-PARTY-NOTICES.TXT'
            if (-not (Test-Path -LiteralPath $notice)) { continue }
            $hash = Get-Sha256 $notice
            if (-not $notices.ContainsKey($hash) -or [string]::CompareOrdinal($packageId, $notices[$hash].Id) -lt 0) {
                $notices[$hash] = @{ Id = $packageId; Path = $notice }
            }
            break
        }
    }
}
if ($notices.Count -eq 0) { throw 'No notice file of the .NET packages was found.' }
foreach ($entry in $notices.Values) {
    $noticeTarget = Join-Path $noticesFolder ($entry.Id + '.THIRD-PARTY-NOTICES.txt')
    Copy-Item -LiteralPath $entry.Path -Destination $noticeTarget
    Write-Host "Notice file: notices\$(Split-Path -Leaf $noticeTarget)"
}

# The licence pages of the two setup programs: Drivio's GPL-3.0 first, then the licences of what the setup
# program itself contains - the parts of the WiX Toolset in the MSI (dialogs, custom-action libraries) and in the
# bundle (setup engine, standard user interface, .NET search extension with the hostfxr.dll of .NET), whose MS-RL
# asks for a copy of the licence and the source location to go with them.
$gplSection = @{ Title = 'GNU General Public License, version 3'; Text = $licenseText }
$wixSection = @{
    Title = 'WiX Toolset 5.0.2 (parts of this setup program): Microsoft Reciprocal License (MS-RL)'
    Text  = [IO.File]::ReadAllText((Join-Path $InstallerRoot 'licenses\WiX-Toolset.LICENSE.txt')) +
        "`nSource code: https://github.com/wixtoolset/wix/tree/v5.0.2`n"
}
$hostfxrSection = @{
    Title = 'hostfxr.dll of .NET (in the .NET search extension of this setup program): MIT licence'
    Text  = [IO.File]::ReadAllText((Join-Path $InstallerRoot 'licenses\dotnet.LICENSE.txt')) +
        "`nSource code: https://github.com/dotnet/runtime`n"
}
$copyright = 'Copyright (c) udonsari0101'
$drivioPreamble = "Drivio $version`n$copyright`n`n" +
    "Drivio is free software: you can redistribute it and/or modify it under the terms of the GNU General Public " +
    "License, version 3 only (GPL-3.0-only), printed below. Drivio comes with ABSOLUTELY NO WARRANTY, to the extent " +
    "permitted by law. The licences of the third-party components it contains are in THIRD-PARTY-NOTICES.md in the " +
    "installation folder.`n"
$msiPreamble = $drivioPreamble + "`n" +
    "This setup package is made with the WiX Toolset and contains parts of it, licensed under the Microsoft " +
    "Reciprocal License; that licence follows the GPL.`n"
New-LicenseRtf (Join-Path $StagingRoot 'License.rtf') $msiPreamble @($gplSection, $wixSection)

$winFsp = $prerequisites.WinFsp
$dotnet = $prerequisites.DotNetDesktopRuntime[$Architecture]
if (-not $dotnet) { throw "The $Architecture .NET Desktop Runtime is not pinned in prerequisites.psd1." }
$bundlePreamble = $drivioPreamble + "`n" +
    "This setup also installs the following, each only when it is missing:`n`n" +
    "- WinFsp $($winFsp.Version), the file-system driver every Drivio drive goes through. " +
    "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, https://github.com/winfsp/winfsp. " +
    "This setup contains the unmodified WinFsp installer as released by the WinFsp project. WinFsp is licensed " +
    "under the GNU General Public License version 3 with the WinFsp FLOSS exception; its licence and source code " +
    "are at https://github.com/winfsp/winfsp (this release: https://github.com/winfsp/winfsp/releases/tag/v2.2).`n"
if ($EmbedDotNetRuntime) {
    $bundlePreamble += "`n- Microsoft .NET Desktop Runtime $($dotnet.Version) ($Architecture), from Microsoft's unmodified installer, which this " +
        "setup contains. It is Microsoft software, licensed by Microsoft under the terms listed at " +
        "https://github.com/dotnet/core/blob/main/license-information-windows.md (mostly the MIT licence; some files " +
        "under the .NET Library License, https://dotnet.microsoft.com/dotnet_library_license.htm, and the Windows SDK " +
        "licence). Those terms, not the GPL, apply to it.`n"
}
else {
    $bundlePreamble += "`n- Microsoft .NET Desktop Runtime $($dotnet.Version) ($Architecture). This setup does not contain it: where it is " +
        "missing, the setup downloads Microsoft's unmodified installer from Microsoft ($($dotnet.Url)), checks it " +
        "against its known size and hash, and runs it. It is Microsoft software, licensed by Microsoft under the terms " +
        "listed at https://github.com/dotnet/core/blob/main/license-information-windows.md; those terms, not the GPL, " +
        "apply to it. Installing it needs an internet connection.`n"
}
$bundlePreamble += "`nThese are separate programs. They stay installed when Drivio is removed; remove them in Settings > Apps.`n"
$bundlePreamble += "`nThis setup program is made with the WiX Toolset and contains parts of it, licensed under the Microsoft " +
    "Reciprocal License, and the hostfxr.dll of .NET, licensed under the MIT licence; both licences follow the GPL.`n"
New-LicenseRtf (Join-Path $StagingRoot 'BundleLicense.rtf') $bundlePreamble @($gplSection, $wixSection, $hostfxrSection)

$fileCount = @(Get-ChildItem -LiteralPath $StagingRoot -Recurse -File).Count
Write-Host "Staged $fileCount files below $StagingRoot"

# ---------------------------------------------------------------------------------------------------------
# 3. Prerequisites
# ---------------------------------------------------------------------------------------------------------

function Get-Prerequisite([hashtable] $Entry) {
    if (-not (Test-Path -LiteralPath $PrerequisitesPath)) { New-Item -ItemType Directory -Path $PrerequisitesPath | Out-Null }
    $path = Join-Path $PrerequisitesPath $Entry.FileName
    $expected = $Entry.Sha256.ToUpperInvariant()
    if (Test-Path -LiteralPath $path) {
        if ((Get-Sha256 $path) -eq $expected) {
            Write-Host "$($Entry.FileName): present, SHA-256 verified"
            return $path
        }
        Write-Warning "$($Entry.FileName) does not match its pinned SHA-256; downloading it again."
        Remove-Item -LiteralPath $path -Force
    }

    $partial = "$path.download"
    Write-Host "Downloading $($Entry.Url)"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    try {
        Invoke-WebRequest -Uri $Entry.Url -OutFile $partial -UseBasicParsing
        $actual = Get-Sha256 $partial
        if ($actual -ne $expected) {
            throw "$($Entry.FileName): SHA-256 $actual does not match the pinned $expected. The file was not used."
        }
        Move-Item -LiteralPath $partial -Destination $path
    }
    finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
    }
    Write-Host "$($Entry.FileName): downloaded, SHA-256 verified"
    $path
}

$winFspMsi = $null
$dotnetExe = ''
if (-not $MsiOnly) {
    Write-Step 'Fetching the prerequisite installers'
    $winFspMsi = Get-Prerequisite $winFsp
    if ($EmbedDotNetRuntime) {
        $dotnetExe = Get-Prerequisite $dotnet
        # The setup engine checks payloads by SHA-512: the embedded file must match that pin as well.
        $sha512 = (Get-FileHash -LiteralPath $dotnetExe -Algorithm SHA512).Hash.ToUpperInvariant()
        if ($sha512 -ne $dotnet.Sha512.ToUpperInvariant() -or (Get-Item -LiteralPath $dotnetExe).Length -ne $dotnet.Size) {
            throw "$($dotnet.FileName) matches its SHA-256 pin but not its SHA-512 or size pin; correct prerequisites.psd1."
        }
    }
    else {
        # Not downloaded: the setup program fetches it at install time. Check that the pinned location still
        # serves a file of the pinned size, so that a broken pin shows here rather than on a user's machine.
        try {
            $response = Invoke-WebRequest -Uri $dotnet.Url -Method Head -UseBasicParsing
            $length = [long] "$($response.Headers['Content-Length'])"
            if ($length -ne [long] $dotnet.Size) {
                throw "$($dotnet.Url) serves $length bytes, not the pinned $($dotnet.Size); correct prerequisites.psd1."
            }
            Write-Host "$($dotnet.FileName): download location answers with the pinned size; the setup downloads it at install time"
        }
        catch [Net.WebException] {
            throw "The download location of the .NET Desktop Runtime could not be checked: $($_.Exception.Message)"
        }
    }
}

# ---------------------------------------------------------------------------------------------------------
# 4. Build the MSI and the bundle
# ---------------------------------------------------------------------------------------------------------

# Folder paths without a trailing backslash: before a closing quote it would escape the quote. The WiX projects
# add the backslash themselves (installer/Directory.Build.props).
$wixProperties = @(
    "-p:DrivioVersion=$version",
    "-p:DrivioArchitecture=$Architecture",
    "-p:DrivioNativeMachine=$nativeMachine",
    "-p:DrivioArtifactsPath=$($ArtifactsPath.TrimEnd([char] '\'))",
    "-p:DrivioStagingPath=$($StagingRoot.TrimEnd([char] '\'))",
    "-p:DrivioPrerequisitesPath=$($PrerequisitesPath.TrimEnd([char] '\'))",
    "-p:DrivioAppIcon=$appIcon"
)
if ($AllowMissingIcon) { $wixProperties += '-p:DrivioAllowMissingIcon=true' }
if ($sparsePackage) { $wixProperties += '-p:DrivioSparsePackage=true' }
if ($codeSigning) {
    $wixProperties += @(
        '-p:SignOutput=true',
        "-p:DrivioSignTool=$($codeSigning.Tool)",
        "-p:DrivioSigningThumbprint=$($codeSigning.Thumbprint)",
        "-p:DrivioTimestampUrl=$($codeSigning.TimestampUrl)"
    )
}
$buildOptions = @('-c', 'Release', '-nologo', '-nodeReuse:false', '-v', 'minimal')

Reset-Folder $OutputRoot
if ($MsiOnly) {
    Write-Step 'Building the MSI'
    Invoke-Dotnet (@('build', (Join-Path $InstallerRoot 'msi\Drivio.Msi.wixproj')) + $buildOptions + $wixProperties)
}
else {
    Write-Step 'Building the MSI and the setup bundle'
    $mode = if ($EmbedDotNetRuntime) { 'Embed' } else { 'Download' }
    Invoke-Dotnet (@('build', (Join-Path $InstallerRoot 'bundle\Drivio.Bundle.wixproj')) + $buildOptions + $wixProperties + @(
        "-p:DrivioVCTools=$vcTools",
        "-p:DrivioDotNetRuntimeMode=$mode",
        "-p:DrivioWinFspMsi=$winFspMsi",
        "-p:DrivioWinFspVersion=$($winFsp.Version)",
        "-p:DrivioDotNetRuntimeExe=$dotnetExe",
        "-p:DrivioDotNetRuntimeVersion=$($dotnet.Version)",
        "-p:DrivioDotNetRuntimeFileName=$($dotnet.FileName)",
        "-p:DrivioDotNetRuntimeUrl=$($dotnet.Url)",
        "-p:DrivioDotNetRuntimeSize=$($dotnet.Size)",
        "-p:DrivioDotNetRuntimeSha512=$($dotnet.Sha512)"
    ))
}

$built = @(Get-ChildItem -LiteralPath (Join-Path $InstallerArtifacts 'bin') -Recurse -File |
    Where-Object { ($_.Extension -eq '.msi' -or $_.Extension -eq '.exe') -and $_.Name -like "Drivio-*$version-$Architecture.*" })
if ($built.Count -eq 0) { throw 'The WiX build produced no installer.' }
foreach ($file in $built) {
    Copy-Item -LiteralPath $file.FullName -Destination $OutputRoot
}
if ($sparsePackage) { Copy-Item -LiteralPath $sparsePackage -Destination $OutputRoot }

Write-Step 'Done'
foreach ($file in Get-ChildItem -LiteralPath $OutputRoot -File) {
    Write-Host ('{0}  {1,12:N0} bytes  SHA-256 {2}' -f $file.FullName, $file.Length, (Get-Sha256 $file.FullName))
}

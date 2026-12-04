[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64', 'x86')]
    [string] $Architecture = 'x64',
    [string] $ArtifactsPath,
    [string] $OutputPath,
    [string] $CodeSigningCertificateThumbprint = $env:DRIVIO_CODE_SIGNING_CERTIFICATE_THUMBPRINT
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'CodeSigning.ps1')
$codeSigning = Get-DrivioSigningContext $CodeSigningCertificateThumbprint

$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$engine = Join-Path $repository 'engine'
if (-not $ArtifactsPath) {
    $ArtifactsPath = Join-Path $repository ".artifacts/windows-portable/$Architecture"
}
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
if (-not $OutputPath) { $OutputPath = Join-Path $ArtifactsPath 'out' }
$OutputPath = [IO.Path]::GetFullPath($OutputPath)

$version = ([xml](Get-Content -LiteralPath (Join-Path $repository 'Version.props') -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$packageName = "Drivio-Portable-$version-win-$Architecture.zip"
$workingDirectory = Join-Path $ArtifactsPath "stage-$([Guid]::NewGuid().ToString('N'))"
$bundle = Join-Path $workingDirectory 'bundle'
$temporaryZip = Join-Path $OutputPath "$packageName.$([Guid]::NewGuid().ToString('N')).tmp"
$destinationZip = Join-Path $OutputPath $packageName
$build = Join-Path $ArtifactsPath 'build'
$components = 'App', 'Host', 'Cli'

function Copy-PublishedFiles([string] $Source, [string] $Destination) {
    $prefix = $Source.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File -Force) {
        if ($file.Extension -eq '.pdb' -or ($file.Extension -eq '.xml' -and
            (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($file.FullName, '.dll')) -PathType Leaf))) {
            continue
        }
        $relativePath = $file.FullName.Substring($prefix.Length)
        $target = Join-Path $Destination $relativePath
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            $oldHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
            $newHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            if ($oldHash -ne $newHash) { throw "Different published files target $relativePath." }
            continue
        }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}

function Copy-PackageNotices {
    $notices = Join-Path $bundle 'notices'
    [IO.Directory]::CreateDirectory($notices) | Out-Null
    $runtime = Get-Content -LiteralPath (Join-Path $bundle 'Drivio.App.runtimeconfig.json') -Raw | ConvertFrom-Json
    $runtimePacks = foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
        "$($framework.name).Runtime.win-$Architecture/$($framework.version)".ToLowerInvariant()
    }
    $copied = @{}
    foreach ($component in $components) {
        $assets = Get-Content -LiteralPath (Join-Path $build "obj/Drivio.$component/project.assets.json") -Raw | ConvertFrom-Json
        $packages = @($assets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' } | ForEach-Object { $_.Value.path })
        foreach ($relativePath in @($runtimePacks) + $packages) {
            $id = $relativePath.Replace('/', '.')
            foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
                $package = Join-Path $folder $relativePath
                foreach ($name in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT', 'ThirdPartyNotices.txt') {
                    $file = Join-Path $package $name
                    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
                    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
                    if ($copied.ContainsKey($hash)) { continue }
                    Copy-Item -LiteralPath $file -Destination (Join-Path $notices "$id.$name")
                    $copied[$hash] = $true
                }
            }
        }
    }
    if ($copied.Count -eq 0) { throw 'No distribution notices were found in the .NET and package assets.' }
}

try {
    [IO.Directory]::CreateDirectory($bundle) | Out-Null
    [IO.Directory]::CreateDirectory($OutputPath) | Out-Null

    foreach ($component in $components) {
        $project = Join-Path $engine "src/Drivio.$component/Drivio.$component.csproj"
        $publish = Join-Path $workingDirectory $component
        Write-Host "Publishing Drivio.$component for win-$Architecture"
        dotnet publish $project -c Release -r "win-$Architecture" --self-contained true `
            --artifacts-path $build -o $publish `
            -p:DrivioPortablePackage=true -p:DebugType=None -p:DebugSymbols=false -nologo -v quiet -nodeReuse:false
        if ($LASTEXITCODE -ne 0) { throw "Publishing Drivio.$component failed with exit code $LASTEXITCODE." }
        Copy-PublishedFiles $publish $bundle
    }

    & (Join-Path $PSScriptRoot 'Build-NetworkHelpers.ps1') -Architecture $Architecture -OutputDirectory $bundle
    if ($codeSigning) { Protect-DrivioWindowsBinaries $codeSigning $bundle }

    foreach ($required in 'Drivio.App.exe', 'Drivio.Host.exe', 'Drivio.Cli.exe', 'Drivio.WireGuard.exe', 'Drivio.Tailscale.exe', 'coreclr.dll', 'drivio-drive.ico') {
        if (-not (Test-Path -LiteralPath (Join-Path $bundle $required) -PathType Leaf)) {
            throw "The portable package is missing $required."
        }
    }

    foreach ($file in 'Drivio-Portable.cmd', 'Drivio-Cli-Portable.cmd', 'PORTABLE.md') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $bundle
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Drivio-Cli-Portable.cmd') -Destination (Join-Path $bundle 'drivio.cmd')
    Copy-Item -LiteralPath (Join-Path $repository 'LICENSE') -Destination (Join-Path $bundle 'LICENSE.txt')
    foreach ($file in 'UPSTREAM.md', 'THIRD-PARTY-NOTICES.md') {
        Copy-Item -LiteralPath (Join-Path $engine $file) -Destination $bundle
    }
    Copy-PackageNotices

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($bundle, $temporaryZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    Move-Item -LiteralPath $temporaryZip -Destination $destinationZip -Force
    Get-Item -LiteralPath $destinationZip
}
finally {
    if (Test-Path -LiteralPath $temporaryZip -PathType Leaf) { Remove-Item -LiteralPath $temporaryZip -Force }
    if (Test-Path -LiteralPath $workingDirectory -PathType Container) {
        $resolved = (Resolve-Path -LiteralPath $workingDirectory).ProviderPath
        $parent = (Resolve-Path -LiteralPath $ArtifactsPath).ProviderPath
        if ([IO.Path]::GetDirectoryName($resolved) -ne $parent) {
            throw "The staging directory is outside the artifact directory: $resolved"
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

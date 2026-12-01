[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('x64', 'x86', 'arm64')]
    [string] $Architecture,
    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$go = Get-Command go -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $go) { throw 'Go is required to build the Drivio network helpers.' }

$network = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../network'))
$output = [IO.Path]::GetFullPath($OutputDirectory)
$previousOs = $env:GOOS
$previousArchitecture = $env:GOARCH
$previousCgo = $env:CGO_ENABLED
try {
    $env:GOOS = 'windows'
    $env:GOARCH = @{ x64 = 'amd64'; x86 = '386'; arm64 = 'arm64' }[$Architecture]
    $env:CGO_ENABLED = '0'
    foreach ($helper in 'WireGuard', 'Tailscale') {
        $project = Join-Path $network "Drivio.$helper"
        $executable = Join-Path $output "Drivio.$helper.exe"
        $tags = @()
        if ($helper -eq 'Tailscale') { $tags = @('-tags', 'ts_omit_logtail') }
        & $go.Source -C $project build -mod=readonly -trimpath @tags -ldflags '-s -w' -o $executable .
        if ($LASTEXITCODE -ne 0) { throw "The Drivio $helper build failed." }

        Copy-Item -LiteralPath (Join-Path $project 'THIRD-PARTY-LICENSES.txt') -Destination (Join-Path $output "$helper-LICENSES.txt")
    }
}
finally {
    $env:GOOS = $previousOs
    $env:GOARCH = $previousArchitecture
    $env:CGO_ENABLED = $previousCgo
}

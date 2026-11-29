[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('x64', 'x86', 'arm64')]
    [string] $Architecture,
    [Parameter(Mandatory)]
    [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
$go = Get-Command go -CommandType Application -ErrorAction SilentlyContinue
if (-not $go) { throw 'Go is required to build the Drivio WireGuard component.' }

$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../network/Drivio.WireGuard'))
$output = [IO.Path]::GetFullPath($OutputPath)
$previousOs = $env:GOOS
$previousArchitecture = $env:GOARCH
$previousCgo = $env:CGO_ENABLED
try {
    $env:GOOS = 'windows'
    $env:GOARCH = @{ x64 = 'amd64'; x86 = '386'; arm64 = 'arm64' }[$Architecture]
    $env:CGO_ENABLED = '0'
    & $go.Source -C $project build -mod=readonly -trimpath -ldflags '-s -w' -o $output .
    if ($LASTEXITCODE -ne 0) { throw 'The Drivio WireGuard build failed.' }
}
finally {
    $env:GOOS = $previousOs
    $env:GOARCH = $previousArchitecture
    $env:CGO_ENABLED = $previousCgo
}

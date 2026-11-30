function Get-DrivioSigningContext([string] $Thumbprint) {
    if ([string]::IsNullOrWhiteSpace($Thumbprint)) { return $null }

    $thumbprint = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    if ($thumbprint -notmatch '^[0-9A-F]{40}$') {
        throw 'CodeSigningCertificateThumbprint must be the 40-digit thumbprint of a code-signing certificate.'
    }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumbprint" -ErrorAction Stop
    $now = [DateTime]::UtcNow
    $usage = @($certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' })
    $purposes = @($usage | ForEach-Object { $_.EnhancedKeyUsages | ForEach-Object Value })
    if (!$certificate.HasPrivateKey -or $now -lt $certificate.NotBefore.ToUniversalTime() -or
        $now -gt $certificate.NotAfter.ToUniversalTime() -or $purposes -notcontains '1.3.6.1.5.5.7.3.3') {
        throw 'The selected certificate must be currently valid for code signing and have its private key available.'
    }

    $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $sdk = Get-ChildItem -LiteralPath $sdkBin -Directory -ErrorAction Stop | Sort-Object Name -Descending |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'x64\signtool.exe') -PathType Leaf } |
        Select-Object -First 1
    if ($null -eq $sdk) { throw 'Windows SDK SignTool.exe was not found for x64.' }

    [pscustomobject]@{
        Tool = Join-Path $sdk.FullName 'x64\signtool.exe'
        Thumbprint = $thumbprint
        TimestampUrl = 'http://timestamp.digicert.com'
    }
}

function Protect-DrivioWindowsBinaries($Signing, [string] $Directory) {
    foreach ($binary in Get-ChildItem -LiteralPath $Directory -File -Recurse -Filter 'Drivio.*') {
        if ($binary.Extension -notin '.exe', '.dll') { continue }
        & $Signing.Tool sign /fd SHA256 /s My /sha1 $Signing.Thumbprint /tr $Signing.TimestampUrl /td SHA256 $binary.FullName
        if ($LASTEXITCODE -ne 0) { throw "Signing failed for $($binary.Name)." }
        & $Signing.Tool verify /pa /tw $binary.FullName
        if ($LASTEXITCODE -ne 0) { throw "Signature verification failed for $($binary.Name)." }
    }
}

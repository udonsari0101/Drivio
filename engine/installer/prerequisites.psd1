# The prerequisites of the setup bundle, with their official sources and pinned hashes.
#
# - WinFsp is embedded in the bundle (GPLv3, like Drivio). build.ps1 downloads its unmodified MSI into the ignored
#   folder installer/prerequisites/ and refuses to build when its SHA-256 differs from the pin below.
# - The .NET Desktop Runtime is NOT redistributed: the bundle downloads Microsoft's installer from Microsoft at
#   install time, only where it is missing, and the setup engine checks it against Size and Sha512 below (Burn
#   verifies every payload by SHA-512). Only build.ps1 -EmbedDotNetRuntime downloads it at build time, checks the
#   SHA-256 and SHA-512, and embeds it for an offline setup.
#
# To move to a newer release: change every field of the entry together, after checking the new file against the
# hash its publisher states (the WinFsp release notes list SHA-256; the .NET release metadata,
# https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json, lists SHA-512).
@{
    # WinFsp 2.2 ("WinFsp 2026"), the unmodified MSI of the official release
    # https://github.com/winfsp/winfsp/releases/tag/v2.2 - SHA-256 as stated in its release notes.
    WinFsp = @{
        Version  = '2.2.26323'
        FileName = 'winfsp-2.2.26323.msi'
        Url      = 'https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi'
        Sha256   = '36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19'
    }

    # .NET Desktop Runtime 10.0.15 (includes the .NET Runtime), Microsoft's unmodified installers, from the
    # official download location. Sha512 values are in Microsoft's release metadata. Size and Sha256 were taken
    # from each downloaded file after its SHA-512 matched (the location reports the same Content-Length).
    DotNetDesktopRuntime = @{
        x64 = @{
            Version  = '10.0.15'
            FileName = 'windowsdesktop-runtime-10.0.15-win-x64.exe'
            Url      = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/windowsdesktop-runtime-10.0.15-win-x64.exe'
            Size     = 60066584
            Sha512   = 'F838960962172F1A769C49FA600E6F60F56F8D08A28E3CB878890FFC2E3A7A2E1B65697588E23EFA767B8B8E8523EC01F55E875120507DDE16D9A0869102DAB3'
            Sha256   = 'E61B030C1673EDFA3C0844502EFF83198C46AF9E7DF70DFC6E2EFC5B11EA513A'
        }
        x86 = @{
            Version  = '10.0.15'
            FileName = 'windowsdesktop-runtime-10.0.15-win-x86.exe'
            Url      = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/windowsdesktop-runtime-10.0.15-win-x86.exe'
            Size     = 55617744
            Sha512   = '9A6D83C00AA9E292085CA234C0074CFF67070AE48832F64E9184B2F062B0AF05052626BEE633BD87E5DF0837958435A5098D84E2E969A18CB43F3F65F73E0F74'
            Sha256   = '0F55FC79174EA8DAA11C339FBA629B286BA6CADBB920A77DE366B408B15315A5'
        }
        arm64 = @{
            Version  = '10.0.15'
            FileName = 'windowsdesktop-runtime-10.0.15-win-arm64.exe'
            Url      = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/windowsdesktop-runtime-10.0.15-win-arm64.exe'
            Size     = 54076376
            Sha512   = 'B779FE1854152758E3DCCE804DF4BE6CCEA9C13507C764A42583DB6817B0D34D05458DD9530A5B377DE352E636B77485279391CFC8F9F7D95611E1C1FF659796'
            Sha256   = 'AB46299E102BDE89C8B8C19F5E53EB47064513F33BFD2D5FC84BF623FBF00B50'
        }
    }
}

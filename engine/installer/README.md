# Windows installers

Build on Windows with the .NET 10 SDK, Go 1.23.1 or later, and Visual Studio Desktop Development with C++ and the Windows SDK. Add the ARM64 C++ components when building for ARM64.

```powershell
powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1 -Architecture x64
```

The script writes the MSI and setup EXE to `<ArtifactsPath>\installer\out` and prints their SHA-256 hashes. WiX is restored through NuGet. The setup EXE includes WinFsp and installs the matching .NET Desktop Runtime if needed. Prerequisite URLs and hashes are in [prerequisites.psd1](prerequisites.psd1).

## Build options

| Option | Purpose |
| --- | --- |
| `-Architecture x64\|x86\|arm64` | Build for the selected Windows architecture. Use a separate artifacts folder for each architecture. |
| `-ArtifactsPath <folder>` | Use this artifacts folder instead of `engine/artifacts`. Keep the path under 135 characters for WiX. |
| `-PrerequisitesPath <folder>` | Reuse downloaded prerequisite installers from this directory. |
| `-MsiOnly` | Build only the MSI. |
| `-EmbedDotNetRuntime` | Include the .NET Desktop Runtime installer for offline setup. |
| `-PackageSigningCertificateThumbprint <thumbprint>` | Include the signed Windows 11 context-menu package. |
| `-UseNativeAotEnvironment` | Use the MSVC tools and target libraries from the current build environment. |
| `-AllowMissingIcon` | Use the default installer icon when the product icon is unavailable. |

## Install and remove

The MSI installs Drivio, its WireGuard component, and the classic Explorer menu. The optional **Drivio Service** enables public mounts and connections before sign-in. Settings and drives are kept during upgrades.

| MSI property | Effect |
| --- | --- |
| `DRIVIO_INSTALL_SERVICE=1` | Install the optional service on a new installation. |
| `INSTALLFOLDER=<folder>` | Set a custom installation directory. Pass it again when upgrading. |
| `DRIVIO_PURGE_USER_DATA=1` | Remove the uninstalling user’s Drivio profile. |
| `DRIVIO_PURGE_ALL_USER_DATA=1` | With the user-data purge property, also clean verified signed-out Windows profiles. |

## Windows 11 context menu

A signed build includes a sparse package for the modern Explorer menu. Use an existing signing certificate with a private key in `Cert:\CurrentUser\My`. Windows registers the package for each signed-in user. Test installation, updates, and removal in a disposable Windows VM. [Package identity and external location](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps)

## Licenses

[Drivio license](../../LICENSE) · [Third-party notices](../THIRD-PARTY-NOTICES.md) · [WireGuard component licenses](../../network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt)

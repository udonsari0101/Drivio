# Windows installers

Build on Windows with the .NET 10 SDK, Go 1.27.4 or later, and Visual Studio Desktop Development with C++ and the Windows SDK. Add the ARM64 C++ components when building for ARM64.

```powershell
powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1 -Architecture x64
```

The script writes the MSI and setup EXE to `<ArtifactsPath>\installer\out` and prints their SHA-256 hashes. WiX is restored through NuGet. The setup EXE includes WinFsp 2.2 for PCs with a missing driver or WinFsp 2.0/2.1. It installs the matching .NET Desktop Runtime if needed. Prerequisite URLs and hashes are in [prerequisites.psd1](prerequisites.psd1).

## Build options

| Option | Purpose |
| --- | --- |
| `-Architecture x64\|x86\|arm64` | Build for the selected Windows architecture. Use a separate artifacts folder for each architecture. |
| `-ArtifactsPath <folder>` | Use this artifacts folder instead of `engine/artifacts`. Keep the path under 135 characters for WiX. |
| `-PrerequisitesPath <folder>` | Reuse downloaded prerequisite installers from this directory. |
| `-MsiOnly` | Build only the MSI. |
| `-EmbedDotNetRuntime` | Include the .NET Desktop Runtime installer for offline setup. |
| `-PackageSigningCertificateThumbprint <thumbprint>` | Include the signed Windows 11 context-menu package. |
| `-CodeSigningCertificateThumbprint <thumbprint>` | Sign and timestamp the Drivio binaries and Windows installers with the publisher's code-signing certificate. |
| `-UseNativeAotEnvironment` | Use the MSVC tools and target libraries from the current build environment. |
| `-AllowMissingIcon` | Use the default installer icon when the product icon is unavailable. |

## Install and remove

The MSI installs Drivio, its WireGuard and Tailscale components, and the classic Explorer menu. The optional **Drivio Service** enables public mounts and connections before sign-in. Settings and drives are kept during upgrades.

Use the new **Setup EXE** for upgrades from 0.1.32 or earlier, including unattended deployment (`/install /passive /norestart`). The standalone MSI still supports fresh installs, maintenance and upgrades from 0.1.33 onward. A legacy upgrade through the standalone MSI stops before removing the old product.

The new MSI disables Restart Manager. During `RemoveExistingProducts`, an older cached MSI can still request application shutdown. Setup declines that request in every display mode instead of closing Explorer or trying to start a new shell under the installer's identity. Ordinary files-in-use prompts still allow retry or cancellation. A loaded extension can stay in memory until sign-out; Windows may defer file operations until a reboot. `/norestart` prevents an automatic reboot, not application shutdown.

Open **Options** to choose the installation folder, Start menu and desktop shortcuts, automatic launch at Windows sign-in, and the optional service. The Start menu shortcut is selected by default. The service requires the default Drivio folder in Program Files. Review the license and check the agreement box before choosing **Install**.

| MSI property | Effect |
| --- | --- |
| `DRIVIO_INSTALL_START_MENU=0` | Omit the Start menu shortcut from a new installation. |
| `DRIVIO_INSTALL_DESKTOP_SHORTCUT=1` | Create a desktop shortcut on a new installation. |
| `DRIVIO_INSTALL_AUTOSTART=1` | Enable launch at Windows sign-in for a new profile. Saved Drivio preferences take precedence. |
| `DRIVIO_INSTALL_CLI_PATH=0` | Skip the machine PATH entry for `drivio`. The default is on. Setup remembers this choice across upgrades. A manually registered installation folder or an existing local command takes precedence. |
| `DRIVIO_INSTALL_SERVICE=1` | Install the optional service on a new installation. |
| `INSTALLFOLDER=<folder>` | Set a custom installation directory. Upgrades use the saved installation folder by default. |
| `DRIVIO_PURGE_USER_DATA=1` | Remove the uninstalling user’s Drivio profile. |
| `DRIVIO_PURGE_ALL_USER_DATA=1` | With the user-data purge property, also clean verified signed-out Windows profiles. |

## Publishing updates

Set `Version` in `Version.props` before building. For version `0.1.25`, publish a GitHub Release tagged `v0.1.25` and upload the setup EXEs with their generated names, such as `Drivio-Setup-0.1.25-x64.exe`. Drivio uses the matching native architecture and the SHA-256 digest provided by GitHub.

Both Windows build scripts accept `-CodeSigningCertificateThumbprint` or the `DRIVIO_CODE_SIGNING_CERTIFICATE_THUMBPRINT` environment variable. Use a valid code-signing certificate with its private key available in `Cert:\CurrentUser\My`. The build verifies the timestamped Authenticode signatures. The certificate for the optional Explorer context-menu package is selected separately. [SignTool documentation](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool)

## Windows 11 context menu

A signed build includes a sparse package for the modern Explorer menu. Use an existing signing certificate with a private key in `Cert:\CurrentUser\My`. Windows registers the package for each signed-in user. Test installation, updates, and removal in a disposable Windows VM. [Package identity and external location](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps)

## Licenses

[Drivio license](../../LICENSE) · [Third-party notices](../THIRD-PARTY-NOTICES.md) · [WireGuard component licenses](../../network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt)

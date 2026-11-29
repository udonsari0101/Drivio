# Drivio installers

Two installers are built per target architecture from this folder with the WiX Toolset 5.0.2:

| Output | What it is |
|---|---|
| `Drivio-<version>-<architecture>.msi` | The Windows Installer package of Drivio: per-machine, into the native Program Files folder. |
| `Drivio-Setup-<version>-<architecture>.exe` | The setup program for users: shows the licence, installs WinFsp 2.2 (embedded) and the matching .NET Desktop Runtime 10 (downloaded from Microsoft at install time) when they are missing, then the MSI (embedded). Where the runtime is installed already it needs no internet connection; `-EmbedDotNetRuntime` builds one that never does. |

The installer is not part of `Drivio.slnx`. `Directory.Build.props`, `Directory.Build.targets` and
`Directory.Packages.props` in this folder end MSBuild's search for those files, so the settings and the central package versions of the product code do not
apply to the WiX projects; the WiX SDK and its extensions are pinned in the project files instead.

```
installer/
  build.ps1                 the build: publish, stage, fetch prerequisites, build MSI and bundle
  prerequisites.psd1        the prerequisites: version, official URL, pinned size and hashes
  licenses/                 licence texts the setup programs show (WiX Toolset MS-RL, .NET MIT)
  msi/Drivio.Msi.wixproj   the MSI (Package.wxs, Package.en-us.wxl)
  bundle/Drivio.Bundle.wixproj   the setup program (Bundle.wxs, Bundle.en-us.wxl)
  prerequisites/            downloaded installers - ignored by git, created by build.ps1
```

## Building

Requirements:

- Windows 10 or 11 on the build machine; the default package is x64, and `-Architecture x86` or `arm64` selects another native target.
- The .NET 10 SDK. Nothing else is installed globally: `dotnet build` restores `WixToolset.Sdk/5.0.2` and the
  `WixToolset.UI`, `.Util`, `.Bal` and `.Netfx` extensions 5.0.2 from nuget.org.
- The Visual Studio C++ build tools (workload "Desktop development with C++": MSVC linker and Windows SDK). The
  File Explorer extension is published with native AOT, and every native-AOT publish needs them
  (https://aka.ms/nativeaot-prerequisites). `build.ps1` checks for them first and stops with that message.
  Automatic discovery for ARM64 requires `Microsoft.VisualStudio.Component.VC.Tools.ARM64` and the Windows SDK
  target libraries. A prepared command environment can supply the same native tools with `-UseNativeAotEnvironment`.
- The product icon `assets/icons/drivio.ico` (the App's icon). A missing icon stops the build, unless
  `-AllowMissingIcon` is given.
- Internet access: NuGet packages (first build), the WinFsp MSI (first build; later builds reuse the download in
  `installer/prerequisites/` after checking its hash again), and a size check of the .NET runtime's download location
  (every bundle build, so that a broken pin shows at build time; the runtime itself is downloaded only with
  `-EmbedDotNetRuntime`).

```powershell
powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1
powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1 -Architecture x86 -ArtifactsPath D:\build\drivio-x86
powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1 -Architecture arm64 -ArtifactsPath D:\build\drivio-arm64
```

| Parameter | Effect |
|---|---|
| `-Architecture x64\|x86\|arm64` | The native target architecture (default `x64`). Use a separate artifacts folder for each target. |
| `-ArtifactsPath <folder>` | Artifacts folder (default `engine/artifacts`). Everything is written below `<folder>\installer\`; the product builds of the publish step use the same folder, as `dotnet build --artifacts-path` does. At most 135 characters: the native helper of the WiX build accepts no path over 260 characters, and the bundle's deepest intermediate file lies about 120 below this folder. |
| `-PrerequisitesPath <folder>` | Where the downloaded prerequisite installers are kept (default `engine/installer/prerequisites`). |
| `-MsiOnly` | Build the MSI only: no download, no bundle. |
| `-EmbedDotNetRuntime` | Embed the .NET Desktop Runtime installer, for installations without internet access. It is then downloaded and checked at build time, and the setup program redistributes it (see [Licences](#licences-and-redistribution)). |
| `-AllowMissingIcon` | Build without the product icon when it is missing (Settings > Apps and the setup program then show Windows' generic icons). |
| `-PackageSigningCertificateThumbprint <SHA-1 thumbprint>` | Add the signed Windows 11 sparse package. The certificate must be valid, have a private key in `Cert:\CurrentUser\My`, and its subject becomes the package publisher. The build only reads the certificate and signs with it; it does not create or trust one. Without this parameter, the classic File Explorer menu is packaged. |
| `-UseNativeAotEnvironment` | For a prepared MSVC and Windows SDK command environment, use `link.exe` and `lib.exe` from `PATH` and the libraries for the selected architecture from `LIB`. Passes the environment to NativeAOT for the Explorer extension. The default discovers the installed Visual Studio component. |

The outputs are copied to `<ArtifactsPath>\installer\out\`, and the script prints their size and SHA-256.

### Optional Windows 11 context menu package

The manifest follows [Microsoft's File Explorer command](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/integrate-packaged-app-with-file-explorer)
and [external-location package](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps)
guides.

Build the modern context-menu package only on a dedicated signing/build machine. The signing certificate must
have a private key in that user's `Cert:\CurrentUser\My` store; its subject is copied into the sparse package's
`Publisher` and the App executable's embedded `msix` identity. The build script never changes a certificate
store or installs the package. For a disposable test machine, a development certificate can be created by its
owner with the PowerShell procedure in [Microsoft's package-signing guide](https://learn.microsoft.com/en-us/windows/msix/package/create-certificate-package-signing).

```powershell
powershell -ExecutionPolicy Bypass -File engine\installer\build.ps1 -MsiOnly `
  -PackageSigningCertificateThumbprint <40-hex-digit-thumbprint>
```

The build writes a signed `Drivio.Shell.msix` beside the MSI and embeds it in the MSI with the external logo and
an identity sidecar. The package contains only its manifest; `shell\Drivio.ShellExtension.dll` and the App stay
in the MSI installation folder. The Host registers the package with that folder as the external location for
each Windows user who starts the App. On a disposable test machine, the owner must trust a self-signed
certificate's **public** `.cer` in that test user's `Cert:\CurrentUser\TrustedPeople` store before expecting
package registration. A production certificate needs a trusted chain. Keep the signing private key and PFX in
the signing environment. Verify registration and cleanup in a standard test account on a clean VM. The setup
built without a signing certificate uses the classic File Explorer menu.

An update with a newer package version is attempted without first removing the previous registration. A
rebuild with the same version keeps the existing registration at the same external installation folder; increase
the product version when the manifest or installation folder
changes. The current-user unregister command can identify its package by the external installation folder when
the signed MSIX and identity file are missing. In the default MSI uninstall, other users' registrations are left
in place. Each participating user can run `Drivio.Host.exe --unregister-shell` before removal. The separate
opt-in cleanup described below can remove an exactly matched registration for a verified signed-out user.

What `build.ps1` does:

1. Reads the version from the repository's MSBuild properties (`Version` in `engine/Directory.Build.props`,
   evaluated through `Drivio.App.csproj`; `0.1.0` today). Only when no version is defined does it fall back to
   `0.1.0`, with a warning. The version must have three fields (Windows Installer compares major.minor.build).
2. Publishes, Release, `win-<architecture>`: `Drivio.App`, `Drivio.Host`, `Drivio.Cli` and `Drivio.Service` framework-dependent (no
   self-contained runtime, no single file), and `Drivio.ShellExtension` with native AOT (the project sets
   `PublishAot`).
3. Stages the installed layout. The App, Host and CLI share one folder; the service's executable and the few files
   only it uses go to the optional feature. A file that several executables ship is installed once; when their
   builds of it differ, the higher file version is taken and the script says so, and it stops when there is no
   version to choose by. Debug symbols and documentation XML are not installed.
4. Downloads the WinFsp MSI listed in `prerequisites.psd1` and refuses it when its SHA-256 differs from the pin (a
   mismatching cached file is downloaded again; a mismatching download is deleted). For the .NET Desktop Runtime it
   checks only that Microsoft's download location answers with the pinned size; the setup program downloads the
   file at install time and the setup engine checks its size and SHA-512 (Burn verifies payloads by SHA-512). With
   `-EmbedDotNetRuntime` the runtime is downloaded as well and must match its SHA-256, SHA-512 and size pins.
5. Builds `bundle/Drivio.Bundle.wixproj`, which builds the MSI through its project reference, with
   `dotnet build -c Release`. The product icon becomes the MSI's icon in Settings > Apps (`ARPPRODUCTICON`) and the
   setup program's icon (`installer/Directory.Build.targets`). Every WiX warning, ICE validation included, is an
   error (`TreatWarningsAsErrors`); the few suppressions are listed under [Validation](#validation).

## The MSI

Installed layout (the native Program Files folder, `ProgramFiles6432Folder\Drivio` in WiX):

```
Drivio.App.exe, Drivio.Host.exe, Drivio.Cli.exe and their libraries, *.deps.json, *.runtimeconfig.json
help\en\*.html, help\ko\*.html, help\help.css  offline help in the interface language
Drivio.Service.exe, Drivio.Service.dll, ...   only with the Service feature
shell\Drivio.ShellExtension.dll               the native-AOT File Explorer extension
shell\Drivio.Shell.msix                         signed Windows 11 context-menu package, only in a signed build
shell\Drivio.Shell.identity.xml                 publisher identity for cleanup if the MSIX file is missing
shell\Drivio50.png, Drivio150.png, Drivio44.png  external package logos, only in a signed build
LICENSE.txt                                     the GPL-3.0 (LICENSE of the repository)
UPSTREAM.md                                     the original engine source and change notice
THIRD-PARTY-NOTICES.md                          the third-party components and their licences
notices\*.THIRD-PARTY-NOTICES.txt               the notice files of the .NET packages, which THIRD-PARTY-NOTICES.md
                                                incorporates by reference
Start menu: "Drivio" -> Drivio.App.exe
```

Features:

| Feature | Default | Content |
|---|---|---|
| `Main` "Drivio" | always | App, Host, CLI, libraries, shell extension, licence and notices, Start-menu shortcut. |
| `Service` "Drivio Service (optional)" | off (decision D-04) | `Drivio.Service`, registered through the ServiceInstall / ServiceControl tables exactly as its own `--install` registers it: service name `DrivioService`, display name "Drivio Service", its description, own process, automatic start, Local System, normal error control, no arguments; pre-shutdown time 300 s (`EngineLimits.ShutdownFlushAllowanceMilliseconds`), unrestricted service SID; restart after one minute, twice, reset after one day. It is stopped before its files are replaced or removed, removed at uninstall, and started after installation without waiting (a service that cannot start yet does not fail the installation; Windows starts it at boot). |

Public properties:

| Property | Effect |
|---|---|
| `DRIVIO_INSTALL_SERVICE=1` | Select the Service feature for a new installation. In the MSI's own dialogs it is the item below "Drivio" in the feature tree (the setup program has no feature page: there it is this variable). To add or remove it later: `msiexec /i Drivio-<version>-x64.msi ADDLOCAL=Service` or `REMOVE=Service`, or "Change" in the MSI's dialogs. |
| `DRIVIO_PURGE_USER_DATA=1` | At uninstallation, also remove the uninstalling user's data and start-up entry (CLI-005 / PER-012). It does not remove another user's data. |
| `DRIVIO_PURGE_ALL_USER_DATA=1` | With `DRIVIO_PURGE_USER_DATA=1`, also ask a SYSTEM action to clean verified, signed-out local profiles of other users (`Drivio.Host.exe --uninstall-cleanup --all-users`). The second property alone has no effect. Other users' sparse package registrations are currently preserved; see Known limits. |
| `INSTALLFOLDER=<folder>` | Another installation folder. It is not remembered: an update without it installs to the default folder again. |

Behaviour:

- **Not done by the package** (SVC-011): no File Explorer registration and no start-up (Run) entry - the installed
  App writes both for each user, and "Start with Windows" is on for a fresh installation (D-23) -, no firewall
  rule, no event-log source, no WebView2 installation, no Explorer restart, no telemetry.
- **Windows 11 menu**: a build with `-PackageSigningCertificateThumbprint` includes a signed sparse MSIX. The
  App's embedded identity metadata, the package publisher and the signing certificate subject match. On first
  start, `Drivio.Host --register-shell` registers the classic menu and then uses `PackageManager` to register the
  sparse package with the installation folder as its external location for that Windows user. A missing package
  or untrusted certificate leaves the classic menu available without failing the command. The package is not
  provisioned for all users. On uninstall, the Host removes the uninstalling user's package registration before
  the MSI removes the files; other users must unregister their own copy before an administrator uninstalls the
  per-machine MSI. The optional all-user purge can remove matching package registrations for verified profiles.
- **Updates** (PER-010): a major upgrade, also for the same version (a rebuilt package replaces the installed one).
  The old version is removed first; nothing below `%LocalAppData%\Drivio` is touched and the uninstall actions
  below do not run during an upgrade, so drives and settings stay. Feature choices carry over. A newer installed
  version stops the package with "A newer version of Drivio is already installed."
- **Running programs**: Windows Installer's Restart Manager closes a running App and Host when their files are
  replaced or removed (the dialogs and the setup program ask first; a silent installation closes them). Both
  processes answer the end-session messages: the Host saves pending uploads and unmounts before it ends.
- **Uninstallation**, for the user who uninstalls (deferred custom actions running as that user, before the files
  are removed; their exit codes are ignored, so they never make the uninstallation fail):
  `Drivio.Host.exe --unregister-shell`, which removes that user's File Explorer registration and start-up (Run)
  value, and `Drivio.Host.exe --uninstall-cleanup` as well when `DRIVIO_PURGE_USER_DATA=1`, which also removes the
  user's configuration, secrets, cache and logs. Both are skipped when no .NET 10 runtime is left to run the Host (found the way the
  .NET host finds it: the install location .NET registers, or the default folder), because the executable would
  only show the runtime's "install .NET" message. A major upgrade runs neither. The event-log source the service
  may create for itself at run time is removed with the Service feature.
- **Opt-in other-user cleanup**: only the combination `DRIVIO_PURGE_USER_DATA=1 DRIVIO_PURGE_ALL_USER_DATA=1` runs a separate deferred SYSTEM action with
  `--uninstall-cleanup --all-users`. The normal command without `--all-users` never expands its scope. The SYSTEM
  command accepts only ordinary SIDs with a profile directly below Windows' profiles directory, skips loaded
  profiles, requires the profile and data paths to have the expected owner, rejects reparse points, and deletes
  only known product folders below `AppData\Local\Drivio`. It removes a Run/StartupApproved entry only when its
  command equals this installation's App command; classic Explorer keys are removed only when their class,
  handler and DLL values exactly match the installed extension. Custom profile locations, moved cache folders,
  unknown data and ambiguous registrations are left intact. For each profile that passes those checks, a matching
  sparse package is removed only when its name, publisher and external path match this installation. The command
  targets that profile's SID and exact package full name, then checks that the registration is gone. The selective
  command remains unverified on supported Windows versions and signed-out profiles. Recursive deletion has a residual race if a privileged
  process changes a tree after its final preflight. Verify the current-user purge and the opt-in all-user purge
  separately in a disposable VM using test profiles.
- **Cleanup failure reporting**: all uninstall cleanup actions use `Return="ignore"` so a failed cleanup never
  prevents product removal. Windows Installer records the custom action's return value in its log, but the EXE's
  per-profile diagnostics are not reliably surfaced by this WiX EXE action, and the current command does not
  request `--verbose`. Use the bundle's `/log <file>` switch in disposable-VM verification and inspect the MSI
  child log for action failure; the normal uninstall UI cannot promise a complete per-profile report. A reliable
  visible report would require a separate installer UI or durable diagnostic channel, not merely a changed return
  flag. See [Windows Installer custom action return values](https://learn.microsoft.com/en-us/windows/win32/msi/custom-action-return-values)
  and [return processing options](https://learn.microsoft.com/en-us/windows/win32/msi/custom-action-return-processing-options).
- **Other-user package registration**: the in-process `PackageManager.RemovePackageAsync` API removes a package
  for the current user or, with `RemovalOptions.RemoveForAllUsers`, for every user. The latter would also remove
  registrations of loaded or unsafe profiles that cleanup deliberately skipped. `CleanupPackageForUserAsync`
  applies after the entire Windows profile is deleted, which this uninstall never does. The opt-in SYSTEM action
  instead invokes the documented `Remove-AppxPackage -User <SID>` with the exact package full name after a
  per-profile safety check. It reports failure if the command fails or the registration remains. Fake-runner tests
  cover the selection and failure paths; package deployment in a signed-out second account still requires a
  disposable-VM run. See [PackageManager removal](https://learn.microsoft.com/en-us/uwp/api/windows.management.deployment.packagemanager.removepackageasync),
  [per-user cleanup constraints](https://learn.microsoft.com/en-us/uwp/api/windows.management.deployment.packagemanager.cleanuppackageforuserasync),
  and [PowerShell's user parameter](https://learn.microsoft.com/en-us/powershell/module/appx/remove-appxpackage?view=windows-11).
- **Architecture** (D-24): separate native x86, x64 and ARM64 packages. The setup and MSI refuse a different
  native processor before installation; each carries the matching application, service, File Explorer extension
  and .NET Desktop Runtime. WinFsp's official MSI contains all three architectures.
- **Windows versions** (D-24): the installer accepts Windows 10 version 1607 (build 14393) or later. For Windows
  10, .NET 10 support is limited to the still-serviced LTSC and Enterprise editions; a build number alone cannot
  identify that support status. Windows 7 and 8.1 cannot run this .NET 10 build. The older Windows 10 and non-x64
  paths still require owner-run disposable VM verification before claiming operational support.
  Sources: [.NET 10 Windows support](https://learn.microsoft.com/en-us/dotnet/core/install/windows),
  [native AOT target architectures](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/),
  [WinFsp's all-architecture installer](https://github.com/winfsp/winfsp/wiki/WinFsp-on-ARM64), and
  [WiX's architecture-dependent Program Files folder](https://docs.firegiant.com/wix/whatsnew/faqs/).

## The setup program

Its first page shows the licence: Drivio's GPL-3.0, with a note on the programs the setup also installs, followed
by the licences of the parts of the setup program itself (below). The chain:

| Package | Installed when | Detected through |
|---|---|---|
| WinFsp 2.2 (`winfsp-2.2.26323.msi`, unmodified) | no WinFsp 2.x is installed | the upgrade code all WinFsp 2.x installers share (`{5466A3D8-3AA1-4240-B6A0-3A051940A3EC}`) |
| .NET Desktop Runtime 10.0.15 for the selected architecture (Microsoft's unmodified installer, `/install /quiet /norestart`), **downloaded** at install time from Microsoft's download location and checked against the pinned size and SHA-512 before it runs; embedded only in an `-EmbedDotNetRuntime` build | no matching Microsoft.WindowsDesktop.App 10.x is installed | the .NET hosting layer, as `dotnet --list-runtimes` does: the WiX NetFx extension's `DotNetCoreSearch` calls `hostfxr_get_dotnet_environment_info`, which reads the install location .NET registers and lists the version folders of `shared\Microsoft.WindowsDesktop.App`. Burn's own registry and file searches cannot enumerate version folders. |
| `Drivio-<version>-<architecture>.msi` | always | - |

- **Refusals**, each with its own message: Windows older than 10 version 1607; a processor different from the selected package architecture;
  an installed WinFsp 1.x (upgrade code `{82F812D9-4083-4EF1-8BC8-0F1EDA05B46B}`), which cannot be upgraded in
  place (SVC-011). They are checked for a new installation only and never block a repair or an uninstallation.
- WinFsp and the .NET runtime are **permanent**: removing Drivio leaves them installed, for they are separate
  products other programs may use. WinFsp keeps its own entry in Settings > Apps; the Drivio MSI is listed only
  through the setup program's entry. The prerequisite installers are not kept in the package cache.
- Where the runtime is missing, installing needs an internet connection (the setup engine downloads with the
  system's proxy settings); everything else is in the setup program.
- **Command line** (variables as `NAME=value`): `DRIVIO_INSTALL_SERVICE=1` for the service;
  `/uninstall DRIVIO_PURGE_USER_DATA=1` to remove only the uninstalling user's data, or add
  `DRIVIO_PURGE_ALL_USER_DATA=1` to also clean verified other users (run the cached setup program from
  `%ProgramData%\Package Cache`, or a copy of the same version). `/quiet`, `/passive`, `/log <file>` and
  `/layout <folder>` are the standard switches of the WiX setup engine (`/layout` downloads the runtime too).
- The last page offers "Launch", which starts the App for the user who ran the setup; the App then sets itself up
  for that user.

## Prerequisites and their pins

| Prerequisite | Version | In the setup program | Source | Pins |
|---|---|---|---|---|
| WinFsp | 2.2.26323 ("WinFsp 2026", release `v2.2`) | embedded | https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi | SHA-256 `36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19` (as in the release notes) |
| .NET Desktop Runtime x64 | 10.0.15 | downloaded at install time (embedded with `-EmbedDotNetRuntime`) | https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/windowsdesktop-runtime-10.0.15-win-x64.exe | size 60,066,584 bytes; SHA-512 `F838960962172F1A769C49FA600E6F60F56F8D08A28E3CB878890FFC2E3A7A2E1B65697588E23EFA767B8B8E8523EC01F55E875120507DDE16D9A0869102DAB3` (as in Microsoft's release metadata); SHA-256 `E61B030C1673EDFA3C0844502EFF83198C46AF9E7DF70DFC6E2EFC5B11EA513A` |
| .NET Desktop Runtime x86 | 10.0.15 | same, in an x86 bundle | https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/windowsdesktop-runtime-10.0.15-win-x86.exe | size 55,617,744 bytes; SHA-512 `9A6D83C00AA9E292085CA234C0074CFF67070AE48832F64E9184B2F062B0AF05052626BEE633BD87E5DF0837958435A5098D84E2E969A18CB43F3F65F73E0F74`; SHA-256 `0F55FC79174EA8DAA11C339FBA629B286BA6CADBB920A77DE366B408B15315A5` |
| .NET Desktop Runtime ARM64 | 10.0.15 | same, in an ARM64 bundle | https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/windowsdesktop-runtime-10.0.15-win-arm64.exe | size 54,076,376 bytes; SHA-512 `B779FE1854152758E3DCCE804DF4BE6CCEA9C13507C764A42583DB6817B0D34D05458DD9530A5B377DE352E636B77485279391CFC8F9F7D95611E1C1FF659796`; SHA-256 `AB46299E102BDE89C8B8C19F5E53EB47064513F33BFD2D5FC84BF623FBF00B50` |

To move to a newer release, change all fields of the entry together in `prerequisites.psd1`, after checking the
file against the hash its publisher states.

WinFsp 2.2.26323 is the official 2.2 release, and the product's binding, `winfsp.net`, is pinned to the same
version, so the driver the setup program installs and the binding are in step. The binding works with every WinFsp
2.x driver (Drivio accepts 2.0 or later).

## Licences and redistribution

- **Drivio** is GPL-3.0-only. The licence text is the first page of both setup programs and `LICENSE.txt` in the
  installation folder.
- **WinFsp** (https://github.com/winfsp/winfsp) is licensed under the GPLv3 with the WinFsp FLOSS exception.
  Permission 2 of the exception allows distributing **unmodified** binary releases of the WinFsp installer, which
  is what the setup program contains, provided that the distributing software (1) is under a free or open-source
  licence - Drivio is GPL-3.0 -, (2) includes the notice "WinFsp - Windows File System Proxy, Copyright (C) Bill
  Zissimopoulos" and a link to the WinFsp repository in its user interface and in its user-facing documentation -
  the setup program's licence page carries both, as do this document and the About section of the App -, and
  (3) is not linked or distributed with proprietary software. Independently of the exception, the GPLv3 itself
  allows conveying the unmodified installer, with its corresponding source available: it is published at
  https://github.com/winfsp/winfsp/tree/v2.2.
  The setup program carries no other third-party program: the .NET Desktop Runtime is downloaded from Microsoft
  (below), so nothing proprietary is distributed with WinFsp. An `-EmbedDotNetRuntime` build does carry Microsoft
  files under non-free licences; for such a build, whether that is "distributed with proprietary software" in the
  sense of condition 3 is a judgement for the owner, and where it is, the redistribution rests on the GPLv3 alone
  (Drivio, being GPLv3 itself, does not need the exception to use WinFsp).
- **.NET Desktop Runtime** is Microsoft software (https://github.com/dotnet/core/blob/main/license-information-windows.md):
  mostly MIT, but `coreclr.dll`, `PresentationNative_cor3.dll`, `vcruntime140_cor3.dll`, `wpfgfx_cor3.dll` and
  others are under the .NET Library License (https://dotnet.microsoft.com/dotnet_library_license.htm) and
  `D3DCompiler_47_cor3.dll` under the Windows SDK licence. **Drivio does not redistribute it**: where it is
  missing, the setup program downloads Microsoft's unmodified installer from Microsoft's own download location and
  runs it, so the user receives it from Microsoft under Microsoft's terms; the licence page says so. Only an
  `-EmbedDotNetRuntime` build redistributes it. The .NET Library License allows that with an application, on
  conditions (among them that end users agree to terms that protect it at least as much as that licence, and an
  indemnity towards Microsoft); the licence page of such a build names those terms.
- **WiX Toolset 5.0.2** (Microsoft Reciprocal License, MS-RL): the MSI contains parts of it (the dialogs and the
  custom-action libraries of the UI and util extensions), the setup program its engine, the standard bootstrapper
  application and the .NET search extension. MS-RL asks for a copy of the licence and the source of those files to
  go with them: the licence pages carry `licenses/WiX-Toolset.LICENSE.txt` and the source location
  (https://github.com/wixtoolset/wix/tree/v5.0.2). WiX 5 is used rather than 6, which adds the terms of the Open
  Source Maintenance Fee.
- **hostfxr.dll** of .NET (MIT), inside the .NET search extension: `licenses/dotnet.LICENSE.txt` is on the setup
  program's licence page.

## Validation

Test fresh installation, the optional service, upgrade and uninstall on a clean Windows VM matching the
package's architecture. Use disposable test profiles and restore a checkpoint between scenarios. WinFsp
and the .NET Desktop Runtime can remain installed after uninstall.

ICE validation runs as part of the build (no elevation needed), and `wix msi validate` reports the same. Suppressed,
each for the reason written in `msi/Drivio.Msi.wixproj`:

| Suppressed | Why |
|---|---|
| ICE43, ICE57 | They take the Start-menu folder for a per-user location by its name. The package is per-machine (`ALLUSERS=1`), so the shortcut goes to the Start menu of all users, like the file it belongs to; the package writes no per-user data at all. |
| ICE61 | The upgrade includes the same version on purpose (`AllowSameVersionUpgrades`). |
| WIX1149 | The Windows Installer SDK documents its failure-actions table as not working; the failure actions are set with `util:ServiceConfig` instead. The warning also covers the `MsiServiceConfig` table, still used for the pre-shutdown time and the service SID type, which no WiX custom action sets. |

## Checking the outputs without installing

```powershell
$wix = "$env:USERPROFILE\.nuget\packages\wixtoolset.sdk\5.0.2\tools\net472\x64\wix.exe"
& $wix msi validate -sice ICE43 -sice ICE57 -sice ICE61 Drivio-0.1.0-x64.msi     # ICE validation
msiexec /a Drivio-0.1.0-x64.msi /qn TARGETDIR=C:\temp\drivio-admin              # unpacks the files only
& $wix burn extract Drivio-Setup-0.1.0-x64.exe -oba C:\temp\ba -o C:\temp\payload  # the bundle's parts
& $wix msi decompile Drivio-0.1.0-x64.msi -o C:\temp\Drivio.wxs                 # the tables as source
```

An administrative extraction (`msiexec /a`) writes the files below the MSI's architecture-specific Program Files
staging folder and registers nothing.

## Known limits

- The separately opted-in all-user uninstall cleanup preserves loaded, nonstandard or unsafe other-user profiles
  and registrations whose ownership cannot be established from the installation's identity and paths.
- The service's machine-wide data (`%ProgramData%\Drivio`) stays after the Service feature is removed;
  `Drivio.Service --uninstall --purge` removes it.
- When File Explorer has the extension loaded during an update or an uninstallation, Restart Manager can list
  Explorer among the programs to close, or Windows replaces the file at the next restart.
- The installation folder is fixed (no folder page); English only; the MSI and the setup program are not signed.
- x86 and ARM64 have build paths and pinned prerequisites; installation, Explorer loading, service boot and
  upgrade/uninstall still need separate native-architecture VM checks before release.

<p align="center"><img src="assets/icons/drivio.png" width="80" height="80" alt="Drivio application icon"></p>

<h1 align="center">Drivio</h1>

<p align="center">Mount cloud storage, NAS, and object storage in your file manager.</p>

<p align="center"><a href="#features">Features</a> · <a href="#getting-started">Getting started</a> · <a href="#build-from-source">Build from source</a> · <a href="#transfer-validation">Transfer validation</a> · <a href="README.ko.md">한국어</a></p>

![Drivio's Windows desktop showing sample drives](assets/screenshots/drivio-desktop.png)

## Features

- Work with remote files through a drive letter or mount folder on Windows, or a FUSE mount folder on Linux and macOS.
- Connect to cloud providers, WebDAV, SFTP, FTP, and object storage such as Amazon S3, Backblaze B2, Azure Blob Storage, and Google Cloud Storage.
- Manage transfer activity, pending uploads, cache retention, and bandwidth limits. File locking, versions, trash, and share links depend on the provider.
- Use the Windows desktop client and CLI with WinFsp. The optional Windows service supports shared mounts and connections before sign-in.

Drivio keeps its configuration in a local profile and connects directly to the storage and sign-in services you configure.

<details>
<summary>See the Add drive screen</summary>

![Storage choices in Drivio's Add drive screen](assets/screenshots/drivio-add-drive.png)

</details>

## Getting started

- **Windows installer**. Run `Drivio-Setup-*.exe`, then open Drivio from the Start menu.
- **Windows portable**. Extract the ZIP and open `Drivio-Portable.cmd`. The portable launcher stores its profile next to the app. With WinFsp available, use **Add drive** to choose your storage provider and mount location.
- **Linux and macOS portable**. Extract the archive to a writable folder and run `./drivio-portable`. Mounting uses the platform's system driver. An installed copy uses the operating system's per-user profile directory.
- **Desktop preview**. Run `dotnet run --project ui/Drivio.Desktop.csproj -- --demo` to open the Avalonia interface with sample drives.

## Build from source

| Platform | Desktop and mount driver | Build outputs |
| --- | --- | --- |
| Windows | WPF and WinFsp | Portable ZIP, MSI, setup EXE |
| Linux | Avalonia and FUSE 3 | Portable tar.gz, Debian package |
| macOS | Avalonia and macFUSE | App bundle, portable ZIP, installer PKG |

### Windows

Use Windows with the .NET 10 SDK. From the repository root, build the portable package or the installer.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\packaging\windows\New-Portable.ps1 -Architecture x64 -OutputPath artifacts\release
powershell -NoProfile -ExecutionPolicy Bypass -File .\engine\installer\build.ps1 -Architecture x64
```

The installer build also needs Visual Studio C++ Desktop Development tools and the Windows SDK. The setup EXE includes WinFsp and can obtain the matching .NET Desktop Runtime. The portable ZIP includes the application runtime and uses the WinFsp driver installed on the machine. [Installer prerequisites and options](engine/installer/README.md)

### Linux and macOS

Build on the target OS with the .NET 10 SDK and a C toolchain. Linux uses the FUSE 3 development headers and `pkg-config`. macOS uses the macFUSE SDK. Linux needs `dpkg-deb` for a Debian package. Add `--portable-only` to build the portable archive by itself.

```sh
sh packaging/unix/build.sh 0.1.0 artifacts/release
```

Windows x64 and Linux x64 have been exercised with local WebDAV mounts. macOS has an ARM64 managed build check, with native mounting and installation still to be verified.

## Transfer validation

### Windows WebDAV comparison

A Windows x64 client with WinFsp mounted the same HTTPS WebDAV server in **Local Disk** and **Network Drive** modes. Uploads used synchronous mode. Upload time includes generating the file through the mount and confirming the remote file size after the upload queue emptied. Each sequential download started on a fresh mount with an empty Drivio cache and computed SHA-256 while reading. Windows and server caches could still affect these measurements.

Each mode transferred a **1 GiB** file in both directions. Both SHA-256 checks matched. The measured rates are for this client and server pair.

| Windows mount mode | Upload | Download |
| --- | ---: | ---: |
| Local Disk | 39.267 s · 26.1 MiB/s | 93.518 s · 10.9 MiB/s |
| Network Drive | 30.827 s · 33.2 MiB/s | 82.168 s · 12.5 MiB/s |

### Transfer recovery

- **38 WebDAV and Nextcloud provider tests passed** against a loopback server, covering request errors, timeouts, upload-session recovery, and temporary metadata failures after the server committed a file.
- **19 virtual filesystem resilience tests and 2 WinFsp adapter tests passed**, covering the transfer engine and Windows mount boundary.

## License

Drivio is distributed under the [GPL-3.0-only license](LICENSE). [Third-party notices](engine/THIRD-PARTY-NOTICES.md)

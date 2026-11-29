<p align="center"><img src="assets/icons/drivio.png" width="80" height="80" alt="Drivio application icon"></p>

<h1 align="center">Drivio</h1>

<p align="center">Mount cloud storage, NAS, and object storage in your file manager.</p>

<p align="center"><a href="#features">Features</a> · <a href="#getting-started">Getting started</a> · <a href="#build-from-source">Build from source</a> · <a href="#transfer-validation">Transfer validation</a> · <a href="README.ko.md">한국어</a></p>

![Drivio's Windows desktop showing sample drives](assets/screenshots/drivio-desktop.png)

## Getting started

- **Windows installer**. Run `Drivio-Setup-*.exe` and open Drivio from the Start menu.
- **Windows portable**. Extract the ZIP to a writable folder, install WinFsp, and run `Drivio-Portable.cmd`. The profile is stored in the adjacent `data` folder.
- **Linux and macOS portable**. Install FUSE 3 on Linux or macFUSE on macOS. Extract the archive to a writable folder and run `./drivio-portable`.

Choose **Add drive**, select a storage provider, and enter its connection details. On Windows, the provider list can be searched or filtered by Personal, Business, Enterprise, or NAS.

<details>
<summary>Add drive screen</summary>

![Storage choices in Drivio's Add drive screen](assets/screenshots/drivio-add-drive.png)

</details>

## Features

### Drive mounts

| Windows mode | When to choose it |
| --- | --- |
| **Local Disk** | Windows reports a fixed drive. Use it with apps that require a local drive or reject mapped network drives. |
| **Network Drive** | Windows reports a mapped network drive. Use it when you want Explorer and other apps to identify the location as remote. |

Both modes read and write the same remote storage through Drivio. They use the same cache and transfer engine. Windows can also mount supported drives inside an empty folder. Linux and macOS use mount folders.

A **private** drive belongs to the current Windows session. A **public** drive is available to other users on the same computer through the optional service. The service can connect before sign-in. A public local disk can also be shared over the LAN when LAN sharing is enabled.

### Storage and sign-in

Drivio connects to cloud storage, WebDAV, SFTP, FTP, NAS presets, and object stores such as Amazon S3, Backblaze B2, Azure Blob Storage, and Google Cloud Storage. Server-based providers use the address and credentials you enter. OAuth providers sign in through your browser.

For **Google Drive** on Windows, choose **Register and sign in** in the connection form. Enable the Drive API in your Google Cloud project, create a **Desktop app** OAuth client, and import its downloaded JSON. Drivio fills the client ID and secret and keeps the registration in your profile for future drives. [Google Drive setup](https://developers.google.com/workspace/drive/api/quickstart/python)

### Proxy and VPN

- **Application proxy**. Configure an HTTP or SOCKS5 proxy under Settings and enable it for the drives that need it.
- **WireGuard per drive**. Turn on **WireGuard VPN** in the connection form and import a client `.conf`. Drivio stores the profile with the drive's secrets and uses the tunnel assigned to that drive.
- **Other VPNs**. Connect OpenVPN, IKEv2, or another VPN in its own client to use the system route. On Windows, choose **External VPN gateway (SOCKS5)** and enter the VPN gateway's address and port to apply it to one drive.

The WireGuard route supports TCP storage protocols including WebDAV and SFTP, plus compatible cloud and object-storage providers. It uses the profile's DNS and AllowedIPs and fails the connection if the tunnel or storage route is unavailable. FTP and FTPS require a different route. An external sign-in browser follows the operating system's route. [WireGuard configuration](https://www.wireguard.com/quickstart/)

When a system VPN is active, the operating system first chooses the route to the WireGuard peer or proxy. Split tunnel rules can alter that hop based on the process and destination. With a localhost gateway, the gateway process opens the outbound connection. SOCKS5 forwards traffic and relies on the VPN or storage protocol for encryption.

### Files, cache, and transfers

| Feature | How it works |
| --- | --- |
| **Activity and pending uploads** | Check progress and retry or cancel jobs from the activity view. For deferred uploads, let the queue finish before closing Drivio or moving its profile. |
| **Cache and bandwidth** | Adjust read and write retention, cache size, and bandwidth limits to match your storage and connection. |
| **File operations** | Use file locking, versions, trash, and share links when the storage provider supports them. |
| **Remote display** | In the Windows app, press `Ctrl+Shift+R` if a remote viewer shows a blank window. Drivio saves the software-rendering preference for that profile. |

## Build from source

| Platform | Desktop and mount driver | Build outputs |
| --- | --- | --- |
| Windows | WPF and WinFsp | Portable ZIP, MSI, setup EXE |
| Linux | Avalonia and FUSE 3 | Portable tar.gz, Debian package |
| macOS | Avalonia and macFUSE | App bundle, portable ZIP, installer PKG |

### Windows

Use Windows with the .NET 10 SDK and Go 1.23.1 or later.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\packaging\windows\New-Portable.ps1 -Architecture x64 -OutputPath artifacts\release
powershell -NoProfile -ExecutionPolicy Bypass -File .\engine\installer\build.ps1 -Architecture x64
```

The installer also needs Visual Studio C++ tools and the Windows SDK. [Installer options](engine/installer/README.md)

### Linux and macOS

Build on the target OS with the .NET 10 SDK, Go 1.23.1 or later, and a C toolchain. Install the FUSE 3 headers and `pkg-config` on Linux or the macFUSE SDK on macOS. Use `--portable-only` to skip the installer.

```sh
sh packaging/unix/build.sh 0.1.0 artifacts/release
```

## Transfer validation

One Windows x64 client transferred a 1 GiB file in each direction to the same HTTPS WebDAV server. Upload time includes file creation and server confirmation. Downloads started with an empty Drivio cache. Both SHA-256 checks matched.

| Windows mount mode | Upload | Download |
| --- | ---: | ---: |
| Local Disk | 39.267 s · 26.1 MiB/s | 93.518 s · 10.9 MiB/s |
| Network Drive | 30.827 s · 33.2 MiB/s | 82.168 s · 12.5 MiB/s |

## License

[GPL-3.0-only](LICENSE) · [Third-party notices](engine/THIRD-PARTY-NOTICES.md) · [WireGuard component licenses](network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt)

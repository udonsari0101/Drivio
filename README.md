<p align="center"><img src="assets/icons/drivio.png" width="80" height="80" alt="Drivio application icon"></p>

<h1 align="center">Drivio</h1>

<p align="center">Mount cloud storage, NAS, and object storage in your file manager.</p>

<p align="center"><a href="#features">Features</a> · <a href="#getting-started">Getting started</a> · <a href="#build-from-source">Build from source</a> · <a href="README.ko.md">한국어</a></p>

![Drivio's Windows desktop showing sample drives](assets/screenshots/drivio-desktop.png)

## Getting started

- **Windows installer**. Run `Drivio-Setup-*.exe` to install Drivio and any required .NET Desktop Runtime or WinFsp 2.2 components. Under **Options**, choose the installation folder, shortcuts, and whether to start at Windows sign-in.
- **Windows portable**. Extract the ZIP to a writable folder, install [WinFsp 2.2 or later](https://github.com/winfsp/winfsp/releases/tag/v2.2), and run `Drivio-Portable.cmd`. The profile is stored in the adjacent `data` folder.
- **Linux installer**. On Debian or Ubuntu, open a terminal in the download folder and run `sudo apt install ./drivio-0.1.25-linux-x64.deb` (use `arm64` on ARM). APT installs the FUSE 3 runtime with Drivio.
- **macOS installer**. Open the PKG for Apple Silicon (`arm64`) or Intel (`x64`), then open Drivio from Applications. The official noncommercial PKG installs macFUSE with Drivio when needed. For extension approval, choose **Settings → General → Set up macFUSE… → Open System Settings** and follow the macOS prompts.
- **Linux and macOS portable**. Extract the archive to a writable folder and run `./drivio-portable`. On Linux the launcher offers to install missing FUSE 3 packages. You can also use `./setup-fuse` (Linux) or `./drivio setup-driver` (macOS).

Choose **Add drive**, select a storage provider, and enter its connection details. On Windows, the provider list can be searched or filtered by Personal, Business, Enterprise, or NAS.

Open **Help** in the connection step for the selected service's setup steps, input fields, and common errors. Double-click a drive in the list to open it in the file manager. A disconnected drive connects first.

If Windows starts Drivio late, open **Settings → General** in the installed app. Enable **Start Drivio with Windows**, then select **Start at sign-in using Windows Task Scheduler**. This runs Drivio under your Windows account. Clear the second option to return to the usual startup list. Enable automatic connection on each drive you want mounted at startup.

Check for [new releases](https://github.com/udonsari0101/Drivio/releases) in **Settings → Update**. On Windows, choose **Download and install** to update the installed app immediately. For portable builds and other platforms, use the releases page.

For automatic updates on Windows, turn on automatic checks and **Install updates automatically when I quit Drivio**. Drivio downloads stable releases in the background and verifies the file size and SHA-256 digest. Once uploads finish, choose **Exit** from the tray to install. Hiding the window or shutting down Windows leaves the installation for later. Windows may ask for administrator approval.

Automatic installation uses the default GitHub feed. Selecting pre-releases or a custom feed turns it off. Skipping a version or turning off automatic installation discards the pending download.

On Windows, update **0.1.32 or earlier** through the app or the new `Drivio-Setup-*.exe`. The standalone MSI blocks this upgrade because it cannot keep Explorer open during removal of the old package. Windows may need a reboot to finish replacing files still in use.

<details>
<summary>Add drive screen</summary>

![Storage choices in Drivio's Add drive screen](assets/screenshots/drivio-add-drive.png)

</details>

## Features

Menu paths below use the Windows desktop client. The available options depend on the platform, mount type, and storage provider.

### Drive mounts

| Windows mode | When to choose it |
| --- | --- |
| **Local Disk** | Windows reports a fixed drive. Use it with apps that require a local drive or reject mapped network drives. |
| **Network Drive** | Windows reports a mapped network drive. Use it when you want Explorer and other apps to identify the location as remote. |

Both modes read and write the same remote storage through Drivio. They use the same cache and transfer engine. Windows can also mount supported drives inside an empty folder. Linux and macOS use mount folders.

A **private** drive belongs to the current Windows session. A **public** drive is available to other users on the same computer through the optional service. Choose **Enable all-user drives** in the mount form to request administrator approval for the service. It can connect before sign-in. A public local disk can also be shared over the LAN when LAN sharing is enabled.

| Mount option | How to use it |
| --- | --- |
| **Automatic connection** | Enable **Connect automatically when Drivio starts** for a drive. In **Settings → General**, enable **Start Drivio with Windows** to launch Drivio at sign-in. An eligible public drive can connect at boot through the Windows service. |
| **Ask for sign-in on every connection** | Ask for storage sign-in again when connecting. The option is available with compatible storage and network routes. |
| **Read-only** | Turn this on under **Mount → Access** to browse and copy files out of the drive while preventing writes through the mount. Useful for archives or reference files. |
| **File lock** | Enable **File lock** under **Mount → Access** to request a lock while a file is open when the provider supports locking. Useful when several people edit files in the same storage. |
| **Drive icon** | In the Windows drive editor, open **Connection → Drive icon → Choose icon** to pick any built-in mark in the light or dark style. **Browse** loads one local `.ico` for both themes. File Explorer applies the selection the next time the drive mounts. |

### Storage and sign-in

Drivio connects to cloud storage, WebDAV, SFTP, FTP, NAS presets, and object stores such as Amazon S3, Backblaze B2, Azure Blob Storage, and Google Cloud Storage. Server-based providers use the address and credentials you enter. OAuth providers sign in through your browser.

- **Mount a folder from your storage.** Use the folder picker when available to expose only the folder you need, such as a project folder in a shared drive.
- **SFTP login folder.** If you see `EXAMPLE` when you sign in, turn on **Use the login folder as the path base** and enter `EXAMPLE` as the remote path. Leave the path empty to mount the login folder itself.
- **Alternate server addresses.** Add backup addresses for supported server-based connections. Drivio can try them when the primary address cannot connect. The addresses share the drive's credentials and folder path.
- **Reconnect.** Drivio retries connections lost to temporary network errors. Open the drive's details to see the current state, the error, and available actions such as retrying or signing in again.

For **Google Drive** on Windows, choose **Register and sign in**. Enable the Drive API in your Google Cloud project and create a **Desktop app** OAuth client. Drop the downloaded JSON into the registration dialog or choose **Import JSON**. If the OAuth app is in **Testing**, add the account you will sign in with under **Google Auth Platform → Audience → Test users** in the same project. [Google Drive setup](https://developers.google.com/workspace/drive/api/quickstart/python) · [OAuth test users](https://developers.google.com/identity/protocols/oauth2/production-readiness/overview)

### Proxy, VPN and authenticated tunnels

- **Application proxy**. Configure an HTTP or SOCKS5 proxy under Settings and enable it for the drives that need it.
- **WireGuard per drive**. Turn on **WireGuard VPN** in the connection form and import a client `.conf`. Drivio stores the profile with the drive's secrets and uses the tunnel assigned to that drive.
- **Other VPNs**. Connect OpenVPN, IKEv2, or another VPN in its own client to use the system route. On Windows, choose **External VPN gateway (SOCKS5)** and enter the VPN gateway's address and port to apply it to one drive.
- **Cloudflare Access**. Select **Cloudflare Access** and enter the published hostname. Drivio verifies and starts the official `cloudflared` client for browser sign-in. SFTP uses the published SSH route. Synology and other WebDAV drives use HTTPS, usually public port `443`. Configure the Cloudflare route to forward to the WebDAV service on the NAS. Use the NAS or SSH server's credentials for storage access after Access sign-in. [Cloudflare Access CLI guide](https://developers.cloudflare.com/cloudflare-one/tutorials/cli/)
- **Tailscale**. Select **Tailscale** and enter the tailnet device's name or IP address. Sign in with your browser when Drivio first joins the tailnet. Drives configured for Tailscale share the Drivio node. An address such as `nas.example-tailnet.ts.net` prompts a Tailscale suggestion that you can accept. [Tailscale MagicDNS](https://tailscale.com/docs/features/magicdns)

Cloudflare Access and Tailscale are available for **Only me** drives. Windows setup and portable packages and the Linux and macOS builds include the Tailscale component. The package includes separate WireGuard and Tailscale license files. Tailnets that require Tailscale audit logs are unsupported.

The WireGuard route supports TCP storage protocols including WebDAV and SFTP, plus compatible cloud and object-storage providers. It uses the profile's DNS and AllowedIPs and fails the connection if the tunnel or storage route is unavailable. FTP and FTPS require a different route. An external sign-in browser follows the operating system's route. [WireGuard configuration](https://www.wireguard.com/quickstart/)

When a system VPN is active, the operating system first chooses the route to the WireGuard peer or proxy. Split tunnel rules can alter that hop based on the process and destination. With a localhost gateway, the gateway process opens the outbound connection. SOCKS5 forwards traffic and relies on the VPN or storage protocol for encryption.

### Transfers and cache

| Feature | Where to find it and what it does |
| --- | --- |
| **Background upload** | **Drive options → Transfers**. Keep working after closing a file while Drivio uploads the staged changes. Check **Activity → Pending uploads** for confirmation that they reached the storage. |
| **Pending uploads and conflicts** | **Activity → Pending uploads**. Retry a failed transfer, save the local changes to another location, or resolve a conflict by uploading your version or keeping both files. |
| **Transfer limits** | **Drive options → Transfers**. Set separate download and upload limits for mounted file transfers on a drive. |
| **Speed test** | Choose a writable folder on the mounted drive, then set the file count and size. Watch upload and download speeds on separate live graphs. Cancel at any time to keep the measurements so far and remove the test files. |
| **Read and write cache** | **Settings → Cache**. Choose the cache folder and separate retention times. The Windows client also lets you set a size limit per drive, inspect cached files, and clear the cache. Resolve pending uploads before moving the profile. |
| **Cache encryption** | **Settings → Cache** in the Windows client. On a cache disk that supports Windows file encryption (EFS), this encrypts newly cached files. |
| **Previews and refresh** | **Drive options → Files**. Control file previews, preservation of supported metadata, and background refresh of remote listings. |

Speed testing is available on writable SFTP and WebDAV drives that support permanent deletion. Confirm that the server's recycle bin is disabled at the test location. Drivio permanently removes its own temporary files and checks they are gone. The results show before and after space figures when the server supplies them. Snapshots, retention, or other activity on the server can affect these figures.

Drivio shows **Capacity check pending** while the query is unresolved and **Remote capacity unavailable** when the provider has no space figures. While the query is pending, the file manager uses the cache disk's measured capacity or a temporary 1 TiB figure if the disk cannot be measured. If the provider replies without a usable total, the file manager uses the compatibility value from 0.1.5, shown as about 7.99 EB in Windows Explorer. A drive's capacity override takes precedence.

### File operations

Select a connected drive and open **Files, versions and trash** from its details panel or row menu. Available actions depend on the storage provider and the drive's access settings.

| Feature | What you can do |
| --- | --- |
| **Version history** | Select a file to see the versions available from the provider. Download or restore an earlier version where supported. |
| **Trash** | Browse items in the provider's trash and restore them where supported. Some providers also offer permanent deletion or restoration to another folder. |
| **Share links** | Create, copy, or open a share link for the selected item. Link settings and revocation appear when the provider offers them. |
| **Lock and check out** | For compatible providers, apply or release a lock manually or use the provider's check-out and check-in commands. |
| **Quick copy, move, and delete** | Enable this under **Settings → Quick copy, move and delete**. Choose **Ask each time** for name conflicts. Within one WebDAV drive, right-drag to the destination and choose **Quick copy** or **Quick move**. New items transfer on the server. Explorer lets you compare matching names together and handles existing folder merges. Ordinary Ctrl+V uses Windows’ copy engine. For an existing drive, disconnect it and open **Edit → Options → Quick operations**. |

### Activity and access controls

| Feature | How it works |
| --- | --- |
| **Live transfers and notices** | **Activity** shows progress and speed for each running transfer and lets you cancel individual transfers. **Notices** shows recent connection and transfer warnings. |
| **Monitor programs** | Turn on monitoring under **Drive options → Programs**. In **Activity → Programs**, filter file operations by drive or program, see which files are open, and export the activity log. |
| **Restrict programs** | Where supported, configure **Drive options → Programs** to allow or deny drive access by executable name or path. Deny rules take priority. |

### Backup and app settings

| Feature | Where to find it and what it does |
| --- | --- |
| **Configuration export and import** | **Tools** exports drives and selected settings to a backup file. Set a password when including sign-in data. Review the contents and choose how to apply them before importing. |
| **Application lock** | Set a PIN and an optional idle timer under **Settings → Application lock**. Use **Tools → Lock now** to lock the app on demand. You can also configure it to disconnect drives when locking. |
| **Sign-in browser** | **Settings → Browser** lets you choose a browser and request a private window in supported browsers. |
| **Language and appearance** | **Settings → Language and appearance** offers a language file, interface font, and color scheme. |
| **Diagnostics** | **Settings → Diagnostics** controls log detail and masking of sensitive log fields. **Tools → Open log folder** takes you to the logs. |
| **Machine policy** | An administrator can use a local policy file to control which storage types and server addresses are allowed, enforce read-only access for specific storage types, or restrict configuration import and export. |
| **Remote display** | Press `Ctrl+Shift+R` in the Windows app if a remote viewer shows a blank window. Drivio saves the software-rendering preference in that profile. |

## Command line

Open a new terminal and run `drivio --help`. Windows Setup offers **Add the drivio command to PATH** and remembers your choice on upgrade. With PATH disabled, run `drivio.exe` in the installation folder. Add `--start-engine` on Windows if the app is closed. On macOS, the PKG offers the PATH option under **Customize**. Open a new login shell after installation. Linux installs `/usr/bin/drivio` for the CLI and `drivio-desktop` for the graphical app. In the portable folder, run `.\drivio.cmd` on Windows or `./drivio` on Linux and macOS.

```sh
drivio providers sftp
drivio add sftp sftp://nas.example.com --label Archive --mount-path /mnt/archive \
  --field username=reader --field path=EXAMPLE --field sftpPathFromHome=true --ask-secret password --mount-now=false
drivio mount Archive --interactive
drivio list --mounted --long
drivio unmount Archive
```

Create an empty mount folder first. Windows also accepts a drive letter such as `R:`. Use `--secret-stdin password` to read a password from redirected input when adding or editing a drive. `--interactive` allows the terminal to ask for credentials or an SSH fingerprint. For browser-based storage, configure the provider's application registration first, then run `authorize DRIVE`.

| Command | Purpose |
| --- | --- |
| `providers [STORAGE]` | List storage keys or show a provider's fields and secret input names. |
| `add`, `edit`, `show`, `remove` | Create a drive, edit a disconnected drive, inspect its properties, or remove its definition. Use `--mount-now=false` to store it for later. |
| `mount`, `unmount` | Connect or disconnect by label or ID. Supply several labels or `--all` for a batch. |
| `list`, `status` | Filter and sort drives, see the engine and driver status, or use `--json` in scripts. |
| `set` | View or change cache settings, the proxy, list order, and file-manager preference. Unix also supports octal file and directory modes for new mounts. |

## Build from source

| Platform | Desktop and mount driver | Build outputs |
| --- | --- | --- |
| Windows | WPF and WinFsp | Portable ZIP, MSI, setup EXE |
| Linux | Avalonia and FUSE 3 | Portable tar.gz, Debian package |
| macOS | Avalonia and macFUSE | App bundle, portable ZIP, installer PKG |

### Windows

Use Windows with the .NET 10 SDK and Go 1.27.4 or later.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\packaging\windows\New-Portable.ps1 -Architecture x64 -OutputPath artifacts\release
powershell -NoProfile -ExecutionPolicy Bypass -File .\engine\installer\build.ps1 -Architecture x64
```

The installer also needs Visual Studio C++ tools and the Windows SDK. [Installer options](engine/installer/README.md)

### Linux and macOS

Build on the target OS with the .NET 10 SDK, Go 1.27.4 or later, and a C toolchain. Install the FUSE 3 headers and `pkg-config` on Linux or the macFUSE SDK on macOS. Use `--portable-only` to skip the installer.

```sh
sh packaging/unix/build.sh 0.1.25 artifacts/release
```

The **Build release packages** GitHub Actions workflow builds and checks each installer on its target OS. macOS builds with `DRIVIO_BUNDLE_MACFUSE=1` install macFUSE alongside Drivio in the PKG and include the signed vendor installer in the portable ZIP. Use this option for a noncommercial distribution or with written permission from the vendor. [macFUSE license](https://github.com/macfuse/macfuse/blob/master/LICENSE.txt)

To sign official macOS builds, set the repository secrets `MACOS_APPLICATION_P12`, `MACOS_INSTALLER_P12` (base64-encoded Developer ID certificates with private keys), `MACOS_P12_PASSWORD`, `APPLE_API_KEY_ID`, `APPLE_API_ISSUER_ID`, and `APPLE_API_KEY_P8` (App Store Connect team key in PEM format). Set the repository variable `DRIVIO_REQUIRE_MACOS_SIGNING=1` to stop releases if signing credentials are missing.

## License

[GPL-3.0-only](LICENSE) · [Third-party notices](engine/THIRD-PARTY-NOTICES.md) · [WireGuard component licenses](network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt) · [Tailscale component licenses](network/Drivio.Tailscale/THIRD-PARTY-LICENSES.txt)

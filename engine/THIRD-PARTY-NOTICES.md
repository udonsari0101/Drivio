# Third-party notices for Drivio

Drivio is built with, and distributed with, the third-party components listed in this file. For each
component it gives the version, the licence as an SPDX identifier, the copyright lines the component itself
states (its package metadata and licence file), and the project page. The full texts of the licences follow
at the end, each distinct licence once.

This file is generated from the package graph of the build: the NuGet restore output (`project.assets.json`)
of the shipped projects in the Release configuration, checked against the files the build actually copies
into their output folders. It describes the build of 2026-11-26 (.NET SDK 10.0.300, package versions from
`Directory.Packages.props`). Not listed, because they are not distributed: the test projects, the test kit
`Drivio.Testing`, analyzers and source generators that run only at build time, and SDK tooling.

The two installers built in `installer/` (`installer/README.md`) carry components of their own: the unmodified
WinFsp installer in the setup program, and parts of the WiX Toolset they are made with. They are listed under
[In the installers](#in-the-installers).

## Refreshing this file

1. Build the shipped projects in the Release configuration (the build restores them):

   ```powershell
   dotnet build src/Drivio.App -c Release
   dotnet build src/Drivio.Host -c Release
   dotnet build src/Drivio.Service -c Release
   dotnet publish src/Drivio.ShellExtension -c Release -r win-x64
   ```

   The shell extension's project sets `PublishAot` itself. Do not pass `-p:PublishAot=true` on the command line:
   as a global property it also reaches the libraries the extension references, which then restore the SDK's
   own native compiler package (10.0.8, with a published advisory) and report trimming warnings.

   Use Release. A Debug build of `Drivio.App` also references the test kit (for the development-only fake
   engine) and then carries `xunit.*` and `Microsoft.Extensions.TimeProvider.Testing`, which are never
   distributed.

2. List the packages of each executable from its restore output, `artifacts/obj/<project>/project.assets.json`:
   every entry under `targets` of type `package` with `runtime`, `runtimeTargets` or `native` files other than
   the `_._` placeholder.

   ```powershell
   $assets = Get-Content artifacts/obj/Drivio.Service/project.assets.json -Raw | ConvertFrom-Json
   $assets.targets.PSObject.Properties | ForEach-Object { $_.Value.PSObject.Properties } |
     Where-Object { $_.Value.type -eq 'package' } |
     Where-Object { @($_.Value.runtime, $_.Value.runtimeTargets, $_.Value.native) | Where-Object { $_ } |
                    ForEach-Object { $_.PSObject.Properties.Name } | Where-Object { $_ -notlike '*_._' } } |
     ForEach-Object { $_.Name } | Sort-Object -Unique
   ```

3. Compare the list with the output folder, `artifacts/bin/<project>/release/`. A package whose assembly is
   also part of the .NET shared framework can be resolved without being copied; only what is copied is listed.

4. Read the licence data of each package from `%USERPROFILE%\.nuget\packages\<id>\<version>\`: the `.nuspec`
   (`license`, `copyright`, `projectUrl`, `repository`) and the licence and notice files in the package folder.

5. Update the tables and the licence texts below, and the About list of the application
   (`OpenSourceComponents.All` in `src/Drivio.App/Settings/OtherSections.cs`).

6. For the installers: when the WiX Toolset version, its extensions or a prerequisite pin
   (`installer/prerequisites.psd1`) change, update [In the installers](#in-the-installers). `wix burn extract`
   lists what the setup program contains (see `installer/README.md`).

## Summary

Shipped executables: **App** = `Drivio.App` (user interface), **Host** = `Drivio.Host` (background process
without a window), **Service** = `Drivio.Service` (optional Windows service), **ShellExt** =
`Drivio.ShellExtension` (File Explorer extension, one native DLL). The libraries of the solution reach the
user inside these four. `Drivio.App` references the engine for in-process development runs and therefore
carries the engine's packages as well.

### Distributed with the product

The network helpers ship with separate notices. See the [WireGuard licenses](../network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt) and the [Tailscale licenses](../network/Drivio.Tailscale/THIRD-PARTY-LICENSES.txt).
On first use of Cloudflare Access, Drivio fetches the pinned official [cloudflared release](https://github.com/cloudflare/cloudflared/releases/tag/2026.11.2) and verifies its SHA-256 hash. See the [cloudflared license](https://github.com/cloudflare/cloudflared/blob/2026.11.2/LICENSE).

| Component | Version | Licence (SPDX) | Distributed in |
|---|---|---|---|
| .NET application host (the native launcher each `.exe` is made from) | 10.0.8 | MIT | App, Host, Service |
| .NET runtime, native AOT (compiled into the shell extension) | 10.0.15 | MIT | ShellExt |
| Microsoft.Extensions.* (29 packages, listed under [Microsoft.Extensions](#microsoftextensions)) | 10.0.15; two at 10.0.0 in Host | MIT | App, Host, Service, ShellExt (two, see there) |
| System.Diagnostics.EventLog | 10.0.15 | MIT | Service |
| System.IO.Hashing | 11.0.0 | MIT | App, Host, Service |
| System.Security.Cryptography.ProtectedData | 10.0.15 | MIT | Host, Service |
| System.ServiceProcess.ServiceController | 10.0.15 | MIT | Service |
| AWSSDK.Core | 4.1.1.1 | Apache-2.0 | App, Host, Service |
| AWSSDK.Extensions.Numerics | 4.1.0 | Apache-2.0 | App, Host, Service |
| AWSSDK.S3 | 4.1.2.1 | Apache-2.0 | App, Host, Service |
| BouncyCastle.Cryptography | 2.7.0 | MIT | App, Host, Service |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | App |
| ControlzEx | 4.4.0 | MIT | App |
| FluentFTP | 55.1.0 | MIT | App, Host, Service |
| MahApps.Metro | 2.4.11 | MIT | App |
| Microsoft.Xaml.Behaviors.Wpf | 1.1.161 | MIT | App |
| Serilog | 4.4.0 | Apache-2.0 | App, Host, Service |
| Serilog.Extensions.Hosting | 10.0.0 | Apache-2.0 | App, Host, Service |
| Serilog.Extensions.Logging | 10.0.0 | Apache-2.0 | App, Host, Service |
| Serilog.Sinks.File | 7.0.0 | Apache-2.0 | App, Host, Service |
| SSH.NET | 2026.0.1 | MIT | App, Host, Service |
| winfsp.net (WinFsp .NET binding, `winfsp-msil.dll`) | 2.2.26323 | GPL-3.0-only WITH AdditionRef-WinFsp-FLOSS-exception | App, Host, Service |

#### Storage marks

The source manifest is `assets/icons/logos/SOURCES.json`. Drivio converts the source artwork to flat silhouettes, recolours the marks and provides its own tile for the mounted-drive versions.

| Source | Marks | Licence or source |
|---|---|---|
| [selfh.st/icons](https://github.com/selfhst/icons), credited to selfh.st and its contributors | Box (`box-dark`), Garage, pCloud (`pcloud-dark`), Storj (`storj-dark`) | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) |
| [Pictogrammers Material Design Icons](https://github.com/Templarian/MaterialDesign) | FTP, local folder, S3-compatible storage, SFTP, WebDAV | Apache-2.0 |
| [theSVG](https://github.com/glincker/thesvg), Copyright (c) 2025 thesvg.org | Tencent Cloud COS | [MIT](https://github.com/glincker/thesvg/blob/main/LICENSE) |
| [Simple Icons](https://github.com/simple-icons/simple-icons) and the [SVG Logos Iconify collection](https://github.com/gilbarbara/logos) | 28 and 1 marks respectively | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) |
| [File Icons](https://github.com/file-icons/icons), Copyright (c) 2016-2021, John Gardner | SAS Life Science Analytics Framework (`sas-lsaf`) | [ISC](#isc) |
| Service websites | 12 site icons and 2 official logo files | Original URLs in the source manifest |
| Apple App Store | 5 official app icons | Product and seller URLs in the source manifest |

The App Store icons and service-site logos are trademarks of their respective owners. Drivio uses these marks to identify connection targets.

### Required on the machine

| Component | Version | Licence | Needed by | Distributed? |
|---|---|---|---|---|
| .NET Runtime (`Microsoft.NETCore.App`) | 10.0.0 or later | Microsoft's terms for its Windows distribution (mostly MIT) | App, Host, Service | No. Where the .NET Desktop Runtime 10 is missing, the setup program downloads Microsoft's installer of it (which contains the .NET Runtime) from Microsoft's download location and runs it. |
| .NET Desktop Runtime (`Microsoft.WindowsDesktop.App`) | 10.0.0 or later; the setup program fetches 10.0.15 | Microsoft's terms for its Windows distribution: mostly MIT, some files under the .NET Library License and the Windows SDK licence | App | No, as above: downloaded from Microsoft at install time. Only an offline setup program built with `installer/build.ps1 -EmbedDotNetRuntime` carries it. |
| WinFsp (driver, native library `winfsp-x64.dll`) | 2.2 or later; the binding is built for 2.2.26323 | GPL-3.0-only WITH AdditionRef-WinFsp-FLOSS-exception | Host, Service, and App when it hosts the engine | Yes, in the setup program: the unmodified WinFsp 2.2.26323 installer, installed when WinFsp 2.2 or later is missing (see [In the installers](#in-the-installers)). Not in the MSI. |

The executables are framework-dependent (no `SelfContained`, no `PublishSingleFile`): the .NET runtime is not
distributed with them, only the application host each `.exe` is made from. The exception is the shell
extension, which is compiled ahead of time and contains the native-AOT runtime itself, so that File Explorer
never loads the .NET runtime. Drivio finds the WinFsp driver through its installation key. The MSI does not
install WinFsp; the setup program installs WinFsp's own, unmodified installer when WinFsp 2.2 or later is missing.

### In the installers

The MSI (`Drivio-<version>-x64.msi`) contains the files of the four executables listed above and these parts
of the WiX Toolset; the setup program (`Drivio-Setup-<version>-x64.exe`) contains the MSI, the WinFsp installer
and further parts of the WiX Toolset. None of them is installed with Drivio except WinFsp, which is a separate
program with its own entry in Settings > Apps.

| Component | Version | Licence (SPDX) | In |
|---|---|---|---|
| WinFsp installer (`winfsp-2.2.26323.msi`, unmodified, as released by the WinFsp project) | 2.2.26323 | GPL-3.0-only WITH AdditionRef-WinFsp-FLOSS-exception | setup program |
| WiX Toolset: dialogs, bitmaps and custom-action library (`WixUiCa`) of the UI extension | 5.0.2 | MS-RL | MSI |
| WiX Toolset: custom-action library of the util extension (`Wix4UtilCA`, which sets the service's failure actions) | 5.0.2 | MS-RL | MSI |
| WiX Toolset: the Burn setup engine (the setup program's executable), the standard bootstrapper application (`wixstdba.exe`, with its theme, texts and logo) | 5.0.2 | MS-RL | setup program |
| WiX Toolset: .NET search extension (`netfxbe.dll`, `netcoresearch.exe` for x86, x64 and ARM64) | 5.0.2 | MS-RL | setup program |
| hostfxr.dll of .NET (x86, x64 and ARM64), inside the .NET search extension | 6.0.4 (file version 6.0.422.16404) | MIT | setup program |

The .NET Desktop Runtime is not among them: the setup program holds only its download location, size and SHA-512,
and downloads it from Microsoft where it is missing.

### Resolved by the build, but not distributed

- **System.IO.FileSystem.AccessControl 5.0.0** (MIT, dependency of winfsp.net): its assembly is older than the
  one in the .NET shared framework; the build keeps the framework's and copies nothing from the package.
- **Microsoft.Win32.Registry 5.0.0** (dependency of winfsp.net), and in `Drivio.App`
  **System.Security.Cryptography.ProtectedData** and **System.Diagnostics.EventLog**: provided by the shared
  framework (the Windows Desktop runtime for the App); the restore leaves the packages out.
- **Microsoft.DotNet.ILCompiler** and **runtime.win-x64.Microsoft.DotNet.ILCompiler 10.0.15**,
  **Microsoft.NET.ILLink.Tasks 10.0.8**: the compiler and trimmer of the native-AOT publish. What they compile
  into the shell extension is the ".NET runtime, native AOT" row above.

## Components

### .NET

- **.NET application host 10.0.8**: `Drivio.App.exe`, `Drivio.Host.exe` and `Drivio.Service.exe` are the
  .NET application host (`apphost.exe` from the SDK's `Microsoft.NETCore.App.Host.win-x64` pack) with the
  application's name written into it.
- **.NET runtime, native AOT 10.0.15**: `Drivio.ShellExtension.dll` is published with native AOT
  (`PublishAot`, `NativeLib=Shared`, `win-x64`). The native-AOT runtime and the parts of the .NET class
  libraries the extension uses are compiled into it (`Microsoft.NETCore.App.Runtime.NativeAOT.win-x64` and
  `runtime.win-x64.Microsoft.DotNet.ILCompiler`, both 10.0.15).
- Licence: MIT
- Copyright: "Copyright (c) .NET Foundation and Contributors" (`LICENSE.TXT` of the runtime pack);
  "© Microsoft Corporation. All rights reserved." (package metadata)
- Project: https://dot.net/ (source: https://github.com/dotnet/runtime)
- Notices: `THIRD-PARTY-NOTICES.TXT`, see [Notices incorporated by reference](#notices-incorporated-by-reference).

### Microsoft.Extensions

| Package | Version | Distributed in |
|---|---|---|
| Microsoft.Extensions.Configuration | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Configuration.Abstractions | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Configuration.Binder | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Configuration.CommandLine | 10.0.15 | App, Service |
| Microsoft.Extensions.Configuration.EnvironmentVariables | 10.0.15 | App, Service |
| Microsoft.Extensions.Configuration.FileExtensions | 10.0.15 | App, Service |
| Microsoft.Extensions.Configuration.Json | 10.0.15 | App, Service |
| Microsoft.Extensions.Configuration.UserSecrets | 10.0.15 | App, Service |
| Microsoft.Extensions.DependencyInjection | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.15 | App, Host, Service, ShellExt (1) |
| Microsoft.Extensions.Diagnostics | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Diagnostics.Abstractions | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.FileProviders.Abstractions | 10.0.15 (App, Service); 10.0.0 (Host) (2) | App, Host, Service |
| Microsoft.Extensions.FileProviders.Physical | 10.0.15 | App, Service |
| Microsoft.Extensions.FileSystemGlobbing | 10.0.15 | App, Service |
| Microsoft.Extensions.Hosting | 10.0.15 | App, Service |
| Microsoft.Extensions.Hosting.Abstractions | 10.0.15 (App, Service); 10.0.0 (Host) (2) | App, Host, Service |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.15 | Service |
| Microsoft.Extensions.Http | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Logging | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Logging.Abstractions | 10.0.15 | App, Host, Service, ShellExt (1) |
| Microsoft.Extensions.Logging.Configuration | 10.0.15 | App, Service |
| Microsoft.Extensions.Logging.Console | 10.0.15 | App, Service |
| Microsoft.Extensions.Logging.Debug | 10.0.15 | App, Service |
| Microsoft.Extensions.Logging.EventLog | 10.0.15 | App, Service |
| Microsoft.Extensions.Logging.EventSource | 10.0.15 | App, Service |
| Microsoft.Extensions.Options | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Options.ConfigurationExtensions | 10.0.15 | App, Host, Service |
| Microsoft.Extensions.Primitives | 10.0.15 | App, Host, Service |

(1) Referenced by the shell extension through `Drivio.Core`; whatever of it the native-AOT compiler keeps is
part of the native DLL, the rest is removed.
(2) `Drivio.Host` takes these two only through Serilog.Extensions.Hosting, which asks for 10.0.0; the other
executables reference Microsoft.Extensions.Hosting 10.0.15 and get 10.0.15.

- Licence: MIT
- Copyright: "© Microsoft Corporation. All rights reserved." (package metadata); "Copyright (c) .NET
  Foundation and Contributors" (licence of the source repository)
- Project: https://dot.net/ (source: https://github.com/dotnet/runtime)
- Notices: each package contains `THIRD-PARTY-NOTICES.TXT`, see
  [Notices incorporated by reference](#notices-incorporated-by-reference).

### .NET libraries distributed as packages (System.*)

| Package | Version | Distributed in |
|---|---|---|
| System.Diagnostics.EventLog | 10.0.15 | Service |
| System.IO.Hashing | 11.0.0 | App, Host, Service (dependency of AWSSDK.Core) |
| System.Security.Cryptography.ProtectedData | 10.0.15 | Host, Service |
| System.ServiceProcess.ServiceController | 10.0.15 | Service |

- Licence: MIT
- Copyright: "© Microsoft Corporation. All rights reserved." (package metadata); "Copyright (c) .NET
  Foundation and Contributors" (licence of the source repository)
- Project: https://dot.net/ (source: https://github.com/dotnet/runtime)
- Notices: each package contains `THIRD-PARTY-NOTICES.TXT`, see
  [Notices incorporated by reference](#notices-incorporated-by-reference).

### AWS SDK for .NET

- Packages: AWSSDK.S3 4.1.2.1, AWSSDK.Core 4.1.1.1, AWSSDK.Extensions.Numerics 4.1.0
- Licence: Apache-2.0
- Copyright: "Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved." (assembly copyright; the
  package metadata states none)
- Project: https://github.com/aws/aws-sdk-net/
- The packages contain no NOTICE file.

### Serilog

| Package | Version | Copyright | Project |
|---|---|---|---|
| Serilog | 4.4.0 | Copyright © Serilog Contributors | https://serilog.net/ (source: https://github.com/serilog/serilog) |
| Serilog.Extensions.Hosting | 10.0.0 | none stated; authors: Microsoft, Serilog Contributors | https://github.com/serilog/serilog-extensions-hosting |
| Serilog.Extensions.Logging | 10.0.0 | none stated; authors: Microsoft, Serilog Contributors | https://github.com/serilog/serilog-extensions-logging |
| Serilog.Sinks.File | 7.0.0 | none stated; authors: Serilog Contributors | https://github.com/serilog/serilog-sinks-file |

- Licence: Apache-2.0
- The packages contain no NOTICE file.

### BouncyCastle.Cryptography

- Version: 2.7.0
- Licence: MIT
- Copyright: "Copyright (c) 2000-2026 The Legion of the Bouncy Castle Inc. (https://www.bouncycastle.org)"
  (`LICENSE.md`); "Copyright © Legion of the Bouncy Castle Inc. 2000-2026" (package metadata)
- Project: https://www.bouncycastle.org/stable/nuget/csharp/website (source: https://github.com/bcgit/bc-csharp)

### CommunityToolkit.Mvvm

- Version: 8.4.2
- Licence: MIT
- Copyright: "Copyright © .NET Foundation and Contributors" (`License.md`); "(c) .NET Foundation and
  Contributors. All rights reserved." (package metadata)
- Project: https://github.com/CommunityToolkit/dotnet
- The package's `ThirdPartyNotices.txt` names code the .NET Community Toolkit project incorporates, all under
  the MIT licence: PedroLamas/DeferredEvents ("Copyright (C) 2017 Pedro Lamas, http://www.pedrolamas.com"),
  MichaeIDietrich/UwpNotificationNetCoreTest ("Copyright (c) 2020 Michael Dietrich"), lbugnion/mvvmlight
  ("Copyright (c) 2009 - 2018 Laurent Bugnion"), MSTest Framework PrivateObject/PrivateType ("Copyright (c)
  Microsoft Corporation. All rights reserved."), Sergio0694/ComputeSharp ("Copyright (c) 2021 Sergio Pedri").

### ControlzEx

- Version: 4.4.0 (dependency of MahApps.Metro)
- Licence: MIT
- Copyright: "Copyright © 2015 - 2020 Jan Karger, Bastian Schmidt, James Willock"
- Project: https://github.com/ControlzEx/ControlzEx

### FluentFTP

- Version: 55.1.0
- Licence: MIT
- Copyright: "Copyright (c) 2015 Robin Rodricks and FluentFTP Contributors" (`LICENSE.TXT` and package metadata)
- Project: https://github.com/robinrodricks/FluentFTP

### MahApps.Metro

- Version: 2.4.11
- Licence: MIT
- Copyright: "Copyright © 2025 .NET Foundation and Contributors. All rights reserved."
- Project: https://github.com/MahApps/MahApps.Metro

### Microsoft.Xaml.Behaviors.Wpf

- Version: 1.1.161
- Licence: MIT
- Copyright: "© Microsoft Corporation. All rights reserved."
- Project: https://github.com/Microsoft/XamlBehaviorsWpf

### SSH.NET

- Version: 2026.0.1 (assembly `Renci.SshNet.dll`)
- Licence: MIT
- Copyright: "Copyright © Renci 2010-2026"
- Project: https://github.com/sshnet/SSH.NET (the package metadata names the repository only)

### WinFsp

- **winfsp.net 2.2.26323**: the .NET binding of the WinFsp driver (`winfsp-msil.dll`), distributed.
- **WinFsp driver, native library and installer**: required. Drivio accepts WinFsp 2.2 or later; the binding
  is built for the WinFsp release 2.2.26323. The setup program distributes the unmodified installer of WinFsp
  2.2.26323 (`winfsp-2.2.26323.msi`, the official 2.2 release, https://github.com/winfsp/winfsp/releases/tag/v2.2),
  which brings the driver and the native library, and installs it when WinFsp 2.2 or later is missing; the MSI does
  not contain it. Permission 2 of the WinFsp FLOSS exception allows distributing unmodified binary releases of the
  WinFsp installer; the setup program's licence page carries the notice and the link the exception asks for.
- Licence: GPLv3 with the WinFsp FLOSS exception, written
  `GPL-3.0-only WITH AdditionRef-WinFsp-FLOSS-exception`. The exception has no identifier on the SPDX
  exception list; `AdditionRef-` is the SPDX form for an exception that is not on the list (tools that only
  know SPDX 2 can use `LicenseRef-WinFsp-GPL-3.0-FLOSS-exception`). The package metadata of winfsp.net states
  no licence; the licence is the one of the WinFsp project, its `License.txt`.
- Copyright: "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos" (the notice the
  exception asks for); "2015-2026 Bill Zissimopoulos" (package metadata and assembly)
- Project: https://github.com/winfsp/winfsp (website: https://winfsp.dev). The source code of the driver,
  its native library and the .NET binding, for every release, is published in that repository.

### WiX Toolset

- **WiX Toolset 5.0.2** (`WixToolset.Sdk` and the extensions `WixToolset.UI.wixext`, `WixToolset.Util.wixext`,
  `WixToolset.Bal.wixext`, `WixToolset.Netfx.wixext`, all 5.0.2 from nuget.org): builds the MSI and the setup
  program, and puts the parts listed under [In the installers](#in-the-installers) into them.
- Licence: MS-RL (Microsoft Reciprocal License). It asks that the source code of the files that contain its code
  and a copy of the licence go with them: both setup programs show the licence on their licence page, with the
  source location.
- Copyright: "Copyright (c) .NET Foundation and contributors." (`LICENSE.TXT` of the WiX repository)
- Project: https://wixtoolset.org (source of this version: https://github.com/wixtoolset/wix/tree/v5.0.2)
- **hostfxr.dll** of .NET 6.0.4, which the .NET search extension carries and the setup program runs to find the
  installed .NET runtimes: MIT, "Copyright (c) .NET Foundation and Contributors"; source:
  https://github.com/dotnet/runtime

## Licence texts

### ISC

File Icons (SAS icon). [Original licence](https://github.com/file-icons/icons/blob/master/LICENSE.md).

```
Copyright (c) 2016-2021, John Gardner

Permission to use, copy, modify, and/or distribute this software for any
purpose with or without fee is hereby granted, provided that the above
copyright notice and this permission notice appear in all copies.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
```

### MIT

Applies to the components below, each with its own copyright line(s); the licence text is the same for all.

- .NET application host and native-AOT runtime, Microsoft.Extensions.*, System.Diagnostics.EventLog,
  System.IO.Hashing, System.Security.Cryptography.ProtectedData, System.ServiceProcess.ServiceController, and
  hostfxr.dll in the setup program: Copyright (c) .NET Foundation and Contributors; © Microsoft Corporation. All
  rights reserved.
- BouncyCastle.Cryptography: Copyright (c) 2000-2026 The Legion of the Bouncy Castle Inc.
  (https://www.bouncycastle.org)
- CommunityToolkit.Mvvm: Copyright © .NET Foundation and Contributors; incorporated code: Copyright (C) 2017
  Pedro Lamas; Copyright (c) 2020 Michael Dietrich; Copyright (c) 2009 - 2018 Laurent Bugnion; Copyright (c)
  Microsoft Corporation (MSTest Framework); Copyright (c) 2021 Sergio Pedri
- ControlzEx: Copyright © 2015 - 2020 Jan Karger, Bastian Schmidt, James Willock
- FluentFTP: Copyright (c) 2015 Robin Rodricks and FluentFTP Contributors
- MahApps.Metro: Copyright © 2025 .NET Foundation and Contributors. All rights reserved.
- Microsoft.Xaml.Behaviors.Wpf: © Microsoft Corporation. All rights reserved.
- SSH.NET: Copyright © Renci 2010-2026

```text
MIT License

Copyright (c) <the copyright holders named above>

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Apache-2.0

Applies to the components below. None of their packages contains a NOTICE file, so there is no NOTICE text to
reproduce under section 4 (d) of the licence.

- AWSSDK.Core, AWSSDK.S3, AWSSDK.Extensions.Numerics: Copyright Amazon.com, Inc. or its affiliates. All Rights
  Reserved.
- Serilog: Copyright © Serilog Contributors
- Serilog.Extensions.Hosting, Serilog.Extensions.Logging: Microsoft, Serilog Contributors (no copyright line
  stated)
- Serilog.Sinks.File: Serilog Contributors (no copyright line stated)
- Material Design Icons (icon data in MahApps.Metro.IconPacks.Material): Pictogrammers

```text
                                 Apache License
                           Version 2.0, January 2004
                        https://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

      "License" shall mean the terms and conditions for use, reproduction,
      and distribution as defined by Sections 1 through 9 of this document.

      "Licensor" shall mean the copyright owner or entity authorized by
      the copyright owner that is granting the License.

      "Legal Entity" shall mean the union of the acting entity and all
      other entities that control, are controlled by, or are under common
      control with that entity. For the purposes of this definition,
      "control" means (i) the power, direct or indirect, to cause the
      direction or management of such entity, whether by contract or
      otherwise, or (ii) ownership of fifty percent (50%) or more of the
      outstanding shares, or (iii) beneficial ownership of such entity.

      "You" (or "Your") shall mean an individual or Legal Entity
      exercising permissions granted by this License.

      "Source" form shall mean the preferred form for making modifications,
      including but not limited to software source code, documentation
      source, and configuration files.

      "Object" form shall mean any form resulting from mechanical
      transformation or translation of a Source form, including but
      not limited to compiled object code, generated documentation,
      and conversions to other media types.

      "Work" shall mean the work of authorship, whether in Source or
      Object form, made available under the License, as indicated by a
      copyright notice that is included in or attached to the work
      (an example is provided in the Appendix below).

      "Derivative Works" shall mean any work, whether in Source or Object
      form, that is based on (or derived from) the Work and for which the
      editorial revisions, annotations, elaborations, or other modifications
      represent, as a whole, an original work of authorship. For the purposes
      of this License, Derivative Works shall not include works that remain
      separable from, or merely link (or bind by name) to the interfaces of,
      the Work and Derivative Works thereof.

      "Contribution" shall mean any work of authorship, including
      the original version of the Work and any modifications or additions
      to that Work or Derivative Works thereof, that is intentionally
      submitted to Licensor for inclusion in the Work by the copyright owner
      or by an individual or Legal Entity authorized to submit on behalf of
      the copyright owner. For the purposes of this definition, "submitted"
      means any form of electronic, verbal, or written communication sent
      to the Licensor or its representatives, including but not limited to
      communication on electronic mailing lists, source code control systems,
      and issue tracking systems that are managed by, or on behalf of, the
      Licensor for the purpose of discussing and improving the Work, but
      excluding communication that is conspicuously marked or otherwise
      designated in writing by the copyright owner as "Not a Contribution."

      "Contributor" shall mean Licensor and any individual or Legal Entity
      on behalf of whom a Contribution has been received by Licensor and
      subsequently incorporated within the Work.

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      (except as stated in this section) patent license to make, have made,
      use, offer to sell, sell, import, and otherwise transfer the Work,
      where such license applies only to those patent claims licensable
      by such Contributor that are necessarily infringed by their
      Contribution(s) alone or by combination of their Contribution(s)
      with the Work to which such Contribution(s) was submitted. If You
      institute patent litigation against any entity (including a
      cross-claim or counterclaim in a lawsuit) alleging that the Work
      or a Contribution incorporated within the Work constitutes direct
      or contributory patent infringement, then any patent licenses
      granted to You under this License for that Work shall terminate
      as of the date such litigation is filed.

   4. Redistribution. You may reproduce and distribute copies of the
      Work or Derivative Works thereof in any medium, with or without
      modifications, and in Source or Object form, provided that You
      meet the following conditions:

      (a) You must give any other recipients of the Work or
          Derivative Works a copy of this License; and

      (b) You must cause any modified files to carry prominent notices
          stating that You changed the files; and

      (c) You must retain, in the Source form of any Derivative Works
          that You distribute, all copyright, patent, trademark, and
          attribution notices from the Source form of the Work,
          excluding those notices that do not pertain to any part of
          the Derivative Works; and

      (d) If the Work includes a "NOTICE" text file as part of its
          distribution, then any Derivative Works that You distribute must
          include a readable copy of the attribution notices contained
          within such NOTICE file, excluding those notices that do not
          pertain to any part of the Derivative Works, in at least one
          of the following places: within a NOTICE text file distributed
          as part of the Derivative Works; within the Source form or
          documentation, if provided along with the Derivative Works; or,
          within a display generated by the Derivative Works, if and
          wherever such third-party notices normally appear. The contents
          of the NOTICE file are for informational purposes only and
          do not modify the License. You may add Your own attribution
          notices within Derivative Works that You distribute, alongside
          or as an addendum to the NOTICE text from the Work, provided
          that such additional attribution notices cannot be construed
          as modifying the License.

      You may add Your own copyright statement to Your modifications and
      may provide additional or different license terms and conditions
      for use, reproduction, or distribution of Your modifications, or
      for any such Derivative Works as a whole, provided Your use,
      reproduction, and distribution of the Work otherwise complies with
      the conditions stated in this License.

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
      whether in tort (including negligence), contract, or otherwise,
      unless required by applicable law (such as deliberate and grossly
      negligent acts) or agreed to in writing, shall any Contributor be
      liable to You for damages, including any direct, indirect, special,
      incidental, or consequential damages of any character arising as a
      result of this License or out of the use or inability to use the
      Work (including but not limited to damages for loss of goodwill,
      work stoppage, computer failure or malfunction, or any and all
      other commercial damages or losses), even if such Contributor
      has been advised of the possibility of such damages.

   9. Accepting Warranty or Additional Liability. While redistributing
      the Work or Derivative Works thereof, You may choose to offer,
      and charge a fee for, acceptance of support, warranty, indemnity,
      or other liability obligations and/or rights consistent with this
      License. However, in accepting such obligations, You may act only
      on Your own behalf and on Your sole responsibility, not on behalf
      of any other Contributor, and only if You agree to indemnify,
      defend, and hold each Contributor harmless for any liability
      incurred by, or claims asserted against, such Contributor by reason
      of your accepting any such warranty or additional liability.

   END OF TERMS AND CONDITIONS

   APPENDIX: How to apply the Apache License to your work.

      To apply the Apache License to your work, attach the following
      boilerplate notice, with the fields enclosed by brackets "{}"
      replaced with your own identifying information. (Don't include
      the brackets!)  The text should be enclosed in the appropriate
      comment syntax for the file format. We also recommend that a
      file or class name and description of purpose be included on the
      same "printed page" as the copyright notice for easier
      identification within third-party archives.

   Copyright {yyyy} {name of copyright owner}

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       https://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
```

### BSD-3-Clause

Microsoft.Web.WebView2 1.0.4370.26, `LICENSE.txt` of the package:

```text
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

`NOTICE.txt` of the same package (with the BSD-3-Clause notices of The ANTLR Project):

```text
NOTICES AND INFORMATION
Do Not Translate or Localize

This software incorporates material from third parties. Microsoft makes certain
open source code available at https://3rdpartysource.microsoft.com, or you may
send a check or money order for US $5.00, including the product name, the open
source component name, and version number, to:

Source Code Compliance Team
Microsoft Corporation
One Microsoft Way
Redmond, WA 98052
USA

Notwithstanding any other terms, you may reverse engineer this software to the
extent required to debug changes to any libraries licensed under the GNU Lesser
General Public License.

----------------------------------------------------------------

Antlr3.Runtime 3.5.2-rc1 - BSD 3-Clause

[The "BSD license"]
Copyright (c) 2011 The ANTLR Project
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

 1. Redistributions of source code must retain the above copyright
    notice, this list of conditions and the following disclaimer.
 2. Redistributions in binary form must reproduce the above copyright
    notice, this list of conditions and the following disclaimer in the
    documentation and/or other materials provided with the distribution.
 3. Neither the name of the copyright holder nor the names of its
    contributors may be used to endorse or promote products derived from
    this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE AUTHOR ``AS IS'' AND ANY EXPRESS OR
IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES
OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED.
IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY DIRECT, INDIRECT,
INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT
NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF
THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

---------------------------------------------------------

---------------------------------------------------------

StringTemplate4 4.0.9-rc1 - BSD 3-Clause

[The "BSD license"]
Copyright (c) 2011 The ANTLR Project
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

 1. Redistributions of source code must retain the above copyright
    notice, this list of conditions and the following disclaimer.
 2. Redistributions in binary form must reproduce the above copyright
    notice, this list of conditions and the following disclaimer in the
    documentation and/or other materials provided with the distribution.
 3. Neither the name of the copyright holder nor the names of its
    contributors may be used to endorse or promote products derived from
    this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE AUTHOR ``AS IS'' AND ANY EXPRESS OR
IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES
OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED.
IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY DIRECT, INDIRECT,
INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT
NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF
THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

---------------------------------------------------------
```

### MS-RL

The WiX Toolset 5.0.2, `LICENSE.TXT` of its repository:

```text
Copyright (c) .NET Foundation and contributors.
This software is released under the Microsoft Reciprocal License (MS-RL) (the "License"); you may not use the software except in compliance with the License.

The text of the Microsoft Reciprocal License (MS-RL) can be found online at:
 http://opensource.org/licenses/ms-rl


Microsoft Reciprocal License (MS-RL)

This license governs use of the accompanying software. If you use the software, you accept this license. If you do not accept the license, do not use the software.

1. Definitions
 The terms "reproduce," "reproduction," "derivative works," and "distribution" have the same meaning here as under U.S. copyright law.
 A "contribution" is the original software, or any additions or changes to the software.
 A "contributor" is any person that distributes its contribution under this license.
 "Licensed patents" are a contributor's patent claims that read directly on its contribution.

2. Grant of Rights
 (A) Copyright Grant- Subject to the terms of this license, including the license conditions and limitations in section 3, each contributor grants you a non-exclusive, worldwide, royalty-free copyright license to reproduce its contribution, prepare derivative works of its contribution, and distribute its contribution or any derivative works that you create.
 (B) Patent Grant- Subject to the terms of this license, including the license conditions and limitations in section 3, each contributor grants you a non-exclusive, worldwide, royalty-free license under its licensed patents to make, have made, use, sell, offer for sale, import, and/or otherwise dispose of its contribution in the software or derivative works of the contribution in the software.

3. Conditions and Limitations
 (A) Reciprocal Grants- For any file you distribute that contains code from the software (in source code or binary format), you must provide recipients the source code to that file along with a copy of this license, which license will govern that file. You may license other files that are entirely your own work and do not contain code from the software under any terms you choose.
 (B) No Trademark License- This license does not grant you rights to use any contributors' name, logo, or trademarks.
 (C) If you bring a patent claim against any contributor over patents that you claim are infringed by the software, your patent license from such contributor to the software ends automatically.
 (D) If you distribute any portion of the software, you must retain all copyright, patent, trademark, and attribution notices that are present in the software.
 (E) If you distribute any portion of the software in source code form, you may do so only under this license by including a complete copy of this license with your distribution. If you distribute any portion of the software in compiled or object code form, you may only do so under a license that complies with this license.
 (F) The software is licensed "as-is." You bear the risk of using it. The contributors give no express warranties, guarantees or conditions. You may have additional consumer rights under your local laws which this license cannot change. To the extent permitted under your local laws, the contributors exclude the implied warranties of merchantability, fitness for a particular purpose and non-infringement.
```

### GPL-3.0 with the WinFsp FLOSS exception

WinFsp, including the .NET binding winfsp.net, is licensed under the GNU General Public License version 3 with
a special exception for Free/Libre and Open Source Software. Without a commercial licence from the WinFsp
author, software that links the WinFsp DLL (here `winfsp-msil.dll`) without itself being covered by the GPLv3
relies on this exception, which grants its permissions only when all three of its conditions are met: the
software is distributed under a licence that satisfies the Free Software Definition or the Open Source
Definition, it shows the notice "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos" and a
link to the WinFsp repository in its user interface and user-facing documentation, and it is not linked or
distributed with proprietary software.

The exception, as stated at the start of the WinFsp `License.txt`:

```text
The WinFsp project is Copyright (C) Bill Zissimopoulos. It is licensed
under the terms of the GPLv3.

As a special exception to GPLv3, Bill Zissimopoulos grants additional
permissions to Free/Libre and Open Source Software ("FLOSS") without requiring
that such software is covered by the GPLv3.

    1. Permission to link with a platform specific version of the WinFsp DLL
    (one of: winfsp-a64.dll, winfsp-x64.dll, winfsp-x86.dll, winfsp-msil.dll).

    2. Permission to distribute unmodified binary releases of the WinFsp
    installer (as released by the WinFsp project).

    These permissions (and no other) are granted provided that the software:

    1. Is distributed under a license that satisfies the Free Software
    Definition Version 1.141 (https://www.gnu.org/philosophy/free-sw.en.html)
    or the Open Source Definition Version 1.9 (https://opensource.org/osd).

    2. Includes the copyright notice "WinFsp - Windows File System Proxy,
    Copyright (C) Bill Zissimopoulos" and a link to the WinFsp repository in
    its user-interface and any user-facing documentation.

    3. Is not linked or distributed with proprietary (non-FLOSS) software.
    [You cannot mix FLOSS and proprietary software while using WinFsp under
    this special exception.]
```

`License.txt` adds that commercial licensing options are available from the author. The full text of the GNU
General Public License version 3 follows the exception in the same file. It is published at:

- https://github.com/winfsp/winfsp/blob/master/License.txt (the WinFsp licence: exception and GPLv3)
- https://www.gnu.org/licenses/gpl-3.0.txt (the GPLv3)
- the WinFsp installation folder, `%ProgramFiles(x86)%\WinFsp\License.txt`, on every machine with WinFsp
  installed

The corresponding source of WinFsp 2.2.26323 - the driver, the native library, the .NET binding and the installer
the setup program carries - is published at https://github.com/winfsp/winfsp/tree/v2.2.

### Notices incorporated by reference

The .NET packages and runtime parts listed above each contain `THIRD-PARTY-NOTICES.TXT`: the notices of
third-party code used in the .NET runtime repository (among them zlib-ng, Brotli, the Unicode data, xxHash and
code derived from LLVM), under various permissive licences. The file is long and the same for many packages,
so it is incorporated by reference rather than repeated here; a distribution of Drivio should carry it next
to this file, and the MSI does: it installs one copy of each version in `notices\`, named after a package that
contains it. There are two versions:

- 78,041 bytes, identical in every 10.0.x package listed above (Microsoft.Extensions.*,
  System.Diagnostics.EventLog, System.Security.Cryptography.ProtectedData,
  System.ServiceProcess.ServiceController) and in the native-AOT runtime pack 10.0.15, for example
  `%USERPROFILE%\.nuget\packages\microsoft.netcore.app.runtime.nativeaot.win-x64\10.0.15\THIRD-PARTY-NOTICES.TXT`
- 93,617 bytes, in System.IO.Hashing 11.0.0:
  `%USERPROFILE%\.nuget\packages\system.io.hashing\11.0.0\THIRD-PARTY-NOTICES.TXT`

The current version is published at https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT.

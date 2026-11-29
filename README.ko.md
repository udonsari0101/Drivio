<p align="center"><img src="assets/icons/drivio.png" width="80" height="80" alt="Drivio 프로그램 아이콘"></p>

<h1 align="center">Drivio</h1>

<p align="center">클라우드, NAS, 오브젝트 스토리지를 파일 관리자에 연결합니다.</p>

<p align="center"><a href="#주요-기능">주요 기능</a> · <a href="#소스에서-빌드">소스에서 빌드</a> · <a href="#실행">실행</a> · <a href="README.md">English</a></p>

## 주요 기능

- Windows에서는 드라이브 문자나 로컬 폴더에, Linux와 macOS에서는 FUSE 마운트 폴더에 원격 저장소를 연결합니다.
- 클라우드 저장소와 WebDAV·SFTP·FTP에 연결합니다. Amazon S3, Backblaze B2, Azure Blob Storage, Google Cloud Storage 같은 오브젝트 스토리지도 지원합니다.
- 진행 중인 전송과 업로드 대기 항목을 보고 캐시 보관 기간과 대역폭 제한을 설정합니다. 파일 잠금, 버전 기록, 휴지통, 공유 링크는 저장소의 지원 범위에 따라 사용할 수 있습니다.
- Windows에서는 WinFsp 기반 데스크톱 앱과 CLI를 사용합니다. 선택 설치하는 Windows 서비스로 공용 마운트와 로그인 전 연결을 설정할 수 있습니다.

Drivio는 로컬 프로필에 설정을 저장하고 사용자가 지정한 저장소와 인증 서비스에 직접 연결합니다.

## 소스에서 빌드

| 운영체제 | 데스크톱과 마운트 드라이버 | 빌드 결과 |
| --- | --- | --- |
| Windows | WPF와 WinFsp | 포터블 ZIP, MSI, 설치 EXE |
| Linux | Avalonia와 FUSE 3 | 포터블 tar.gz, Debian 패키지 |
| macOS | Avalonia와 macFUSE | 앱 번들, 포터블 ZIP, 설치 PKG |

### Windows

Windows와 .NET 10 SDK가 필요합니다. 저장소 루트에서 포터블과 설치 파일을 각각 빌드합니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\packaging\windows\New-Portable.ps1 -Architecture x64 -OutputPath artifacts\release
powershell -NoProfile -ExecutionPolicy Bypass -File .\engine\installer\build.ps1 -Architecture x64
```

설치 파일 빌드에는 Visual Studio의 **C++를 사용한 데스크톱 개발** 도구와 Windows SDK도 필요합니다. 설치 EXE에는 WinFsp가 포함되며, 필요한 경우 해당 아키텍처의 .NET Desktop Runtime을 내려받습니다. 포터블 ZIP에는 앱 런타임이 포함되며, 마운트에는 시스템에 설치된 WinFsp 드라이버를 사용합니다. [설치 파일 빌드 옵션](engine/installer/README.md)

### Linux와 macOS

대상 운영체제에서 .NET 10 SDK와 C 빌드 도구를 사용합니다. Linux에서는 FUSE 3 개발 헤더와 `pkg-config`가 필요하고, macOS에서는 macFUSE SDK가 필요합니다. Debian 패키지를 만들려면 `dpkg-deb`를 설치합니다. 포터블만 빌드하려면 `--portable-only`를 추가합니다.

```sh
sh packaging/unix/build.sh 0.1.0 artifacts/release
```

Windows x64와 Linux x64에서는 로컬 WebDAV 마운트를 검증했습니다. macOS는 ARM64 관리 코드 빌드까지 확인했으며, 네이티브 마운트와 설치는 검증이 남아 있습니다.

## 실행

- **Windows 포터블**. ZIP을 풀고 `Drivio-Portable.cmd`를 실행합니다. 프로필은 앱 옆에 저장됩니다. WinFsp가 설치된 상태에서 **드라이브 추가**로 저장소와 마운트 위치를 지정합니다.
- **Linux·macOS 포터블**. 쓰기 가능한 폴더에 압축을 풀고 `./drivio-portable`을 실행합니다. 마운트에는 운영체제의 시스템 드라이버를 사용합니다. 설치판은 운영체제별 사용자 프로필 경로를 사용합니다.
- **데스크톱 미리 보기**. `dotnet run --project ui/Drivio.Desktop.csproj -- --demo`로 예시 드라이브가 포함된 Avalonia 화면을 열 수 있습니다.

## 라이선스

Drivio는 [GPL-3.0-only 라이선스](LICENSE)로 배포됩니다. [제3자 고지](engine/THIRD-PARTY-NOTICES.md)

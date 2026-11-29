<p align="center"><img src="assets/icons/drivio.png" width="80" height="80" alt="Drivio 프로그램 아이콘"></p>

<h1 align="center">Drivio</h1>

<p align="center">클라우드, NAS, 오브젝트 스토리지를 파일 관리자에 연결합니다.</p>

<p align="center"><a href="#주요-기능">주요 기능</a> · <a href="#시작하기">시작하기</a> · <a href="#소스에서-빌드">소스에서 빌드</a> · <a href="#전송-검증">전송 검증</a> · <a href="README.md">English</a></p>

![예시 드라이브 목록을 보여주는 Drivio Windows 앱](assets/screenshots/drivio-desktop-ko.png)

## 시작하기

- **Windows 설치판**. `Drivio-Setup-*.exe`로 설치한 뒤 시작 메뉴에서 Drivio를 엽니다.
- **Windows 포터블**. 쓰기 가능한 폴더에 ZIP을 풀고 WinFsp를 설치한 뒤 `Drivio-Portable.cmd`를 실행합니다. 프로필은 같은 위치의 `data` 폴더에 저장됩니다.
- **Linux·macOS 포터블**. Linux에는 FUSE 3, macOS에는 macFUSE를 설치합니다. 쓰기 가능한 폴더에 압축을 풀고 `./drivio-portable`을 실행합니다.

**드라이브 추가**에서 저장소 종류를 고르고 접속 정보를 입력합니다. Windows에서는 검색과 함께 개인·비즈니스·엔터프라이즈·NAS 필터를 사용할 수 있습니다.

<details>
<summary>드라이브 추가 화면</summary>

![Drivio 드라이브 추가 화면의 저장소 선택 목록](assets/screenshots/drivio-add-drive-ko.png)

</details>

## 주요 기능

### 드라이브 마운트

| Windows 방식 | 사용하는 경우 |
| --- | --- |
| **로컬 디스크** | Windows에서 고정 드라이브로 표시합니다. 로컬 디스크가 필요하거나 네트워크 드라이브를 열지 못하는 앱에서 사용합니다. |
| **네트워크 드라이브** | Windows에서 매핑된 네트워크 드라이브로 표시합니다. 탐색기와 다른 앱에서 원격 저장소로 구분하려면 이 방식을 선택합니다. |

두 방식 모두 원격 저장소를 읽고 쓰며 같은 캐시와 전송 엔진을 사용합니다. Windows는 호환되는 드라이브를 빈 폴더로 연결할 수도 있습니다. Linux와 macOS는 마운트 폴더를 사용합니다.

**개인 드라이브**는 현재 Windows 세션에서 사용합니다. **공용 드라이브**는 선택 설치인 Windows 서비스를 통해 같은 컴퓨터의 다른 사용자도 접근할 수 있습니다. 서비스는 Windows 로그인 전에도 연결할 수 있으며, 공용 로컬 디스크의 LAN 공유를 켜면 네트워크에서도 접근할 수 있습니다.

### 저장소와 로그인

클라우드, WebDAV, SFTP, FTP, NAS와 Amazon S3·Backblaze B2·Azure Blob Storage·Google Cloud Storage 같은 오브젝트 저장소를 연결할 수 있습니다. 서버형 저장소는 주소와 계정 정보를 입력하며, OAuth 공급자는 브라우저에서 로그인합니다.

Windows에서 **Google Drive**를 처음 연결할 때 연결 화면의 **등록하고 로그인**을 누릅니다. Google Cloud 프로젝트에서 Drive API를 활성화하고 **데스크톱 앱** OAuth 클라이언트를 만든 뒤 내려받은 JSON을 가져옵니다. Drivio가 클라이언트 ID와 보안 비밀을 채우고 이후 같은 프로필에서 등록을 재사용합니다. [Google Drive 설정 안내](https://developers.google.com/workspace/drive/api/quickstart/python)

### 프록시와 VPN

- **앱 프록시**. 설정에서 HTTP 또는 SOCKS5 프록시를 등록하고 필요한 드라이브에서 켭니다.
- **드라이브별 WireGuard**. 연결 화면에서 **WireGuard VPN**을 켜고 클라이언트 `.conf`를 가져옵니다. 프로필은 드라이브의 비밀 저장소에 보관됩니다. Drivio가 드라이브에 지정한 터널을 사용하며 운영체제의 라우팅 테이블은 그대로 둡니다.
- **그 밖의 VPN**. OpenVPN이나 IKEv2는 해당 클라이언트에서 연결해 시스템 경로로 사용합니다. Windows의 **외부 VPN 게이트웨이(SOCKS5)**에 VPN 게이트웨이의 주소와 포트를 입력하면 해당 드라이브에만 적용됩니다.

WireGuard는 WebDAV, SFTP, 호환되는 클라우드·오브젝트 저장소의 TCP 연결에 사용할 수 있습니다. 프로필의 DNS와 AllowedIPs를 적용하고 터널이나 저장소 경로를 쓸 수 없으면 연결에 실패합니다. FTP와 FTPS는 별도 경로가 필요합니다. 외부 로그인 브라우저는 운영체제의 경로를 사용합니다. [WireGuard 설정 안내](https://www.wireguard.com/quickstart/)

시스템 VPN이 켜져 있다면 운영체제가 먼저 WireGuard 피어나 프록시까지의 경로를 정합니다. 분할 터널 규칙은 연결 프로세스와 목적지에 적용됩니다. 게이트웨이가 같은 컴퓨터에 있으면 게이트웨이 프로세스가 외부로 연결합니다. SOCKS5는 트래픽을 중계하며 암호화는 VPN이나 저장소 프로토콜이 담당합니다.

### 파일, 캐시, 전송

| 기능 | 사용 방법 |
| --- | --- |
| **전송 활동과 업로드 대기열** | 활동 화면에서 진행률을 확인하고 작업을 재시도하거나 취소합니다. 백그라운드 업로드를 쓰는 경우 종료하거나 프로필을 옮기기 전에 대기열이 끝날 때까지 기다립니다. |
| **캐시와 대역폭** | 읽기·쓰기 캐시 유지 시간, 캐시 크기, 대역폭 한도를 연결 환경에 맞게 조정합니다. |
| **파일 작업** | 저장소가 지원하면 파일 잠금, 버전 기록, 휴지통, 공유 링크를 사용할 수 있습니다. |
| **원격 화면** | Windows 앱이 원격 화면에서 빈 화면으로 보이면 `Ctrl+Shift+R`을 누릅니다. Drivio가 해당 프로필에 소프트웨어 렌더링 설정을 저장합니다. |

## 소스에서 빌드

| 운영체제 | 데스크톱과 마운트 드라이버 | 빌드 결과 |
| --- | --- | --- |
| Windows | WPF와 WinFsp | 포터블 ZIP, MSI, 설치 EXE |
| Linux | Avalonia와 FUSE 3 | 포터블 tar.gz, Debian 패키지 |
| macOS | Avalonia와 macFUSE | 앱 번들, 포터블 ZIP, 설치 PKG |

### Windows

Windows에서 .NET 10 SDK와 Go 1.23.1 이상이 필요합니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\packaging\windows\New-Portable.ps1 -Architecture x64 -OutputPath artifacts\release
powershell -NoProfile -ExecutionPolicy Bypass -File .\engine\installer\build.ps1 -Architecture x64
```

설치 프로그램을 빌드하려면 Visual Studio C++ 도구와 Windows SDK가 추가로 필요합니다. [설치 프로그램 옵션](engine/installer/README.md)

### Linux와 macOS

대상 OS에서 .NET 10 SDK, Go 1.23.1 이상, C 도구로 빌드합니다. Linux는 FUSE 3 개발 헤더와 `pkg-config`가 필요하며 macOS는 macFUSE SDK가 필요합니다. 포터블만 빌드하려면 `--portable-only`를 추가합니다.

```sh
sh packaging/unix/build.sh 0.1.0 artifacts/release
```

## 전송 검증

같은 Windows x64 클라이언트와 HTTPS WebDAV 서버로 1 GiB 파일을 왕복 전송했습니다. 업로드 시간은 파일 생성과 서버 저장 확인을 포함합니다. 다운로드는 Drivio 캐시가 비어 있는 상태에서 시작했습니다. 두 방식 모두 SHA-256이 원본과 일치했습니다.

| Windows 마운트 방식 | 업로드 | 다운로드 |
| --- | ---: | ---: |
| 로컬 디스크 | 39.267초 · 26.1 MiB/s | 93.518초 · 10.9 MiB/s |
| 네트워크 드라이브 | 30.827초 · 33.2 MiB/s | 82.168초 · 12.5 MiB/s |

## 라이선스

[GPL-3.0-only](LICENSE) · [제3자 고지](engine/THIRD-PARTY-NOTICES.md) · [WireGuard 구성 요소 라이선스](network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt)

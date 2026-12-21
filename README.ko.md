<p align="center"><img src="assets/icons/drivio.png" width="80" height="80" alt="Drivio 프로그램 아이콘"></p>

<h1 align="center">Drivio</h1>

<p align="center">클라우드, NAS, 오브젝트 스토리지를 파일 관리자에 연결합니다.</p>

<p align="center"><a href="#주요-기능">주요 기능</a> · <a href="#시작하기">시작하기</a> · <a href="#소스에서-빌드">소스에서 빌드</a> · <a href="README.md">English</a></p>

![예시 드라이브 목록을 보여주는 Drivio Windows 앱](assets/screenshots/drivio-desktop-ko.png)

## 시작하기

- **Windows 설치판**. `Drivio-Setup-*.exe`를 실행하면 필요한 .NET Desktop Runtime과 WinFsp 2.2도 설치합니다. **Options**에서 설치 폴더, 바로가기, Windows 로그인 시 자동 실행을 선택할 수 있습니다.
- **Windows 포터블**. 쓰기 가능한 폴더에 ZIP을 풀고 [WinFsp 2.2 이상](https://github.com/winfsp/winfsp/releases/tag/v2.2)을 설치한 뒤 `Drivio-Portable.cmd`를 실행합니다. 프로필은 같은 위치의 `data` 폴더에 저장됩니다.
- **Linux 설치판**. Debian·Ubuntu에서는 다운로드 폴더에서 `sudo apt install ./drivio-0.1.25-linux-x64.deb`를 실행합니다. ARM 기기는 파일명의 `x64`를 `arm64`로 바꿉니다. APT가 FUSE 3도 함께 설치합니다.
- **macOS 설치판**. Apple Silicon용(`arm64`) 또는 Intel용(`x64`) PKG를 설치하고 응용 프로그램에서 Drivio를 엽니다. 공식 비상업 배포판은 필요한 macFUSE를 같은 설치 과정에서 함께 설치합니다. 확장 승인이 필요하면 **설정 → 일반 → macFUSE 설정… → 시스템 설정 열기**에서 macOS 안내를 따릅니다.
- **Linux·macOS 포터블**. 쓰기 가능한 폴더에 압축을 풀고 `./drivio-portable`을 실행합니다. Linux에서 FUSE 3가 없으면 실행기가 패키지 설치를 제안합니다. 터미널에서 Linux는 `./setup-fuse`, macOS는 `./drivio setup-driver`로 설치를 다시 열 수 있습니다.

**드라이브 추가**에서 저장소 종류를 고르고 접속 정보를 입력합니다. Windows에서는 검색과 함께 개인·비즈니스·엔터프라이즈·NAS 필터를 사용할 수 있습니다.

연결 단계의 **도움말**에서 선택한 서비스의 준비 과정, 입력값, 오류 해결 방법을 볼 수 있습니다. 드라이브 목록에서 행을 더블클릭하면 파일 관리자가 열립니다. 연결이 끊긴 드라이브는 연결을 먼저 시도합니다.

Windows 로그인 후 실행이 늦다면 설치판의 **설정 → 일반 → Windows를 시작할 때 Drivio 실행**을 켜고 **로그인 직후 시작**을 선택하세요. 현재 사용자 계정으로 작업 스케줄러에 등록됩니다. 선택을 해제하면 일반 시작 앱으로 돌아갑니다. 자동으로 연결할 드라이브는 각 드라이브의 시작 시 연결 옵션도 켜세요.

**설정 → 업데이트**에서 [새 버전](https://github.com/udonsari0101/Drivio/releases)을 확인할 수 있습니다. Windows 설치판은 **다운로드 및 설치**로 바로 업데이트할 수 있습니다. 포터블과 다른 플랫폼에서는 릴리스 페이지를 여세요.

Windows 설치판에서 자동 확인과 **Drivio를 종료할 때 자동으로 업데이트 설치**를 켜면 정식 버전을 백그라운드에서 받고 크기와 SHA-256을 검증합니다. 업로드가 끝난 뒤 트레이에서 **종료**를 선택하면 설치가 시작됩니다. 창을 닫아 트레이로 숨기거나 Windows를 종료할 때는 설치하지 않습니다. Windows가 관리자 승인을 요청할 수 있습니다.

자동 설치는 기본 GitHub 피드에서만 사용할 수 있습니다. 시험판을 포함하거나 사용자 지정 피드로 전환하면 자동 설치가 꺼집니다. **이 버전 건너뛰기**를 누르거나 자동 설치를 끄면 준비한 파일도 삭제됩니다.

Windows에서 **0.1.32 이하**를 업데이트할 때는 앱의 업데이트 기능이나 새 버전의 `Drivio-Setup-*.exe`를 사용하세요. 이전 버전 제거 중 탐색기가 닫히는 것을 막기 위해 이 경우에는 단독 MSI로 업데이트할 수 없습니다. Windows가 사용 중인 파일을 나중에 교체하려면 재부팅이 필요할 수 있습니다.

<details>
<summary>드라이브 추가 화면</summary>

![Drivio 드라이브 추가 화면의 저장소 선택 목록](assets/screenshots/drivio-add-drive-ko.png)

</details>

## 주요 기능

아래 메뉴 경로는 Windows 데스크톱 앱 기준입니다. 운영체제, 마운트 방식, 저장소에 따라 사용할 수 있는 옵션이 달라집니다.

### 드라이브 마운트

| Windows 방식 | 사용하는 경우 |
| --- | --- |
| **로컬 디스크** | Windows에서 고정 드라이브로 표시합니다. 로컬 디스크가 필요하거나 네트워크 드라이브를 열지 못하는 앱에서 사용합니다. |
| **네트워크 드라이브** | Windows에서 매핑된 네트워크 드라이브로 표시합니다. 탐색기와 다른 앱에서 원격 저장소로 구분하려면 이 방식을 선택합니다. |

두 방식 모두 원격 저장소를 읽고 쓰며 같은 캐시와 전송 엔진을 사용합니다. Windows는 호환되는 드라이브를 빈 폴더로 연결할 수도 있습니다. Linux와 macOS는 마운트 폴더를 사용합니다.

**개인 드라이브**는 현재 Windows 세션에서 사용합니다. **공용 드라이브**는 선택 설치인 Windows 서비스를 통해 같은 컴퓨터의 다른 사용자도 접근할 수 있습니다. 연결 화면에서 **공용 드라이브 활성화**를 선택하면 서비스 설치에 필요한 관리자 승인을 요청합니다. 서비스는 Windows 로그인 전에도 연결할 수 있으며, 공용 로컬 디스크의 LAN 공유를 켜면 네트워크에서도 접근할 수 있습니다.

| 마운트 옵션 | 사용 방법 |
| --- | --- |
| **자동 연결** | 드라이브에서 **Drivio 시작 시 자동으로 연결**을 켭니다. Windows 로그인과 함께 Drivio를 실행하려면 **설정 → 일반**에서 **Windows를 시작할 때 Drivio 실행**을 켭니다. 조건에 맞는 공용 드라이브는 Windows 서비스를 통해 로그인 전에 연결할 수 있습니다. |
| **연결할 때마다 로그인 요청** | 드라이브를 연결할 때 저장소 로그인을 다시 요청합니다. 호환되는 저장소와 네트워크 경로에서 사용할 수 있습니다. |
| **읽기 전용** | **마운트 → 접근**에서 켜면 이 드라이브를 통해 파일을 읽거나 다른 곳으로 복사할 수 있고 쓰기는 차단됩니다. 보관 자료나 참조 파일에 쓸 수 있습니다. |
| **파일 잠금** | **마운트 → 접근**에서 **파일 잠금**을 켜면 잠금을 지원하는 저장소에 파일을 열어 둔 동안 잠금을 요청합니다. 여러 사람이 같은 저장소에서 파일을 편집할 때 쓸 수 있습니다. |
| **드라이브 아이콘** | Windows 드라이브 편집의 **연결 → 드라이브 아이콘 → 아이콘 선택**에서 저장소 종류와 관계없이 다크·화이트 기본 아이콘을 고릅니다. **찾아보기**는 로컬 `.ico` 파일 하나를 두 테마에 공통 적용합니다. 파일 탐색기에는 다음 마운트 때 반영됩니다. |

### 저장소와 로그인

클라우드, WebDAV, SFTP, FTP, NAS와 Amazon S3·Backblaze B2·Azure Blob Storage·Google Cloud Storage 같은 오브젝트 저장소를 연결할 수 있습니다. 서버형 저장소는 주소와 계정 정보를 입력하며, OAuth 공급자는 브라우저에서 로그인합니다.

- **저장소 폴더 지정**. 폴더 선택을 지원하는 저장소에서는 공유 드라이브의 프로젝트 폴더처럼 필요한 범위만 연결할 수 있습니다.
- **SFTP 로그인 폴더**. 접속 직후 보이는 `EXAMPLE` 폴더를 연결하려면 **로그인 폴더 기준으로 경로 입력**을 켜고 원격 경로에 `EXAMPLE`을 입력하세요. 경로를 비워 두면 로그인 폴더 자체가 열립니다.
- **대체 서버 주소**. 지원하는 서버형 연결에 예비 주소를 추가하면 기본 주소로 연결하지 못할 때 시도할 수 있습니다. 드라이브의 계정 정보와 폴더 경로는 같은 값을 사용합니다.
- **재연결**. 일시적인 네트워크 오류로 연결이 끊기면 다시 연결을 시도합니다. 드라이브 상세에서 현재 상태와 오류 원인, 다시 시도나 재로그인 같은 조치를 확인할 수 있습니다.

Windows에서 **Google Drive**를 연결할 때 **등록하고 로그인**을 누릅니다. Google Cloud 프로젝트에서 Drive API를 활성화하고 **데스크톱 앱** OAuth 클라이언트를 만드세요. 내려받은 JSON을 등록 창에 끌어다 놓거나 **JSON 가져오기**를 누릅니다. 앱이 **테스트 중**이면 같은 프로젝트의 **Google Auth Platform → 대상 → 테스트 사용자**에서 로그인할 계정을 추가하세요. [Google Drive 설정 안내](https://developers.google.com/workspace/drive/api/quickstart/python) · [OAuth 테스트 사용자 안내](https://developers.google.com/identity/protocols/oauth2/production-readiness/overview)

### 프록시, VPN, 인증 터널

- **앱 프록시**. 설정에서 HTTP 또는 SOCKS5 프록시를 등록하고 필요한 드라이브에서 켭니다.
- **드라이브별 WireGuard**. 연결 화면에서 **WireGuard VPN**을 켜고 클라이언트 `.conf`를 가져옵니다. 프로필은 드라이브의 비밀 저장소에 보관됩니다. Drivio가 드라이브에 지정한 터널을 사용하며 운영체제의 라우팅 테이블은 그대로 둡니다.
- **그 밖의 VPN**. OpenVPN이나 IKEv2는 해당 클라이언트에서 연결해 시스템 경로로 사용합니다. Windows의 **외부 VPN 게이트웨이(SOCKS5)**에 VPN 게이트웨이의 주소와 포트를 입력하면 해당 드라이브에만 적용됩니다.
- **Cloudflare Access**. **Cloudflare Access**를 고르고 게시한 호스트를 입력합니다. Drivio가 공식 `cloudflared`를 검증하고 브라우저 인증을 시작합니다. SFTP는 게시된 SSH 경로로 연결합니다. Synology 등 WebDAV는 HTTPS와 공개 포트(일반적으로 `443`)를 사용하며, Cloudflare의 대상 서비스는 NAS의 WebDAV로 설정합니다. Access 인증 후 저장소에 접속할 때는 NAS 또는 SSH 서버의 계정을 사용합니다. [Cloudflare Access CLI 안내](https://developers.cloudflare.com/cloudflare-one/tutorials/cli/)
- **Tailscale**. **Tailscale**을 고르고 tailnet 장치 이름 또는 IP를 입력합니다. Drivio가 처음 tailnet에 참여할 때 브라우저에서 로그인합니다. Tailscale을 선택한 드라이브는 Drivio 노드를 공유합니다. `nas.example-tailnet.ts.net`처럼 입력하면 Tailscale을 제안하고, 사용자가 적용할 수 있습니다. [Tailscale MagicDNS](https://tailscale.com/docs/features/magicdns)

Cloudflare Access와 Tailscale은 **나만 사용** 드라이브에서 사용할 수 있습니다. Tailscale 구성 요소는 Windows 설치·포터블과 Linux·macOS 패키지에 포함됩니다. 패키지에는 WireGuard와 Tailscale 라이선스가 각각 들어 있습니다. Tailscale 감사 로그를 의무화한 tailnet은 지원하지 않습니다.

WireGuard는 WebDAV, SFTP, 호환되는 클라우드·오브젝트 저장소의 TCP 연결에 사용할 수 있습니다. 프로필의 DNS와 AllowedIPs를 적용하고 터널이나 저장소 경로를 쓸 수 없으면 연결에 실패합니다. FTP와 FTPS는 별도 경로가 필요합니다. 외부 로그인 브라우저는 운영체제의 경로를 사용합니다. [WireGuard 설정 안내](https://www.wireguard.com/quickstart/)

시스템 VPN이 켜져 있다면 운영체제가 먼저 WireGuard 피어나 프록시까지의 경로를 정합니다. 분할 터널 규칙은 연결 프로세스와 목적지에 적용됩니다. 게이트웨이가 같은 컴퓨터에 있으면 게이트웨이 프로세스가 외부로 연결합니다. SOCKS5는 트래픽을 중계하며 암호화는 VPN이나 저장소 프로토콜이 담당합니다.

### 전송과 캐시

| 기능 | 찾는 곳과 동작 |
| --- | --- |
| **백그라운드 업로드** | **드라이브 옵션 → 전송**에서 설정합니다. 파일을 닫아도 Drivio가 변경 내용을 계속 올립니다. 저장소에 반영됐는지는 **활동 → 업로드 대기 목록**에서 확인합니다. |
| **업로드 대기와 충돌 처리** | **활동 → 업로드 대기 목록**에서 실패한 전송을 다시 시도하거나 변경 내용을 다른 위치에 저장할 수 있습니다. 파일이 충돌하면 내 버전을 올리거나 두 버전을 모두 보존할 수 있습니다. |
| **대역폭 제한** | **드라이브 옵션 → 전송**에서 드라이브별 다운로드와 업로드 속도 상한을 각각 정합니다. |
| **속도 테스트** | 드라이브 안의 쓰기 가능한 폴더를 선택하고 파일 개수와 크기를 정합니다. 업로드·다운로드 속도가 각각 실시간 그래프로 표시됩니다. 도중에 취소하면 그때까지의 측정 결과가 남고 시험 파일은 정리됩니다. |
| **읽기·쓰기 캐시** | **설정 → 캐시**에서 캐시 폴더와 읽기·쓰기 보존 시간을 고릅니다. Windows에서는 드라이브별 캐시 크기를 제한하고 캐시 파일을 조회하거나 정리할 수 있습니다. 프로필을 옮기기 전에 업로드 대기 목록을 확인합니다. |
| **캐시 암호화** | Windows 앱의 **설정 → 캐시**에서 켭니다. 캐시 디스크가 Windows 파일 암호화(EFS)를 지원하면 새로 저장되는 캐시 파일을 암호화합니다. |
| **미리 보기와 새로 고침** | **드라이브 옵션 → 파일**에서 미리 보기, 지원되는 파일 메타데이터 유지, 원격 목록의 백그라운드 갱신을 설정합니다. |

영구 삭제를 지원하는 쓰기 가능한 SFTP와 WebDAV 드라이브에서 속도 테스트를 사용할 수 있습니다. 테스트 위치의 서버 휴지통을 끈 상태에서 실행합니다. Drivio는 직접 만든 임시 파일만 영구 삭제하고 사라졌는지 확인합니다. 서버가 용량 정보를 제공하면 테스트 전후 수치를 표시합니다. 스냅샷, 보존 정책, 서버의 다른 작업에 따라 수치가 달라질 수 있습니다.

Drivio는 용량 조회가 진행 중이면 **용량 조회 대기 중**, 저장소에서 수치를 제공하지 않으면 **서버 용량 확인 불가**를 표시합니다. 조회 중 파일 관리자는 캐시 디스크 용량을 사용하며, 캐시 디스크를 측정할 수 없으면 임시로 1 TiB를 표시합니다. 응답을 받은 뒤에도 전체 용량을 확인할 수 없으면 0.1.5의 호환 값을 사용합니다. Windows 탐색기에는 약 7.99 EB로 표시됩니다. 드라이브에서 용량을 직접 지정한 경우 그 값이 우선합니다.

### 파일 작업

연결된 드라이브를 선택한 뒤 상세 창이나 우클릭 메뉴에서 **파일·버전·휴지통**을 엽니다. 저장소 종류와 드라이브의 접근 설정에 따라 사용할 수 있는 작업이 달라집니다.

| 기능 | 사용 방법 |
| --- | --- |
| **버전 기록** | 파일을 선택해 저장소에서 제공하는 이전 버전을 확인합니다. 저장소가 지원하면 해당 버전을 다운로드하거나 복원할 수 있습니다. |
| **휴지통** | 저장소의 휴지통 항목을 보고 복원합니다. 저장소에 따라 영구 삭제나 다른 폴더로 복원하는 작업도 제공됩니다. |
| **공유 링크** | 선택한 항목의 링크를 만들고 복사하거나 엽니다. 링크 설정과 공유 해제는 저장소가 지원할 때 표시됩니다. |
| **잠금과 체크아웃** | 지원되는 저장소에서는 파일을 직접 잠그거나 잠금을 해제하고, 체크아웃과 체크인을 할 수 있습니다. |
| **빠른 복사·이동·삭제** | **설정 → 빠른 복사, 이동, 삭제**에서 켭니다. **이름이 이미 있을 때 → 매번 확인**을 선택하면 같은 WebDAV 드라이브 안에서 오른쪽 버튼으로 대상 폴더에 끌어 **빠른 복사** 또는 **빠른 이동**을 고를 수 있습니다. 새 항목은 NAS에서 처리하고 같은 이름의 항목은 탐색기 창에서 한 번에 비교합니다. 기존 폴더끼리의 병합과 일반 Ctrl+V는 Windows가 처리합니다. 기존 드라이브는 연결을 해제한 뒤 **편집 → 옵션 → 빠른 작업**에서 설정하세요. |

### 활동 모니터링과 접근 제어

| 기능 | 사용 방법 |
| --- | --- |
| **실시간 전송과 알림** | **활동**에서 전송별 진행률과 속도를 확인하고 개별 전송을 취소합니다. **알림**에서 최근 연결과 전송 경고를 볼 수 있습니다. |
| **프로그램 모니터링** | **드라이브 옵션 → 프로그램**에서 켭니다. **활동 → 프로그램**에서 드라이브나 프로그램으로 파일 작업을 필터링하고, 열린 파일을 확인하고, 활동 로그를 저장할 수 있습니다. |
| **프로그램 접근 제어** | 지원되는 마운트에서는 **드라이브 옵션 → 프로그램**에서 실행 파일 이름이나 경로로 드라이브 접근을 허용하거나 차단합니다. 차단 규칙이 우선합니다. |

### 구성 백업과 앱 설정

| 기능 | 찾는 곳과 동작 |
| --- | --- |
| **구성 내보내기·가져오기** | **도구**에서 드라이브와 선택한 설정을 백업 파일로 내보냅니다. 로그인 정보를 포함하려면 암호를 설정합니다. 가져오기 전에 파일 내용을 미리 보고 적용 방식을 선택할 수 있습니다. |
| **앱 잠금** | **설정 → 앱 잠금**에서 PIN과 유휴 잠금 시간을 정합니다. **도구 → 지금 잠금**으로 바로 잠글 수 있고, 잠금 시 드라이브 연결도 끊도록 설정할 수 있습니다. |
| **로그인 브라우저** | **설정 → 브라우저**에서 로그인용 브라우저를 고릅니다. 브라우저가 지원하면 개인 정보 보호 창을 사용할 수 있습니다. |
| **언어와 화면** | **설정 → 언어 및 화면**에서 사용자 언어 파일, 인터페이스 글꼴, 색 구성표를 바꿀 수 있습니다. |
| **진단 로그** | **설정 → 진단**에서 로그 수준과 민감한 정보 가리기를 정합니다. **도구 → 로그 폴더 열기**에서 로그 파일을 찾을 수 있습니다. |
| **관리 정책** | 관리자는 로컬 정책 파일로 허용하는 저장소 종류와 서버 주소를 지정할 수 있습니다. 저장소별 읽기 전용이나 구성 가져오기·내보내기 제한도 설정할 수 있습니다. |
| **원격 화면** | Windows 앱이 원격 화면에서 빈 화면으로 보이면 `Ctrl+Shift+R`을 누릅니다. Drivio가 해당 프로필에 소프트웨어 렌더링 설정을 저장합니다. |

## 명령줄

새 터미널에서 `drivio --help`를 실행하세요. Windows 설치 프로그램의 **Add the drivio command to PATH** 옵션은 업데이트할 때 이전 선택을 기억합니다. 옵션을 끈 경우 설치 폴더의 `drivio.exe`를 실행하세요. Windows에서 앱이 닫혀 있으면 명령 뒤에 `--start-engine`을 붙입니다. macOS에서는 PKG의 **사용자화(Customize)** 화면에서 PATH 등록을 선택하고, 설치 후 새 로그인 셸을 여세요. Linux에서는 `drivio`가 CLI를, `drivio-desktop`이 데스크톱 앱을 엽니다. 포터블은 압축을 푼 폴더에서 Windows는 `.\drivio.cmd`, Linux·macOS는 `./drivio`를 실행하세요.

```sh
drivio providers sftp
drivio add sftp sftp://nas.example.com --label Archive --mount-path /mnt/archive \
  --field username=reader --field path=EXAMPLE --field sftpPathFromHome=true --ask-secret password --mount-now=false
drivio mount Archive --interactive
drivio list --mounted --long
drivio unmount Archive
```

마운트할 빈 폴더를 먼저 만드세요. Windows에서는 `R:` 같은 드라이브 문자도 지정할 수 있습니다. 추가·편집 시 `--secret-stdin password`를 쓰면 표준 입력에서 비밀번호를 읽습니다. `--interactive`를 사용하면 터미널에서 자격 증명을 입력하거나 SSH 서버 지문을 확인할 수 있습니다. 브라우저 로그인이 필요한 저장소는 해당 서비스의 앱 등록을 마친 뒤 `authorize 드라이브이름`으로 로그인합니다.

| 명령 | 용도 |
| --- | --- |
| `providers [저장소]` | 지원하는 저장소 키, 저장소별 필드와 비밀번호 입력 키를 확인합니다. |
| `add`, `edit`, `show`, `remove` | 드라이브를 추가하거나 연결 해제된 드라이브의 설정을 편집하고, 상세 조회·등록 해제를 합니다. `--mount-now=false`는 등록만 합니다. |
| `mount`, `unmount` | 이름 또는 ID로 연결·해제합니다. 여러 이름이나 `--all`로 일괄 처리합니다. |
| `list`, `status` | 목록을 필터링·정렬하고 엔진과 드라이버 상태를 확인합니다. 스크립트에서는 `--json`을 사용합니다. |
| `set` | 캐시, 프록시, 정렬, 파일 관리자 열기를 설정합니다. Linux·macOS에서는 새 마운트의 파일·폴더 권한도 8진수로 설정할 수 있습니다. |

## 소스에서 빌드

| 운영체제 | 데스크톱과 마운트 드라이버 | 빌드 결과 |
| --- | --- | --- |
| Windows | WPF와 WinFsp | 포터블 ZIP, MSI, 설치 EXE |
| Linux | Avalonia와 FUSE 3 | 포터블 tar.gz, Debian 패키지 |
| macOS | Avalonia와 macFUSE | 앱 번들, 포터블 ZIP, 설치 PKG |

### Windows

Windows에서 .NET 10 SDK와 Go 1.27.4 이상이 필요합니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\packaging\windows\New-Portable.ps1 -Architecture x64 -OutputPath artifacts\release
powershell -NoProfile -ExecutionPolicy Bypass -File .\engine\installer\build.ps1 -Architecture x64
```

설치 프로그램을 빌드하려면 Visual Studio C++ 도구와 Windows SDK가 추가로 필요합니다. [설치 프로그램 옵션](engine/installer/README.md)

### Linux와 macOS

대상 OS에서 .NET 10 SDK, Go 1.27.4 이상, C 도구로 빌드합니다. Linux는 FUSE 3 개발 헤더와 `pkg-config`가 필요하며 macOS는 macFUSE SDK가 필요합니다. 포터블만 빌드하려면 `--portable-only`를 추가합니다.

```sh
sh packaging/unix/build.sh 0.1.25 artifacts/release
```

GitHub Actions의 **Build release packages**에서 각 운영체제용 설치 파일을 빌드하고 검사합니다. macOS 빌드에 `DRIVIO_BUNDLE_MACFUSE=1`을 지정하면 PKG에서 Drivio와 macFUSE를 함께 설치하며 포터블에도 공식 서명 설치 파일을 포함합니다. 비상업 배포이거나 공급자의 서면 허가가 있을 때 사용할 수 있습니다. [macFUSE 라이선스](https://github.com/macfuse/macfuse/blob/master/LICENSE.txt)

macOS 서명·공증을 사용하려면 GitHub 저장소 Secrets에 개인 키를 포함한 Developer ID 인증서 두 개(`MACOS_APPLICATION_P12`, `MACOS_INSTALLER_P12`, Base64), 공통 비밀번호(`MACOS_P12_PASSWORD`), App Store Connect 팀 키의 `APPLE_API_KEY_ID`, `APPLE_API_ISSUER_ID`, `APPLE_API_KEY_P8`(PEM 원문)을 등록합니다. 저장소 변수 `DRIVIO_REQUIRE_MACOS_SIGNING=1`을 설정하면 인증서가 빠진 릴리스는 중단됩니다.

## 라이선스

[GPL-3.0-only](LICENSE) · [제3자 고지](engine/THIRD-PARTY-NOTICES.md) · [WireGuard 구성 요소 라이선스](network/Drivio.WireGuard/THIRD-PARTY-LICENSES.txt) · [Tailscale 구성 요소 라이선스](network/Drivio.Tailscale/THIRD-PARTY-LICENSES.txt)

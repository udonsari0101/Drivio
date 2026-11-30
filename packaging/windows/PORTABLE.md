# Drivio portable for Windows

Extract the ZIP to a writable folder and run `Drivio-Portable.cmd`. Your settings, drives and caches are stored in the `data` folder next to the launcher. Close Drivio and let pending uploads finish before moving the folder.

The package includes the .NET runtime. Mounting drives requires [WinFsp 2.2](https://github.com/winfsp/winfsp/releases/tag/v2.2) or later. The portable launcher uses a separate profile and skips Windows startup, machine service and Explorer extension registration.

Use `Drivio-Cli-Portable.cmd --help` for command-line control of this instance.

## Windows용 Drivio 포터블

ZIP을 쓰기 가능한 폴더에 풀고 `Drivio-Portable.cmd`를 실행하세요. 설정, 드라이브 정보, 캐시는 실행 파일 옆 `data` 폴더에 저장됩니다. 폴더를 옮기기 전에 업로드가 끝날 때까지 기다린 뒤 Drivio를 종료하세요.

패키지에 .NET 런타임이 들어 있습니다. 드라이브를 연결하려면 [WinFsp 2.2](https://github.com/winfsp/winfsp/releases/tag/v2.2) 이상이 필요합니다. 포터블은 별도 프로필을 사용하며 시작 프로그램, 시스템 서비스, 탐색기 확장을 등록하지 않습니다.

명령줄로 제어하려면 `Drivio-Cli-Portable.cmd --help`를 실행하세요.

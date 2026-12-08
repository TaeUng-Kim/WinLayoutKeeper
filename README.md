<p align="center">
  <img src="icon_preview.png" width="96" alt="WinLayoutKeeper 아이콘">
</p>

# WinLayoutKeeper

노트북에 모니터를 연결해서 쓰다가 회의 때문에 모니터를 뺐다가 다시 꽂으면,
**창들이 원래 있던 모니터의 원래 자리로 돌아오게** 해 주는 Windows 트레이 프로그램입니다.

Windows의 "모니터 연결을 기준으로 창 위치 기억" 옵션은 노트북만 쓰는 동안 창을 옮기면
그 위치를 새로 기억해 버려서 원래 배치로 돌아오지 않습니다.
WinLayoutKeeper는 **모니터를 빼기 직전의 배치를 따로 보관**해 두기 때문에,
노트북에서 창을 아무리 옮겨도 다시 연결하면 원래 배치로 돌아옵니다.

## 주요 기능

- 외부 모니터가 **1대라도** 연결돼 있으면 창 배치를 **1초마다 자동 저장** (덮개를 닫고 외부 모니터만 쓰는 경우 포함)
- 노트북 내장 화면만 쓰는 동안에는 저장하지 않음 → 모니터 배치가 덮어써지지 않음
- 모니터를 다시 꽂으면 **자동 복원** (늦게 자리 잡는 창을 위해 2.5초 간격으로 두 번)
- 일반 창, 화면에 스냅한 창, 최대화한 창, 최소화한 창 모두 복원
- **모니터 구성별로 따로 기억** (회사 자리 3대, 회의실 프로젝터 등)
- 모니터 순서만 바뀐 새 구성은 기존 배치를 모니터 순서에 맞게 옮겨 씀
- 재부팅 후에도 배치 유지, 로그인 직후 다시 연 프로그램을 예전 자리로 보냄
- Windows 로그인 시 자동 실행, 관리자 권한 불필요, 인터넷 연결 없음
- CPU 사용량 거의 0% (창 30개 기준 저장 1회 약 2.5ms)

## 설치

1. [최신 릴리스](https://github.com/TaeUng-Kim/WinLayoutKeeper/releases/latest)에서 `WinLayoutKeeper-v<버전>.exe`를 내려받습니다.
   (예: `WinLayoutKeeper-v1.1.0.exe`)
   .NET 런타임이 포함돼 있어 **.NET이나 다른 프로그램을 따로 설치할 필요가 없습니다.**
2. 원하는 폴더(예: `C:\Tools\WinLayoutKeeper`)에 두고 실행합니다.
3. 작업 표시줄 트레이(^ 안)에 아이콘이 생기고, 다음부터는 로그인하면 자동으로 실행됩니다.

> 서명되지 않은 exe라서 처음 실행할 때 "Windows의 PC 보호" 경고가 뜰 수 있습니다.
> **추가 정보 → 실행**을 누르면 됩니다.

### 새 버전으로 업데이트

1. 새 버전 exe를 실행합니다.
2. "실행 중인 프로그램을 종료하고 새 버전으로 바꿀까요?" 창에서 **예**를 누릅니다.
   쓰던 버전이 배치를 저장하고 종료된 뒤 새 버전이 실행됩니다.
   자동 실행 등록은 새 exe로 바뀌고, 저장된 배치는 그대로 이어집니다.
3. 예전 버전 exe는 지워도 됩니다.

- 실행 중인 것과 같은 버전이나 **더 예전 버전**을 실행하면, 실행 중인 버전과 파일 위치를 알려 주고 바로 꺼집니다.
- v1.1.0 이하를 쓰고 있다면 버전을 알 수 없어 자동으로 바뀌지 않습니다.
  이때는 트레이 아이콘 우클릭 → **종료** 후 새 버전을 실행해 주세요. (한 번만 하면 됩니다)

## 사용법

설치 후에는 따로 할 일이 없습니다. 모니터를 연결한 상태에서 평소처럼 창을 배치하고,
회의 때 모니터를 뺐다가 돌아와서 다시 꽂으면 됩니다.

### 트레이 메뉴 (아이콘 우클릭)

| 메뉴 | 동작 |
|---|---|
| WinLayoutKeeper v(버전) | 지금 쓰는 버전 표시. 누르면 GitHub 최신 릴리스 페이지를 열어 새 버전 확인 |
| 모니터 N대 · 마지막 저장 (시각) | 현재 화면 수와 마지막 저장 시각 (표시만 함) |
| 지금 배치 저장 | 현재 배치를 바로 저장 |
| 지금 배치 복원 | 저장된 배치로 바로 복원 (아이콘 더블클릭도 같음) |
| 자동 저장 일시 중지 | 잠시 배치를 바꿔 쓸 때 기존 배치를 보호 |
| Windows 로그인 시 자동 실행 | 자동 실행 켜기/끄기 |
| 저장 폴더 열기 | 배치 파일·로그가 있는 폴더 열기 |
| 제거 | 설정·배치 파일을 지우고 종료 (확인 창 표시) |
| 종료 | 프로그램 종료 |

## 동작 방식

| 상황 | 동작 |
|---|---|
| 외부 모니터 1대 이상 연결 | 1초마다 배치를 메모리에 저장, 파일에는 최대 1분에 한 번 기록 |
| 외부 모니터 모두 해제 (내장 화면만) | 저장 중단. 해제 직전 배치를 파일에 즉시 기록 |
| 모니터 재연결 | 2.5초 뒤 복원, 2.5초 뒤 한 번 더 복원. 그 뒤 8초 지나서 저장 재개 |
| 로그인 직후 10분 | 재부팅 전 기록과 제목까지 같은 일반 창을 예전 자리로 보냄 |

- 외부 모니터 여부는 Windows가 알려 주는 화면 연결 방식(내장 패널/HDMI/DisplayPort 등)으로 판단합니다.
- 모니터 구성은 각 모니터의 **위치와 해상도**로 구분합니다.
- 업무 중 새로 연 창(메일 창, 캡처 결과창 등)은 옮기지 않습니다.

## 만드는 파일과 설정

| 위치 | 내용 |
|---|---|
| `%LOCALAPPDATA%\WinLayoutKeeper\layouts.bin` | 모니터 구성별 창 배치 (프로그램 경로, 창 제목, 위치) |
| `%LOCALAPPDATA%\WinLayoutKeeper\WinLayoutKeeper.log` | 복원·이동 기록 (1MB 넘으면 새로 씀) |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\WinLayoutKeeper` | 로그인 시 자동 실행 |
| `HKCU\Software\WinLayoutKeeper` | 첫 실행 여부, 실행 중인 버전·파일 위치 (종료하면 지움) |

exe가 있는 폴더에는 아무 파일도 만들지 않습니다.

## 제거

트레이 아이콘 우클릭 → **제거** → 열린 폴더에서 exe 파일(`WinLayoutKeeper-v<버전>.exe`) 삭제.

명령줄에서는 `WinLayoutKeeper-v<버전>.exe --uninstall --yes`로 확인 창 없이 설정을 지울 수 있습니다.

## 한계

- 모니터를 빼 둔 동안 **닫은 창**은 되돌리지 않습니다.
- 재부팅 후에는 창을 제목으로 구분하므로, 제목이 바뀐 창(예: 다른 탭이 열린 브라우저 창)은 예전 자리로 가지 않습니다.
  대부분의 프로그램은 스스로 창 위치를 기억하므로 실사용에는 영향이 적습니다.
- 해상도가 같은 모니터 두 대의 좌우 순서만 바꾼 경우에는 어느 모니터인지 구분할 수 없습니다.
- 관리자 권한으로 실행된 창은 옮기지 못할 수 있습니다.
- 모니터를 뽑기 직전 1초 안에 바꾼 배치는 저장되지 않았을 수 있습니다.

## 빌드 (개발자용)

> 프로그램을 **쓰기만** 할 때는 이 항목이 필요 없습니다. [Releases](https://github.com/TaeUng-Kim/WinLayoutKeeper/releases)의 exe에는
> .NET 런타임이 포함돼 있어 아무것도 설치하지 않아도 실행됩니다.

소스 코드에서 직접 빌드하려면 [.NET 10 SDK](https://dotnet.microsoft.com/download)가 필요합니다.

```powershell
# 개발용 (.NET 10 Desktop Runtime 필요, 약 200KB)
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish

# 배포용 (런타임 포함 단일 exe, 약 49MB)
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist

# 릴리스 첨부용으로 파일 이름에 버전 붙이기 (예: WinLayoutKeeper-v1.1.0.exe)
$ver = (Get-Item dist\WinLayoutKeeper.exe).VersionInfo.ProductVersion
Rename-Item dist\WinLayoutKeeper.exe "WinLayoutKeeper-v$ver.exe"
```

파일 이름은 바꿔도 동작에 영향이 없습니다. 중복 실행 방지와 자동 실행 등록은 파일 이름과 관계없이 동작하고,
배치는 `%LOCALAPPDATA%\WinLayoutKeeper`에 저장됩니다.

### 명령줄 옵션

| 옵션 | 동작 |
|---|---|
| `--test` | 저장→복원→비교, 구성 옮겨 쓰기, 파일 왕복을 시험하고 결과를 `%TEMP%\wlk_test_result.txt`에 기록 |
| `--uninstall --yes` | 확인 창 없이 설정·배치 파일 삭제 (트레이 프로그램을 먼저 종료한 뒤 사용) |
| `--replace` | 실행 중인 것보다 새 버전이면 묻지 않고 교체 |
| `--make-icon <ico> [png]` | 아이콘 파일 생성 |

## 소스 구성

| 파일 | 내용 |
|---|---|
| `Program.cs` | 진입점, 명령줄 옵션 |
| `InstanceGuard.cs` | 중복 실행 방지, 실행 중 버전 비교·새 버전으로 교체 |
| `TrayContext.cs` | 트레이 메뉴, 주기적 저장, 모니터 변경 감지, 자동 실행, 제거, 로그 |
| `LayoutManager.cs` | 창 배치 저장·복원, 구성 옮겨 쓰기, `layouts.bin` 읽기·쓰기 |
| `DisplayInfo.cs` | 노트북 내장 화면과 외부 모니터 구분 |
| `Native.cs` | Win32 API 선언 |
| `IconArt.cs` | 아이콘 그리기 |

## 변경 이력

[CHANGELOG.md](CHANGELOG.md)를 참고하세요.

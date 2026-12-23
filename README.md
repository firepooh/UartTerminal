# UartTerminal

ESP32 펌웨어 개발에 맞춘 Windows용 UART 터미널이다.
로그 확인, 명령 전송, 펌웨어 플래시를 창 하나에서 한다.
Claude Code 같은 AI도 같은 포트에 연결해 함께 쓸 수 있다.

![컬러 로그와 AI가 보낸 명령이 함께 보이는 메인 화면](docs/images/main.png)

- **AI와 포트 공유**: AI가 명령을 보내고 응답을 읽는다. AI가 보낸 명령은 화면에 `[AI→]`로 표시된다.
- **펌웨어 플래시**: 빌드 zip이나 폴더를 고르면 주소와 칩을 자동으로 채운다. 끝나면 포트를 다시 연다.
- **창 폭에 맞춘 줄바꿈**: 창 크기를 바꾸면 이미 받은 로그도 새 폭에 맞춰 다시 정렬된다.
- **저장 명령**: 자주 쓰는 명령을 버튼으로 만들어 클릭 한 번으로 보낸다.
- **여러 보드 동시 사용**: 탭과 화면 분할로 포트 여러 개를 나란히 본다.
- **메시지 파싱**: `S1=1024_2026…` 같은 메시지를 항목별 값으로 풀어서 보여준다.

## 설치

[Releases](https://github.com/firepooh/UartTerminal/releases/latest)에서 zip을 받아 압축을 풀고 `UartTerminal.exe`를 실행한다.

| 파일 | 크기 | 용도 |
|---|---|---|
| `UartTerminal-win-x64-standalone.zip` | 87 MB | .NET이 들어 있어 바로 실행된다 |
| `UartTerminal-win-x64.zip` | 15 MB | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)이 설치된 PC용 |

두 파일 모두 esptool이 들어 있어 ESP-IDF가 없는 PC에서도 펌웨어를 플래시할 수 있다.

## 연결

<img src="docs/images/connect.png" width="440" alt="저장된 세션과 감지된 포트를 고르는 연결 창">

1. `Ctrl+T`를 눌러 연결 창을 연다.
2. 포트와 속도를 고르고 [연결]을 누른다.

- 속도는 포트별로 기억한다. 처음 여는 포트는 115200으로 시작한다.
- **열 때 보드 리셋**을 켜면 부팅 로그를 첫 줄부터 볼 수 있다.
- USB를 뽑았다가 다시 꽂으면 자동으로 다시 연결한다.
- 탭의 상태 점을 누르면 연결을 끊거나 다시 연결한다.

### 통신 속도 바꾸기

<img src="docs/images/baud.png" width="380" alt="상태바에서 연 통신 속도 목록">

상태바의 속도를 누르면 포트가 열린 상태에서 속도를 바꿀 수 있다.
목록에 없는 속도는 [직접 입력…]으로 넣는다.

### 세션 저장

![세션 관리 창](docs/images/sessions.png)

보드마다 포트, 속도, 개행 문자, 명령 그룹, 로그 폴더를 세션으로 저장한다.
다음부터는 연결 창에서 세션을 더블클릭하면 같은 설정으로 연결된다.

## 로그 보기

창을 넓히거나 좁히면 긴 줄이 창 폭에 맞춰 다시 나뉜다. 한글도 글자 폭에 맞게 정렬된다.

**넓은 창**

![넓은 창에서 본 로그](docs/images/reflow-wide.png)

**좁은 창**

<img src="docs/images/reflow-narrow.png" width="600" alt="좁은 창에서 본 같은 로그">

- ESP-IDF 로그의 색을 그대로 표시하고, 최근 10,000줄을 보관한다.
- `Ctrl+F`로 로그에서 글자를 찾는다.
- [보기] > [타임스탬프 표시]를 켜면 줄마다 받은 시각이 나온다.
- 마우스로 드래그하면 복사되고, 오른쪽 버튼을 누르면 붙여 넣는다.

### 화면 분할

![포트 두 개를 좌우로 나눈 화면](docs/images/split.png)

오른쪽 위 버튼으로 좌우, 상하, 격자 분할을 고른다.
탭을 새 창으로 떼어 내거나 메인 창으로 다시 합칠 수도 있다.

### 파일로 기록

<img src="docs/images/log.png" width="440" alt="로깅 설정 창">

[터미널] > [로깅…]에서 시작한다. 색상 코드 없이 화면에 보이는 글자를 저장한다.
파일 이름에는 세션, 포트, 시각이 들어간다. (예: `sensor_COM4_261223_144319.log`)

## 명령 보내기

터미널 화면에 글자를 입력하면 바로 전송된다. 방향키, Tab, `Ctrl+C`도 보드로 보낸다.
아래 입력창에서 한 줄을 다 쓴 뒤 보낼 수도 있다.

![저장 명령 편집 창](docs/images/commands.png)

자주 쓰는 명령은 저장해 두고 버튼으로 보낸다.

- 명령을 프로젝트별 그룹과 폴더로 나눈다.
- 여러 줄을 저장하면 위에서부터 차례로 보낸다. 줄 사이 간격은 기본 500 ms이다.
- 재부팅처럼 조심해야 하는 명령에는 **전송 전 확인**을 켠다.
- `Ctrl`을 누른 채 버튼을 클릭하면 바로 보내지 않고 입력창에 채운다.

## 펌웨어 플래시

![빌드 zip을 불러온 펌웨어 플래시 창](docs/images/flash.png)

1. [보드] > [펌웨어 플래시…]를 연다.
2. 빌드 zip이나 ESP-IDF `build` 폴더를 고른다. 주소, 칩, 파일 목록이 자동으로 채워진다.
3. [플래시 시작]을 누른다.

플래시하는 동안 터미널이 포트를 비워 주고, 끝나면 다시 연결한다.
처음에는 `app`과 `otadata`만 선택되어 있다. 부트로더나 파티션 테이블을 바꿨으면 직접 선택한다.

ESP32, S2, S3, C2, C3, C6, H2, P4를 지원한다.

### 부분 플래시

![파일 하나를 지정한 주소에 쓰는 부분 플래시 탭](docs/images/flash-region.png)

파일 하나를 원하는 주소에 쓴다. bin 파일, zip 파일, http 링크를 넣을 수 있다.

### 보드 리셋

DTR/RTS 자동 리셋 회로가 있는 보드는 버튼을 누르지 않고 리셋할 수 있다.

- `Alt+R`: 리셋
- `Alt+Shift+R`: 부트로더 모드 진입

## 메시지 파싱

![받은 메시지를 항목별로 풀어 보여주는 패널](docs/images/parse.png)

`키=값_값_값` 형식으로 받은 메시지를 이름, 단위, 상태 문구로 바꿔 보여준다.
값이 바뀐 항목은 잠시 파란색으로 표시된다. 오른쪽 위 패널 버튼으로 켠다.

메시지 형식은 `%APPDATA%\UartTerminal\parsers.json`에 적는다.

```json
{
  "schemaVersion": 1,
  "messages": [
    {
      "key": "T1",
      "name": "측정값",
      "fields": [
        { "name": "온도", "unit": "℃", "scale": 0.1 },
        { "name": "습도", "unit": "%", "scale": 0.1 },
        { "name": "모드", "enum": { "0": "대기", "1": "측정" } }
      ]
    }
  ]
}
```

이렇게 적으면 `T1=234_412_1`이 온도 23.4 ℃, 습도 41.2 %, 모드 측정으로 표시된다.
시각, 비트, 정규식 설정은 [메시지 파싱 형식](docs/design.md#242-메시지-파싱-패널)에 있다.

## AI 연결 (MCP)

UartTerminal은 MCP 서버를 내장하고 있다. Claude Code에는 한 번만 등록하면 된다.

```powershell
claude mcp add --scope user --transport http uart http://127.0.0.1:17300/mcp
```

포트를 연 다음 AI에게 이렇게 요청한다.

- "COM4에 `version`을 보내고 응답을 확인해줘."
- "보드를 리셋하고 부팅 로그에서 오류를 찾아줘."
- "빌드해서 플래시하고 정상 부팅하는지 확인해줘."

포트를 열면 MCP가 기본으로 켜진다. 연결 창에서 끌 수 있다.
[MCP] > [AI 읽기 전용]을 켜면 AI는 로그를 읽기만 하고 명령을 보내지 못한다.
MCP 주소는 같은 PC에서만 접속할 수 있다.

AI가 쓸 수 있는 도구 9종은 [MCP 문서](docs/MCP.md)에 정리되어 있다.

## 단축키

| 키 | 동작 |
|---|---|
| `Ctrl+T` / `Ctrl+W` | 새 연결 / 탭 닫기 |
| `Alt+N` / `Alt+I` | 재연결 / 연결 해제 |
| `Alt+R` / `Alt+Shift+R` | 보드 리셋 / 부트로더 모드 진입 |
| `Alt+B` | 명령 바 표시 |
| `Ctrl+F` | 찾기 |
| `Ctrl+Ins` / `Shift+Ins` | 복사 / 붙여넣기 |
| `Ctrl+End` | 맨 아래로 이동 |
| `Ctrl+휠` | 글자 크기 조절 |

메뉴 언어는 [보기] > [언어]에서 한국어와 English 중에 고른다.

## 소스에서 빌드

.NET SDK 11.0.100 이상이 필요하다.

```powershell
./tools/fetch-esptool.ps1
dotnet build UartTerminal.slnx -c Release
dotnet test UartTerminal.slnx -c Release
```

`fetch-esptool.ps1`은 펌웨어 플래시에 쓰는 esptool을 내려받는다.

## 문서

- [MCP 서버와 도구](docs/MCP.md)
- [설계 기록](docs/design.md)
- [외부 프로그램 라이선스](THIRD-PARTY-NOTICES.md)

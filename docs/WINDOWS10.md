# Windows 10 호환성 안내

## 지원 범위

- 앱은 .NET 10 Desktop Runtime을 설치 파일에 포함합니다. 공식 지원 범위는 Microsoft의
  [지원 OS 목록](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)을 참고하세요.
- 설치 프로그램의 최소 빌드는 **Windows 10 1607 (Build 14393)** 입니다. 이 값은 설치 프로그램의 진입 기준입니다.
- **Windows 10 1803 (Build 17134)** 은 Microsoft의 .NET 10 지원 목록에 없으며, 새 배포본의 실기 검증이 남아 있습니다.
- 현재 공식 배포는 **64비트(x64) Windows** 전용입니다.

## Windows 10 20H2에서 시작 직후 종료되는 경우

Windows 10 Enterprise 20H2 빌드 19042.2311에서 v1.0.0의 .NET 10.0.13이 CET 호환성 검사 중
`0x80131506`으로 종료되는 것을 확인했습니다. 구형 Windows와의 호환성을 위해 x64 앱 실행 파일에서
CET 섀도 스택을 사용하지 않도록 구성했습니다. 이 옵션은 앱 실행 파일에만 적용됩니다.
[Microsoft CET 호환성 안내](https://learn.microsoft.com/dotnet/core/compatibility/interop/9.0/cet-support)

수정된 실행 파일의 CET 플래그와 최신 Windows에서의 시작을 확인했습니다. 20H2와 그 이전 빌드의
실기에서 설치, 첫 실행, 영상 재생 및 CPU AI 검증이 남아 있습니다.

## Windows 10 1803 (Build 17134) 호환성

아래는 2026-12-08에 .NET 8 기반 x64·x86 배포본을 대상으로 수행한 정적 분석과 코드 검토 결과입니다.

| 항목 | 1803에서의 동작 |
|---|---|
| 실행 파일·네이티브 DLL | 네이티브 바이너리 x64 418개, x86 419개의 import(지연 로드 포함)를 Windows API 메타데이터(win32metadata)의 최소 지원 OS와 대조했습니다. Windows 10 1607(14393)보다 새로운 API를 정적으로 참조하는 파일은 없습니다(메타데이터에 최소 버전이 없는 93개 API는 개별 확인). DirectML·DXCore·D3D12는 ONNX Runtime이 지연 로드하므로 CPU 추론에서는 불러오지 않습니다. |
| 한글 경로 | `app.manifest`의 UTF-8 코드 페이지 설정은 1903부터 적용되어 1803에서는 CP949로 동작합니다. FFmpeg·LibVLC에는 UTF-8, MediaInfo·ONNX Runtime·앱의 Win32 호출에는 UTF-16으로 경로를 넘기므로 코드 페이지와 관계없이 한글 경로를 열 수 있습니다. |
| AI 기능 | DirectML은 1903(18362)부터 OS에 내장됩니다(앱은 DirectML.dll을 번들하지 않음). 1803·1809에서는 GPU/NPU를 탐색하지 않고 모든 모델을 CPU로 실행하며, 정보 창에 "GPU/NPU 가속은 Windows 10 1903 이상 필요"로 표시합니다. |
| 다크 모드 제목 표시줄 | 1809부터 지원합니다. 1803에서는 창 내부만 다크 테마로 바뀌고 제목 표시줄은 시스템 기본색으로 남습니다. |
| DPI·긴 경로 | Per-Monitor V2 DPI(1703+)와 긴 경로(1607+, 정책 활성화 시)는 1803에서 그대로 동작합니다. |
| VC++ 런타임 | ONNX Runtime(AI 기능)만 시스템 VC++ 런타임을 사용합니다. 1803 시절 PC에는 2015~2019 런타임이 남아 있는 경우가 많아, 설치 프로그램이 레지스트리의 런타임 버전을 내장 재배포 패키지와 비교해 오래됐으면 업데이트합니다. |

- 구버전 VC++ 런타임이 다른 프로그램에서 사용 중이면 교체가 재부팅 뒤로 미뤄집니다. 이때 설치
  프로그램이 재시작을 요청하고, 재시작 전에는 프로그램 자동 실행을 건너뜁니다.
- `/VERYSILENT`로 일괄 배포할 때 재시작이 필요하면 Inno Setup이 바로 재부팅합니다.
  배포 도구에서 재부팅을 따로 관리한다면 `/NORESTART`를 함께 지정하세요.
- 설치 로그(`%TEMP%\Setup Log ….txt`)에 `VC++ x64 runtime installed …, bundled …`와
  재배포 패키지 종료 코드(`exit code: 0` 또는 `3010`)가 기록됩니다.

## Windows 10에서 탐색이 이상할 때 확인 순서

1. **최신 설치 파일인지 확인**
   - 이전 버전에는 정상 MP4를 raw H.264로 오인하는 Probe 버그가 있었습니다.
   - 최신 버전 로그에 아래가 보여야 정상입니다.

   ```text
   Probe: standard=True proprietary=False raw=False container=True requires=False demuxer=-
   ```

2. **엔진 호환성 확인**
   - 상단 엔진 스위치 또는 `Ctrl+E`로 **VLC 호환 엔진**으로 전환해 봅니다.
   - VLC에서 탐색이 정상이고 Flyleaf에서만 이상하면 GPU/드라이버 디코딩 문제일 수 있습니다.

3. **로그 확인**

   ```text
   C:\Program Files\FreedomToVideo\logs\freedomtovideo.log
   ```

   설치 폴더에 쓸 수 없으면:

   ```text
   %LOCALAPPDATA%\FreedomToVideo\Logs\freedomtovideo.log
   ```

   아래 항목을 확인합니다.

   ```text
   OS: Microsoft Windows 10.0.19045 ...
   Probe: standard=... requires=...
   Open: ready duration=... engine=...
   Seek: target=...ms engine=...
   Seek done: target=...ms elapsed=...ms actual=...ms
   ERROR ...
   ```

4. **설치 단계 오류**
   - Inno Setup 로그: `%TEMP%\Setup Log YYYY-MM-DD #NN.txt`
   - UAC/실행 차단은 **이벤트 뷰어 → Windows 로그 → 응용 프로그램**의
     `Application Error` / `.NET Runtime` 확인

5. **자동 진단**

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\build\Test-SeekAutomation.ps1 `
     -VideoPath "C:\path\to\video.mp4" `
     -ExePath "C:\Program Files\FreedomToVideo\FreedomToVideo.exe"
   ```

## 이번 빌드에서 보완한 Windows 10 관련 사항

- 설치 최소 OS를 Windows 10 1607로 완화
- Seek가 진행 중일 때 엔진의 이전 위치가 슬라이더를 덮어쓰지 않도록 수정
  (느린 Windows 10/저사양 PC에서 탐색 위치가 되돌아가 보이던 문제)
- Seek 소요 시간과 실제 위치를 로그에 기록
- 정상 MP4를 raw H.264로 오인하던 Probe 로직 수정
- 대용량 파일 Seek 코얼레싱(75ms) 및 재생 중 빠른 Seek 유지

실제 Windows 10 실기에서 추가 증상이 있으면 위 로그의
`OS:`, `Probe:`, `Open: ready`, `Seek:`, `Seek done` 줄과
`winver` 빌드 번호를 함께 보내주세요.

# 영상에 자유를 (Freedom to Video)

[![Windows CI/CD 빌드 상태](https://github.com/npr05324/FreedomToVideo/actions/workflows/windows.yml/badge.svg?branch=main&event=push)](https://github.com/npr05324/FreedomToVideo/actions/workflows/windows.yml?query=branch%3Amain+event%3Apush)
[릴리스](https://github.com/npr05324/FreedomToVideo/releases) · [버전 태그](https://github.com/npr05324/FreedomToVideo/tags)

## 다운로드

| 파일 | 다운로드 |
|---|---|
| 정식 오프라인 설치 파일 (32비트·64비트 통합) | [EXE](https://github.com/npr05324/FreedomToVideo/releases/latest/download/FreedomToVideo_Setup.exe) |
| 테스트 오프라인 설치 파일 (64비트) | [EXE](https://github.com/npr05324/FreedomToVideo/releases/latest/download/FreedomToVideo_Test_x64.exe) |
| 32비트 SBOM (x86) | [PDF](https://github.com/npr05324/FreedomToVideo/releases/latest/download/sbom-x86.pdf) · [JSON](https://github.com/npr05324/FreedomToVideo/releases/latest/download/sbom-x86.json) · [XML](https://github.com/npr05324/FreedomToVideo/releases/latest/download/sbom-x86.xml) |
| 64비트 SBOM (x64) | [PDF](https://github.com/npr05324/FreedomToVideo/releases/latest/download/sbom-x64.pdf) · [JSON](https://github.com/npr05324/FreedomToVideo/releases/latest/download/sbom-x64.json) · [XML](https://github.com/npr05324/FreedomToVideo/releases/latest/download/sbom-x64.xml) |
| 다운로드 검증용 SHA-256 | [체크섬](https://github.com/npr05324/FreedomToVideo/releases/latest/download/SHA256SUMS.txt) |

직접 다운로드는 이 파일들이 포함된 정식 릴리스를 게시하면 활성화됩니다. 게시 전 검증 파일은 권한이 있는 사용자가 [Windows CI 수동 실행 결과](https://github.com/npr05324/FreedomToVideo/actions/workflows/windows.yml?query=event%3Aworkflow_dispatch)의 **Artifacts**에서 받을 수 있습니다.

테스트 EXE는 64비트 앱과 VC++ 재배포 패키지를 포함하며, 관리자 권한으로 `C:\Program Files\FreedomToVideo-Test`에 설치합니다.

> 교통 관련 영상을 위한 고성능 영상 시청·분석 툴
> **김현우** · 개인 프로젝트 (소속 기관과 무관)
> npr05324@police.go.kr

**License: GNU General Public License v3.0 (GPL-3.0)**

> **안내 및 면책**
> - 이 프로그램은 개인이 개인 시간에 만든 오픈소스 프로젝트이며, 어떤 정부 기관·수사 기관의 공식 도구가 아니고 그 기관들과 무관합니다.
> - 번호판 판독, 얼굴 감지·블러, 위변조 참고 분석, 큰 소리 지점 표시 등 모든 분석 결과는 **참고용**입니다. 정확성을 보증하지 않으며, 증거 판단은 원본 영상과 전문가 검토로 하시기 바랍니다 (GPL-3.0 제15·16조, 무보증).
> - 타인이 촬영된 영상을 처리·공유할 때의 개인정보 보호 책임은 사용자에게 있습니다. 공유 전에는 얼굴·번호판 가림 기능을 활용하세요.
> - 프로그램은 인터넷에 연결하지 않으며, 영상과 분석 결과를 외부로 보내지 않습니다.

C# WPF (.NET 10)로 작성된 Windows 데스크톱 미디어 분석 애플리케이션입니다.
표준 영상, 다채널 블랙박스, CCTV 전용 포맷, 충격으로 인덱스가 파손된 AVI까지
**읽기 전용 원본 보존** 원칙으로 열람·분석할 수 있습니다.

## 화면으로 보는 사용법

### 영상 열기와 프레임 탐색

![익명화된 도로 영상이 열린 앱에서 타임라인과 프레임 이동 버튼이 보이는 화면](docs/readme-images/playback.jpg)

**열기**(`Ctrl+O`)를 누르거나 영상을 앱 창에 끌어다 놓으세요. `Space`로 재생과 일시정지를 전환하고, 일시정지 상태에서 `,` / `.` 키로 한 프레임씩 이동할 수 있습니다. 화면을 확대하려면 영상 위에서 마우스 휠을 돌리세요.

### 영상 보정

![오른쪽 영상 보정 패널에 회전·반전, 판독 프리셋, 밝기·대비·채도 조절이 표시된 화면](docs/readme-images/video-adjustments.jpg)

**영상 보정**(`Ctrl+K`)을 열어 밝기·대비·채도를 조절하거나, 화면에 맞춰 **야간 증폭**, **역광 억제**, **번호판 고대비**를 선택하세요. **색상 보정 전 보기**로 적용 전 화면을 확인할 수 있습니다.

### AI 번호판 읽기

![공개 번호판 견본을 분석한 뒤 오른쪽 패널에 판독 후보가 표시된 화면](docs/readme-images/plate-reading.jpg)

번호판이 가장 선명한 프레임에서 **번호판 읽기**(`Ctrl+L`)를 누르세요. 오른쪽 패널에 표시된 후보를 영상과 대조하세요. 후보가 불분명하면 **상세 판독**을 눌러 다시 살펴볼 수 있습니다.

### 캡처와 구간 저장

현재 장면은 **프레임 캡처**(`Ctrl+S`)로 저장하세요. 짧은 클립이 필요하면 시작점에서 **A 설정**, 끝점에서 **B 설정**을 누른 다음 **구간 저장**(`Ctrl+Shift+S`)으로 MP4를 만드세요.

화면 예시에 사용한 샘플은 SamaAI의 익명화된 도로 프레임을 MP4로 변환한 영상과 공개 반사필름 번호판 견본입니다. [도로 프레임 출처](https://huggingface.co/datasets/SamaAI/sama-drives-california) · [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) · [번호판 견본 출처](https://commons.wikimedia.org/wiki/File:Republic_of_Korea_euro_license_plate.jpg)

---

## 1. 주요 기능

### 다채널 동시 보기 (NEW)
- 파일 안에 비디오 스트림이 2개 이상이면 **모든 스트림을 한 화면에 동시에** 표시합니다.
- 전방/후방/좌측/우측 측방 등 4채널 이상도 Uniform Grid로 자동 배치합니다.
- 각 타일은 독립적으로 휠 확대/드래그 이동이 가능하며, `선택` 버튼으로 활성 채널을
  지정하면 프레임 캡처·키프레임 탐색·색상 조절이 해당 채널 기준으로 동작합니다.
- 재생/일시정지/탐색/배속은 모든 채널에 동기화됩니다.

### 3단계 하이브리드 멀티 엔진
| 단계 | 구성 | 역할 |
|---|---|---|
| Stage 0 | `ProprietaryFormatProcessor` + `NalUnitCarver` | Magic Bytes/확장자 판별, DHAV/Raw H.264·HEVC 고속 리먹싱, TAT/JDR NAL 카빙, MD5·SHA-256 |
| Stage 1 | `IMediaPlayerEngine` | UI가 엔진에 종속되지 않는 공통 재생 계약 |
| Stage 2 | `MediaEngineRouter` | 표준 파일은 Flyleaf(FFmpeg) 정밀 엔진, 손상/특수 파일은 VLC 엔진, 실패 시 자동 폴백, 위치 유지 수동 전환 |

- **Engine A**: FlyleafLib + FFmpeg 9 GPL shared (D3D11VA/DXVA2 하드웨어 디코딩, D3D11 렌더러)
- **Engine B**: LibVLCSharp + LibVLC 3.0.24 (전체 플러그인). `--avi-index=2`,
  `--avcodec-hw=any`, `--no-osd`, `--no-plugins-cache` 기본 주입으로 손상 AVI와
  오프라인 PC에서도 안정적으로 동작합니다.
- 두 엔진 모두 **프레임 단위 이동**, **키프레임 이동**, **1~5초 탐색**, **0.1~4.0배속**을 지원합니다.

### 대용량 영상 탐색 안정화
- **정상 MP4/MOV/MKV 컨테이너를 raw H.264로 오인하던 probe 오탐을 수정**했습니다.
  (파일 헤더 내부의 `00 00 01` 우연한 바이트를 NAL로 판단하던 문제)
- 타임라인 드래그/키 연속 입력은 **75ms 코얼레싱**으로 묶어 디코더에 중복 Seek가 몰리지 않게 했습니다.
- 재생 중에는 **키프레임 기반 빠른 Seek**, 일시정지 상태에서는 **프레임 정확 Seek**를 사용합니다.
- 엔진 Seek 예외를 격리해 한 채널/한 파일의 실패가 앱 전체 중단으로 번지지 않게 했습니다.
- 키프레임 인덱싱은 `-skip_frame nokey`로 키프레임만 읽어 대용량 파일의 초기 부하를 줄였습니다.

### 최근 파일 빠른 열기
- 파일 메뉴의 **최근 파일** 하위 메뉴에서 최근 10개를 바로 엽니다.
- 시작 화면(영상 없음)에도 최근 파일 목록이 표시됩니다.
- `Ctrl+Shift+O`로 가장 최근 영상을 즉시 엽니다.
- 파일이 사라진 항목은 자동으로 목록에서 제거됩니다.

### 분석·캡처
- 프레임/키프레임 단위 정밀 탐색, `Frame: 1,420 / 9,000 [I-Frame]` 실시간 표시
- 원본 해상도 전체 프레임 캡처 + 현재 확대 영역 캡처(PNG/JPG/BMP)
- 파일명 자동 규칙: `원본파일명_HHmmss_fff_F프레임_채널명.png`
- MD5/SHA-256 병렬 계산, MediaInfo + FFprobe 기반 상세 메타데이터, PDF/텍스트 저장

### 번호판 감지와 타임라인
- 번호판을 분석한 시점에 타임라인 마커를 표시합니다. 마커를 클릭하면 해당 채널과 시점으로 이동합니다.
- 번호판 감지, 한국어 OCR, 번호판 이미지 보정은 PC에서 오프라인으로 실행합니다.

### A-B 구간 반복 및 구간 저장 (NEW)
- `A 설정` → `B 설정` → `A-B 반복`으로 지정 구간을 무한 반복합니다.
- `구간 저장`으로 A-B 구간을 **무손실 스트림 복사**로 MP4 저장합니다.
  컨테이너가 허용하지 않으면 NVENC → Intel QSV → x264 순으로 자동 재인코딩합니다.

### 실시간 색상 조절 (NEW)
- 밝기·대비·채도·색조·감마 슬라이더를 재생 중 즉시 적용합니다.
- VLC 엔진은 5개 항목 모두 지원하며, Flyleaf 엔진은 GPU 필터로 밝기/대비/채도/색조를
  적용합니다(감마는 VLC 전용).

### 토스트 알림 (NEW)
- 저장/캡처/오류/구간 설정 등은 `MessageBox` 대신 화면 우측 하단의
  비차단 토스트로 표시됩니다.

### 오프라인 우선
- 실행 중 네트워크를 **전혀 사용하지 않습니다.** 모든 코덱·엔진·폰트·SBOM PDF가 로컬에 있습니다.
- 설치 파일에 **VC++ 재배포 패키지와 Self-contained .NET 10 오프라인 런타임**을
  내장하고, PC에 VC++ 런타임이 없거나 내장본보다 오래됐을 때만 자동 설치합니다.

### 다국어 및 접근성
- 한국어(기본) / English 실시간 전환 (`DynamicResource` 기반, 재시작 불필요)
- **KRDS(대한민국 정부 디자인 시스템) 표준형 스타일** 준수
  - Government Blue `#256EF4`, Gray 캔버스/서피스, KRDS 시맨틱 컬러
  - **Pretendard GOV** 서체를 OTF로 오프라인 임베드 (Regular/Bold, 단독 SIL OFL-1.1 적용)
  - 6px 라디얼 버튼, 8px 카드, 40/44px 터치 타깃, 명확한 포커스 링
  - WCAG 2.1 AA 대비를 고려한 텍스트/서피스 조합
- Material Design 기반 컨트롤 위에 KRDS 컴포넌트 토큰을 매핑한 **라이트/다크 테마**
- 앱바의 🌙/☀ 버튼 또는 `Ctrl+D`로 즉시 전환, 설정은 다음 실행에도 유지
- FHD/QHD/UHD 및 125~200% DPI에서 반응형 레이아웃

---

## 2. 지원 포맷

**표준**: `.mp4 .m4v .avi .mkv .mov .wmv .asf .ts .tp .flv .webm .mpg .mpeg .vob .3gp .3g2 .ogv .mts .m2ts .mxf .dv`

**블랙박스/CCTV 전용**: `.tat .jdr .dav .sdv .drv .sec .bvf .264 .h264 .265 .h265 .hevc`

- DHAV(`.dav`), Raw H.264/H.265는 FFmpeg 강제 디먹싱 + `-c:v copy`로 1~2초 내 리먹싱
- `.tat`, `.jdr` 및 심하게 손상된 파일은 `FileStream` + `Span<byte>` 스트리밍 NAL 스캔으로
  SPS/PPS/IDR/VCL을 카빙한 뒤 MP4로 무손실 결합
- SPS 파라미터가 다른 인터리브 채널은 최대 4채널까지 분리 추출

---

## 3. 빠른 시작

### 요구 사항
- Windows 11 또는 .NET 10 지원 목록에 있는 Windows 10 LTSC/Enterprise 에디션. [Microsoft 지원 OS 목록](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
- 설치 프로그램의 최소 빌드는 1607(Build 14393)입니다. 1803과 20H2에서 수정된 .NET 10 배포본의 실기 검증이 남아 있습니다. 1903 미만에서는 AI 기능이
  GPU/NPU 가속 없이 CPU로 동작합니다. 자세한 내용과 탐색 진단: [docs/WINDOWS10.md](docs/WINDOWS10.md)
- .NET 10 런타임 (앱에 포함, 별도 설치 불필요)
- VC++ 2015-2022 재배포 패키지 (없거나 오래됐으면 설치 파일이 자동 설치)
- 빌드 PC는 `global.json`에 고정된 .NET SDK 10.0.402와 Inno Setup 6이 필요합니다. Inno Setup은 설치 파일 생성에 사용합니다.

### 의존성 파일 받기 (저장소를 처음 받은 뒤 1회)

이 저장소에는 **소스코드, 빌드 스크립트, 공개 테스트 자료**가 들어 있습니다. FFmpeg, LibVLC, MediaInfo DLL과 AI 모델(ONNX),
VC++ 재배포 패키지 같은 외부 바이너리는 용량과 라이선스 문제로 Git에 넣지 않고,
아래 스크립트가 각 원 배포처에서 직접 받아 `third_party/`에 넣습니다.

```powershell
git clone <저장소 주소>
cd <저장소 폴더>

# 빌드·실행에 필요한 DLL/모델/설치 구성요소 받기 (약 300MB)
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1

# (선택) 인터넷이 없는 PC에서 빌드할 때 필요한 NuGet 패키지까지 받기 (추가 약 650MB)
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1 -IncludeNuGet

# 이미 받아 둔 파일만 검사 (다운로드 없음)
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1 -VerifyOnly
```

| 받는 파일 | 위치 | 배포처 | 라이선스 |
|---|---|---|---|
| FFmpeg n9.0.2 (x64), n6.0 (x86) GPL shared | `third_party/native/{x64,x86}/ffmpeg` | BtbN / sudo-nautilus FFmpeg-Builds (GitHub, 날짜 고정 빌드) | GPL-3.0 |
| LibVLC 3.0.24 + 플러그인 | `third_party/native/{x64,x86}/libvlc` | nuget.org `VideoLAN.LibVLC.Windows` | LGPL-2.1 |
| MediaInfoLib 26.10 | `third_party/native/{x64,x86}/mediainfo` | nuget.org `MediaInfo.Core.Native` | BSD-2-Clause |
| AI 모델 6종 (번호판·OCR·초해상도·도로 객체·얼굴) | `third_party/native/models` | GitHub / Hugging Face 원 저자 배포본 | MIT / Apache-2.0 / BSD-3 |
| VC++ 재배포 패키지 x64/x86 | `third_party/installer` | Microsoft (aka.ms) | Microsoft 재배포 라이선스 |
| NuGet 패키지 44개 (`-IncludeNuGet`, .NET 10 대상·런타임 팩 포함) | `third_party/nuget` | nuget.org | 각 패키지 라이선스 |

- 받은 파일은 모두 `build/dependencies.lock.json`에 기록된 **SHA-256 해시와 대조**합니다.
  값이 다르면 빌드를 멈춥니다. VC++ 재배포 패키지만은 Microsoft가 같은 주소에서
  새 버전으로 바꾸기 때문에 다를 때 경고만 합니다.
- 이미 있는 파일은 다시 받지 않습니다. 새로 받으려면 `-Force`를 붙이세요.
- Microsoft DirectML 패키지(`microsoft.ai.directml`)는 독점 DLL이 들어 있어 이 저장소와
  설치 파일 어디에도 재배포하지 않습니다. 빌드할 때는 nuget.org에서 받고,
  실행할 때는 Windows에 기본 포함된 DirectML을 씁니다.
- 관리자용: 의존성 버전을 올린 뒤에는 `-UpdateLock`으로 해시 목록을 다시 만드세요.

### 실행 파일 빌드
```powershell
# 전체 릴리스 (x64 + x86 + SBOM + PDF + 통합 설치 파일)
powershell -ExecutionPolicy Bypass -File .\build\Build-Release.ps1 -Version 1.0.0

# 네트워크가 없는 빌드 PC (먼저 온라인 PC에서 Get-Dependencies.ps1 -IncludeNuGet 후 폴더째 복사)
powershell -ExecutionPolicy Bypass -File .\build\Build-Release.ps1 -Offline -Version 1.0.0

# 설치 파일 없이 앱/SBOM만
powershell -ExecutionPolicy Bypass -File .\build\Build-Release.ps1 -SkipInstaller
```

- 오프라인 빌드 PC에는 .NET SDK **10.0.402**를 설치하세요. 잠금 파일의 .NET 10 팩(10.0.13)은 이 SDK 기준입니다.
  `global.json`은 온라인 빌드와 오프라인 빌드에 같은 SDK를 선택합니다.

### 산출물
```
artifacts/
├─ publish/x64/                  FreedomToVideo.exe + x64 네이티브
├─ publish/x86/                  FreedomToVideo.exe + x86 네이티브
├─ sbom/sbom.json                CycloneDX 1.5 JSON
├─ sbom/sbom.xml                 CycloneDX 1.5 XML
├─ sbom/SBOM_Report_영상에자유를.pdf
├─ installer/FreedomToVideo_Setup.exe
├─ installer/FreedomToVideo_Test_x64.exe
└─ SHA256SUMS.txt
```

### 통합 설치 파일
`FreedomToVideo_Setup.exe` 하나로:
- **64비트 OS** → x64 바이너리 + x64 VLC/FFmpeg/MediaInfo
- **32비트 OS** → x86 바이너리 + x86 VLC/FFmpeg/MediaInfo
- VC++ 및 Self-contained .NET 10 오프라인 런타임 내장 (필요 시 VC++ 자동 설치)
- 설치 중 외부 다운로드 없음
- 설치 경로: `C:\Program Files\FreedomToVideo` (영문 고정)
  - 기존 한글 경로 설치본이 있으면 새 영문 경로로 설치됩니다.
- **Windows 기본 앱 연결**: 설치 시 `.mp4`, `.mkv`, `.avi`, `.mov`, `.wmv`,
  `.webm`, `.ts`, `.h264`, `.hevc`, `.tat`, `.jdr`, `.dav`, `.sdv`, `.drv`,
  `.sec`, `.bvf` 등을 **Open with / Default Apps**에 등록합니다.
  - Windows 10/11은 기본 앱을 자동으로 독점 지정하지 않으므로,
    **설정 → 앱 → 기본 앱**에서 `Freedom to Video`를 선택하면 됩니다.
  - 등록은 설치 마법사의 `파일 연결` 작업을 체크한 경우에만 적용됩니다.

> 설치 파일은 308MB 내외이며, x86/x64 Self-contained 앱과 경량 VLC 플러그인, 두 아키텍처의
> FFmpeg, MediaInfo, 오프라인 AI 모델, VC++ 오프라인 설치 파일을 모두 포함합니다.

---

## 4. 키보드 단축키

| 기능 | 단축키 |
|---|---|
| 열기 | `Ctrl+O` |
| 가장 최근 영상 열기 | `Ctrl+Shift+O` |
| 재생/일시정지 / 정지 | `Space` 또는 `K` / `S` |
| 느리게 / 빠르게 | `J` / `L` |
| 음소거 / 음량 | `M` / `↑`·`↓` |
| 이전/다음 프레임 | `,` 또는 `E` / `.` 또는 `F` |
| 이전/다음 키프레임 | `Shift+←` / `Shift+→` |
| ±1~5초 | `1`~`5` / `Shift+1`~`Shift+5` 또는 `Alt+1`~`Alt+5` |
| 기본 이동 단위만큼 이동 | `←` / `→` (콤보박스에서 1~5초 선택) |
| 10초 이동 / 처음·끝 | `PageUp` / `PageDown` · `Home` / `End` |
| 줌 초기화 | `0` |
| A-B 구간 드래그 선택 | 타임라인에서 `Shift`+마우스 드래그 |
| 타임라인 휠 이동 | 타임라인 위에서 마우스 휠 |
| 프레임 캡처 | `C` 또는 `Ctrl+S` |
| A 지점 설정 / B 지점 설정 / A-B 반복 | `A` 또는 `[` / `B` 또는 `]` / `R` 또는 `\` |
| 구간 저장 | `Ctrl+Shift+S` |
| 채널 선택 / 채널 순환 | `Ctrl+1`~`Ctrl+4` / `Ctrl+←`·`Ctrl+→` |
| 색상 조절 팝업 | `Ctrl+K` |
| 메타데이터 창 | `Ctrl+M` |
| 엔진 전환 | `Ctrl+E` |
| 전체 화면 | `F11` |
| 라이트/다크 모드 | `Ctrl+D` |
| 단축키 도움말 | `F1` |
| 전체 화면 종료 / 2분할 해제 | `Esc` |

앱 실행 중 **`F1`** 을 누르면 동일한 단축키 목록을 KRDS 모달로 확인할 수 있습니다.

---

## 5. 테스트 자동화

탐색·A-B·±5초 이동을 UI Automation으로 반복 검증할 수 있습니다.

```powershell
powershell -ExecutionPolicy Bypass -File .\build\Test-SeekAutomation.ps1 `
  -VideoPath "C:\path\to\video.mp4"
```

- 대상 영상은 읽기 전용으로만 열립니다.
- 실제 앱을 실행해 타임라인 10/50/90%, 재생 중 300초, ±5초, A-B 반복을 검사합니다.
- 실패 시 종료 코드 `1`, 로그 경로와 함께 결과를 출력합니다.
- 탐색 자동화 재현: [build/Test-SeekAutomation.ps1](build/Test-SeekAutomation.ps1)

## 6. 프로젝트 구조

```
FreedomToVideo.sln
src/
  FreedomToVideo.App/               WPF 애플리케이션 (net10.0-windows)
    Controls/ZoomPanVideoContainer.cs
    Engines/                        IMediaPlayerEngine, Flyleaf/VLC 엔진, 라우터
    Media/                          NAL 카빙, FFmpeg/FFprobe, 해시, 포맷 전처리
    Models/                         메타데이터, 색상 조절, 캡처 모델
    Resources/                      Strings.ko-KR.xaml, Strings.en-US.xaml
    Services/                       언어/설정/토스트/PDF/네이티브 부트스트랩
    Themes/KrdsTheme.xaml           KRDS 라이트 토큰 + Material Design 브리지 스타일
    Themes/KrdsDarkColors.xaml      KRDS 다크 토큰 오버라이드
    Assets/Fonts/                   Pretendard GOV OTF (오프라인 임베드)
    ViewModels/                     Main/Channel/Metadata VM
    Views/                          MainWindow, AboutWindow, MetadataWindow, PreprocessWindow, ToastWindow
  FreedomToVideo.SbomTool/          CycloneDX 1.5 JSON/XML + PDF 생성기
build/
  Build-Release.ps1                 원클릭 릴리스
  Get-Dependencies.ps1              외부 DLL/모델/NuGet 다운로드 + SHA-256 검증 (클론 후 1회)
  dependencies.lock.json            의존성 파일 해시 목록
  Prepare-Native.ps1                네이티브 페이로드 다운로드·정리 (Get-Dependencies가 호출)
  Installer.iss                     Inno Setup 6 통합 설치 스크립트
  Test-SeekAutomation.ps1           UI Automation 기반 탐색/A-B 회귀 테스트
  native-dependencies.json          네이티브 SBOM 구성요소
  NuGet.Offline.config              오프라인 NuGet 소스
third_party/                        (Git 제외 — Get-Dependencies.ps1로 받음)
  native/{x64,x86}/                 FFmpeg, LibVLC, MediaInfo
  native/models/                    AI 모델 (ONNX)
  installer/                        VC++ 재배포 설치 파일
  nuget/                            오프라인 NuGet 패키지 (-IncludeNuGet)
artifacts/                          빌드 산출물
.tools/                             (선택) 오프라인 Inno Setup 6 / CycloneDX CLI
docs/                               아키텍처, 인터페이스 및 Windows 호환성
```

---

## 7. 아키텍처 요약

자세한 내용은 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)를 참고하세요.

```
파일 열기
  │
  ├─ Stage 0: Probe(Magic/Extension)
  │    ├─ Raw/DHAV → FFmpeg 고속 무손실 리먹싱
  │    ├─ TAT/JDR/손상 → NAL 카빙 → MP4 결합
  │    └─ MD5/SHA-256 + MediaInfo/FFprobe 메타데이터
  │
  ├─ Stage 2 Router
  │    ├─ Engine A (Flyleaf/FFmpeg, GPU 디코딩)
  │    └─ Engine B (LibVLC, 손상 복구) ← 실패 시 자동 폴백
  │
  ├─ ChannelGrid: 모든 비디오 스트림을 개별 엔진으로 동시 표시
  ├─ ZoomPanVideoContainer: 휠 커서 중심 1.0x~15.0x + 드래그 팬
  ├─ A-B 반복 / 구간 저장 / 색상 조절 / 캡처 / 토스트
  └─ SBOM PDF + 메타데이터 PDF (오프라인 폰트)
```

### 원본 무결성
- 모든 파일은 `FileAccess.Read`, `FileShare.Read`로만 엽니다.
- 전처리 결과는 `%LOCALAPPDATA%\FreedomToVideo\Cache`에만 생성됩니다.
- MD5/SHA-256은 비동기 단일 패스로 계산됩니다.

### 로그
- 기본 로그 위치: **설치 폴더 아래 `logs\freedomtovideo.log`**
  - 예: `C:\Program Files\FreedomToVideo\logs\freedomtovideo.log`
- 설치 프로그램이 `logs` 폴더에만 일반 사용자 Modify 권한을 부여합니다.
  (Program Files 본체는 쓰기 불가 상태 유지)
- 설치 폴더에 쓸 수 없는 포터블/읽기 전용 환경에서는 자동으로
  `%LOCALAPPDATA%\FreedomToVideo\Logs`로 폴백합니다.
- 5MB 초과 시 `freedomtovideo.log.old`로 롤오버합니다.
- 앱에서 **도움말 → 로그 폴더 열기** 또는 About 창의 버튼으로 바로 열 수 있습니다.
- 로그에는 실행 환경, 파일 경로, 엔진/코덱 오류, 처리 단계가 기록되며
  영상 프레임이나 원본 파일 내용은 기록하지 않습니다.
- **설치 중 오류**: Inno Setup `SetupLogging=yes`로
  `%TEMP%\Setup Log YYYY-MM-DD #NN.txt`에 기록됩니다.
  (UAC 거부/설치 파일 실행 전 단계는 Windows 이벤트 뷰어에서 확인)
- 앱이 시작조차 못 하는 경우: `%LOCALAPPDATA%\FreedomToVideo\Logs` 폴백 로그와
  `이벤트 뷰어 → Windows 로그 → 응용 프로그램`의 `Application Error`/`.NET Runtime`을 확인합니다.
- 로그는 현재 파일 + `.old` 1개만 유지되므로, 오류 재현 직후 **도움말 → 로그 폴더 열기**로
  복사해 두는 것이 좋습니다.

### 하드웨어 가속
- **Flyleaf**: `VideoAcceleration=true` → D3D11VA/DXVA2 디코딩, D3D11 렌더러
- **VLC**: `EnableHardwareDecoding=true` + `--avcodec-hw=any`
- **구간 재인코딩(폴백)**: NVENC(`h264_nvenc`) → QSV(`h264_qsv`) → x264
- 상태 표시줄에 현재 엔진의 가속 정보를 표시합니다.

**AI 추론 가속**은 앱 정보의 **AI 하드웨어 가속**에서 설정합니다. x64의 자동 모드는
호환 NPU가 감지되면 DirectML로 먼저 시도하고, 초기화에 실패하거나 사용할 NPU가 없으면
GPU와 CPU 순으로 시도합니다. GPU 우선과 CPU 전용 모드도 선택할 수 있습니다.
NPU 사용에는 Windows에서 감지되는 DirectML 호환 장치와 드라이버가 필요합니다.

---

## 8. 오프라인 보장

- 앱/엔진/SBOM 생성기는 네트워크 API를 호출하지 않습니다.
- About 창의 이메일 링크는 사용자가 클릭할 때만 기본 메일 앱을 엽니다.
- 설치 파일은 VC++/.NET 오프라인 설치 파일을 내장합니다.
- 오프라인 빌드: `-Offline`은 `third_party/native`, `third_party/nuget`,
  `third_party/installer`만 사용하며, 누락 시 즉시 실패합니다.
  이 폴더들은 온라인 PC에서 `Get-Dependencies.ps1 -IncludeNuGet`으로 채운 뒤 복사하면 됩니다.
- 빌드 산출물에는 SBOM PDF가 앱 폴더에 포함되어 `[📄 SBOM(PDF) 열람]`으로 바로 열립니다.

---

## 9. 라이선스 및 크레딧

- **본 소프트웨어**: GNU General Public License v3.0 (GPL-3.0). 전문은 [`LICENSE`](LICENSE).
- **제작자**: **김현우** (개인 프로젝트)
- **이메일**: npr05324@police.go.kr
- FFmpeg(GPL), LibVLC(LGPL-2.1+), FlyleafLib(LGPL-3.0+), MediaInfo(BSD-2),
  MaterialDesignInXAML(MIT), PDFsharp(MIT) 등을 사용합니다.
  전체 고지는 [`src/FreedomToVideo.App/licenses/THIRD-PARTY-NOTICES.md`](src/FreedomToVideo.App/licenses/THIRD-PARTY-NOTICES.md)를 참고하세요.

GPL-3.0 제6조에 따라 전체 소스코드와 빌드/패키징 스크립트를 함께 제공합니다.

---

## 10. 알려진 제한

- **x86의 Engine A**: Flyleaf 3.11은 FFmpeg 9(avcodec-63) ABI를 요구하지만 공개된
  Windows 32비트 FFmpeg 9 빌드가 없습니다. 따라서 x86 빌드에서는 정밀 엔진을 자동으로
  비활성화하고 VLC 엔진으로 재생합니다. x86용 FFmpeg 6은 리먹싱/카빙/FFprobe에 사용합니다.
- **Flyleaf 감마**: Flyleaf GPU 필터는 밝기/대비/채도/색조를 지원하며 감마는 VLC 엔진에서만
  적용됩니다.
- **A-B 구간 저장**: 스트림 복사 모드에서는 시작 지점이 가장 가까운 키프레임일 수 있습니다.
  정확한 컷이 필요하면 재인코딩 폴백이 자동으로 사용됩니다.
- **TAT/JDR 채널 분리**: SPS 파라미터가 동일한 인터리브 채널은 NAL 휴리스틱으로 완벽히
  분리되지 않을 수 있습니다. 이 경우 VLC 엔진으로 원본을 직접 재생합니다.

---

## 11. 테스트

테스트에 필요한 네이티브 런타임과 오프라인 NuGet 패키지를 준비한 뒤 실행합니다.

```powershell
.\build\Get-Dependencies.ps1 -IncludeNuGet
.\build\Test-ForensicSuite.ps1 -Arch x64
.\build\Test-KoreanPlates.ps1 -Arch x64
```

번호판 기본 테스트는 정부 기관의 공개 견본을 사용합니다. 별도 데이터셋은
`manifest.json`과 `images/`를 갖춘 로컬 폴더를 `-DatasetDir`로 지정할 수 있습니다.
실제 번호판·얼굴이 포함된 원본, 분석 결과, 로그는 저장소 밖에 보관하세요.

## 12. GitHub Actions

- `main` 푸시와 `main` 대상 Pull Request에서 Windows 빌드, 영상 분석 회귀 테스트, 한국 번호판 벤치마크를 실행합니다. `README.md`나 `docs/`만 바꾼 경우에는 실행하지 않습니다.
- **Actions → Windows CI and delivery → Run workflow**에서 설치 패키지 생성을 시험할 수 있습니다. 결과는 실행 화면의 **Artifacts**에 14일간 보관합니다.
- `v1.2.3` 형식의 버전 태그를 푸시하면 같은 테스트를 통과한 뒤 x64/x86 통합 EXE, x64 테스트 EXE, 아키텍처별 SBOM과 SHA-256 체크섬을 GitHub Releases 초안에 첨부합니다. 초안을 게시하면 README의 다운로드 링크에서 받을 수 있습니다.

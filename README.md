# 영상에 자유를 (Freedom to Video)

[![Windows CI/CD 빌드 상태](https://github.com/npr05324/FreedomToVideo/actions/workflows/windows.yml/badge.svg?branch=main&event=push)](https://github.com/npr05324/FreedomToVideo/actions/workflows/windows.yml?query=branch%3Amain+event%3Apush)
[릴리스](https://github.com/npr05324/FreedomToVideo/releases) · [버전 태그](https://github.com/npr05324/FreedomToVideo/tags)

## 다운로드

| 파일 | 다운로드 |
|---|---|
| 정식 오프라인 설치 파일 (64비트, x64) | [EXE](https://github.com/npr05324/FreedomToVideo/releases/latest/download/FreedomToVideo_Setup.exe) |
| 테스트 오프라인 설치 파일 (64비트, x64) | [EXE](https://github.com/npr05324/FreedomToVideo/releases/latest/download/FreedomToVideo_Test_x64.exe) |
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
> - 번호판 판독, 얼굴 감지·블러, 12대 중과실 자동 검토 후보, 위변조 참고 분석, 큰 소리 지점 표시 등 모든 분석 결과는 **참고용**입니다. 정확성을 보증하지 않으며, 증거 판단은 원본 영상과 전문가 검토로 하시기 바랍니다 (GPL-3.0 제15·16조, 무보증).
> - 타인이 촬영된 영상을 처리·공유할 때의 개인정보 보호 책임은 사용자에게 있습니다. 공유 전에는 얼굴·번호판 가림 기능을 활용하세요.
> - 프로그램은 인터넷에 연결하지 않으며, 영상과 분석 결과를 외부로 보내지 않습니다.

C# WPF (.NET 10)로 작성된 Windows 데스크톱 미디어 분석 애플리케이션입니다.
표준 영상, 다채널 블랙박스, CCTV 전용 포맷, 충격으로 인덱스가 파손된 AVI까지
**읽기 전용 원본 보존** 원칙으로 열람·분석할 수 있습니다.

## 시연 영상

[![영상에 자유를 시연 영상](docs/readme-images/playback.jpg)](docs/freedom-to-video-demo.mp4)

[시연 영상 (MP4)](docs/freedom-to-video-demo.mp4)

## 화면으로 보는 사용법

### 영상 열기 전 타임라인 AI 분석 안내

![영상을 열기 전 예상 소요 시간과 12대 중과실 분석 범위를 안내하고 분석 후 열기 또는 바로 열기를 선택하는 화면](docs/readme-images/analysis-prompt.jpg)

영상(2초 이상)을 열면 먼저 길이·해상도·하드웨어 가속 상태와 **예상 소요 시간**을 안내합니다. **분석 후 영상 열기**를 선택하면 12대 중과실·충격 의심 구간과 큰 소리 지점을 먼저 스캔한 뒤 타임라인에 표시된 상태로 플레이어가 열립니다. 바로 재생하려면 **분석 없이 바로 열기**를 누르고, 필요할 때 왼쪽 패널의 **타임라인 분석**으로 언제든 다시 실행할 수 있습니다. (무인 자동화 실행 시 `--no-analysis-prompt` 또는 `FTV_SKIP_ANALYSIS_PROMPT=1`로 안내 창을 생략할 수 있습니다.)

### 멀티트랙 타임라인과 위반 의심 구간 검토

![에디터형 멀티트랙 타임라인, 왼쪽 검토할 구간 패널, 상단 메뉴와 도로 영상이 함께 표시된 메인 화면](docs/readme-images/playback.jpg)

상단 앱바에서 **열기**(`Ctrl+O`)를 누르거나 파일을 창에 끌어다 놓으세요. `Space`로 재생과 일시정지를 전환하고, 일시정지 상태에서 `,` / `.` 키로 한 프레임씩 이동할 수 있습니다.

- **왼쪽 탐색 패널**: **큰 소리** · **북마크** · **검토할 구간** 탭으로 의심 구간을 바로 찾아갑니다. 겹치는 후보도 유형 필터와 이전/다음 버튼으로 빠짐없이 확인할 수 있습니다.
- **멀티트랙 타임라인**: **마커**(북마크·큰 소리) · **AI 의심**(구간 막대 및 기준 시점) · **속도** · **번호판** · **영상** 썸네일 · **소리** 파형 트랙을 한눈에 보고 `Ctrl+휠` 또는 `+` / `-`로 확대, `Z`로 전체 보기를 전환합니다.

### 12대 중과실 전문 분석 워크벤치

![전문 분석 워크벤치에서 AI가 자동 지정한 신호등 영역과 정지선 기준선, 12대 중과실 프리셋이 표시된 화면](docs/readme-images/ai-review-workbench.jpg)

검토할 구간을 선택한 뒤 **상세 검토**를 누르거나 `Ctrl+F`를 누르면 **전문 분석 (참고용)** 창이 열립니다. AI가 찾은 신호등·정지선·중앙선·횡단보도·보도 경계·개문 차량·적재불량 영역과 기준선이 자동으로 채워져 바로 검증할 수 있습니다.

- **6개 분석 탭**: `1. 위반 보조`(12대 중과실 보조 및 깜빡이·제동등) · `2. 속도·거리 계측`(4점 호모그래피 항공뷰 변환) · `3. 음향 분석` · `4. 무결성 점검`(AI 위변조·프레임 이상 참고 분석) · `5. 가림 처리`(얼굴·번호판 블러 반출) · `6. 참고자료 PDF` 내보내기

### 영상 보정

![오른쪽 영상 보정 패널에 회전·반전, 판독 프리셋, 밝기·대비·채도 조절이 표시된 화면](docs/readme-images/video-adjustments.jpg)

**영상 보정**(`Ctrl+K`)을 열어 밝기·대비·채도를 조절하거나, 화면에 맞춰 **야간 증폭**, **역광 억제**, **번호판 고대비**를 선택하세요. **색상 보정 전 보기**와 `90° 회전` · `좌우/상하 반전`을 지원합니다.

### AI 번호판 읽기

![공개 반사필름 번호판 견본을 분석한 뒤 타임라인 번호판 마커와 오른쪽 패널 후보가 표시된 화면](docs/readme-images/plate-reading.jpg)

번호판이 가장 선명한 프레임에서 **번호판 읽기**(`Ctrl+L`)를 누르세요. PC 오프라인 AI로 번호판을 탐지·판독해 타임라인 **번호판** 트랙에 녹색 마커를 남기고 오른쪽 패널에 후보를 표시합니다. 불분명한 경우 **상세 판독**으로 초해상도(Real-ESRGAN)·다중 프레임 복원을 적용할 수 있습니다.

### 캡처와 구간 저장

현재 장면은 **프레임 캡처**(`C` 또는 `Ctrl+S`)로 원본 해상도 PNG/JPG/BMP 저장하거나 `Ctrl+C`로 클립보드에 복사할 수 있습니다. 짧은 클립이 필요하면 시작점에서 **A 설정**(`A`), 끝점에서 **B 설정**(`B`)을 누른 다음 **구간 저장**(`Ctrl+Shift+S`)으로 MP4를 만드세요.

화면 예시에 사용한 샘플은 SamaAI의 익명화된 도로 프레임을 MP4로 변환한 공개 영상과 공개 반사필름 번호판 견본(`123가 4568`)입니다(타임라인 검토 화면의 위반 의심 후보와 워크벤치 영역은 공개 샘플 위에 시연용으로 구성한 예시입니다). [도로 프레임 출처](https://huggingface.co/datasets/SamaAI/sama-drives-california) · [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) · [번호판 견본 출처](https://commons.wikimedia.org/wiki/File:Republic_of_Korea_euro_license_plate.jpg)

---

## 1. 주요 기능

### 사전 타임라인 AI 분석 및 12대 중과실 자동 검토
- **열기 전 분석 선택**: 영상을 열기 전에 길이·프레임·가속기 기준으로 예상 소요 시간을 계산해 보여 주며, **분석 후 영상 열기** / **분석 없이 바로 열기**를 고를 수 있습니다.
- **시각 분석 가능한 12대 중과실 자동 탐색**:
  - **직접 탐지(10종)**: 신호위반, 중앙선 침범, 속도위반(+20km/h 참고), 앞지르기·끼어들기 위반, 철길건널목 통과 위반, 횡단보도 보행자 보호의무 위반, 보도 침범, 개문 발차(승객 추락방지), 어린이보호구역 안전운전의무 위반, 화물 적재불량·낙하물
  - **촬영 차량·다른 차량 양방향 검토**: 신호위반(적색 정지 중 앞차 진행 포함)·중앙선 침범·실선 진로변경·철길건널목·보도 침범은 촬영 차량과 다른 차량을 구분해 표시하고, 어린이보호구역은 과속과 **보행자 근접 무감속 통과**를 각각 후보로 올립니다.
  - **영상 속 개체 검색(자동완성)**: 타임라인 분석이 이미 찾아낸 차량(종류·색상)·보행자·신호·횡단보도·정지선·표지(제한속도 숫자)·낙하물 등을 검토 패널 상단 검색창에서 한국어/영어로 찾습니다. 입력 중인 한글(예: `트러`)과 초성(`ㅌㄹ`), `빨간 트럭`·`red truck`·`제한속도 50` 같은 조합을 지원하며, 이 영상에 실제로 나온 개체만 `라벨 · N회 · 처음 시각`으로 제안합니다. 선택하면 등장 구간 목록과 타임라인 표시가 나타나고 ◀/▶로 이동합니다. 추가 AI 모델 없이 동작해 저사양 PC에서도 쓸 수 있습니다.
  - **간접 참고(1종) 및 충격 감지**: 음주·약물 운전 자체는 영상만으로 판별할 수 없어 다른 차량 또는 촬영 차량의 반복 **사행 주행(참고)** 후보로 표시하며, 급격한 큰 소리+화면 충격은 **충격 의심** 후보로 함께 탐지합니다. (무면허 운전은 영상 판별 불가)
- **다중 레인·겹침 후보 유지**: 같은 시점에 여러 차량이나 복수 법규 위반 의심이 겹쳐도 각 후보를 합치지 않고 타임라인(최대 3개 시각 레인 + 클릭 메뉴)과 **검토할 구간** 패널에 개별 유지합니다. 유형별 필터, 이전/다음 후보 이동, 명시적 **A–B로 설정**, **상세 검토**(워크벤치 AI 영역 자동 입력)를 지원합니다.

### 전문 분석 워크벤치 (`Ctrl+F`) 및 개인정보 비식별
- **6개 분석 탭**:
  1. **위반 보조**: 12대 중과실 프리셋 10종 + **깜빡이·제동등** 점멸 주기 분석 + AI 자동 ROI/기준선 입력
  2. **속도·거리 계측**: 도로 4점 호모그래피 항공뷰 보정 및 점선·규격 기반 주행 속도·거리 참고 계측
  3. **음향 분석**: 급격한 큰 소리(경적·충돌 의심) 및 주파수 기반 이벤트 검토
  4. **무결성 점검**: 블랙박스 OSD/연속성·프레임 이상 및 AI 합성·위변조 참고 지표 점검
  5. **가림 처리**: YuNet 얼굴 자동 탐지 블러 및 지정 영역 번호판/인물 모자이크 MP4 반출 (**얼굴 블러** 단축 버튼 포함)
  6. **참고자료 PDF**: 타임라인 후보·주요 프레임·계측 요약이 포함된 참고자료 PDF(오프라인 `Pretendard GOV` 폰트 임베드) 생성

### 에디터형 멀티트랙 타임라인 및 탐색 패널
- **6개 동기화 트랙**: `마커`(북마크·큰 소리) · `AI 의심` · `속도`(블랙박스 OSD/차선 추정 km/h) · `번호판` · `영상`(썸네일 스트립) · `소리`(음량 파형·충돌 피크)
- **좌측 3탭 탐색 패널**: **큰 소리**(`N`/`Shift+N`, 1초 전 프리롤 점프) · **북마크**(`T`/`Ctrl+B`, `Alt+←`/`→`) · **검토할 구간**
- **확대·맞춤**: 타임라인 마그네틱 확대/축소(`Ctrl+휠`, `+`/`-`) 및 전체 보기(`Z`)

### 다채널 동시 보기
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

### 내장 AI 모델 및 학습 데이터셋

모든 AI 추론은 외부 통신 없이 오프라인 ONNX Runtime(DirectML / CPU)으로 실행되며, 앱과 설치 파일에는 **원본 학습 데이터셋(영상·이미지·라벨)이 포함되지 않고 학습된 추론용 `.onnx` 모델 파일 11개(10종)만 내장**됩니다.

> **AI Hub 데이터셋 고지:** **본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.**

| 구분 | 모델 파일 | 기반 구조 | 역할 | 학습·검증 데이터셋 | 라이선스 |
|---|---|---|---|---|---|
| 공개 모델 | `yolo-v9-t-512-license-plates-end2end.onnx` | YOLOv9t (open-image-models 0.6.0) | 차량·이륜차 번호판 탐지 | 공개 번호판 데이터셋 배포 가중치 | MIT |
| 공개 모델 | `realesr_general_x4v3.onnx` | Real-ESRGAN Compact x4v3 | 번호판 4배 초해상도 보정 | DF2K / OST 배포 가중치 | BSD-3-Clause |
| 공개 모델 | `korean_ppocrv5_mobile_rec.onnx` + `korean_ppocrv5_dict.txt` | PaddleOCR PP-OCRv5 Mobile | 한국어 번호판·OSD 문자 인식(OCR) | 한국어 문자 인식 데이터셋 배포 가중치 | Apache-2.0 |
| 공개 모델 | `yolox_nano.onnx` | Megvii YOLOX-Nano 0.1.1rc0 | 일반 보행자·차량 객체 감지(폴백) | MS COCO 2017 배포 가중치 | Apache-2.0 |
| 공개 모델 | `face_detection_yunet_2023mar.onnx` | OpenCV Zoo YuNet 2023mar | 개인정보 비식별용 얼굴 탐지 | WIDER FACE 배포 가중치 | MIT |
| 한국 도로 모델 | `ftv_kr_road.onnx` | YOLOX-Tiny (`v3`, 960×960) | 신호등 상태(적/황/녹/좌회전)·차량·보행자·속도표지 | AI Hub **188**(신호등-도로표지판 인지 영상 수도권) 학습 · **187**(비수도권) 검증 | Apache-2.0 / GPL-3.0 |
| 한국 도로 모델 | `ftv_kr_road_scene.onnx` | 경량 8채널 세그멘테이션 CNN (`v6`, MobileNetV3 U-Net·2-교사 증류, 512×288) | 차선 색상(백/황/청)·실선/점선·정지선·횡단보도 영역 | AI Hub **196·197**(차선·횡단보도·정지선 인지 영상 주·야간) | GPL-3.0 |
| 한국 도로 모델 (경량) | `ftv_kr_road_scene_int8.onnx` | 위 v6 모델의 INT8 양자화본 (CPU 8코어 이하·CPU 전용 모드에서 자동 사용, 약 40% 빠름) | 동일 | AI Hub **196·197** | GPL-3.0 |
| 한국 도로 모델 | `ftv_kr_road_debris.onnx` | YOLOX-Tiny (`v3`, 640×640) | 도로 위 정적 장애물·낙하물 감지 | AI Hub **178·179**(이상물체/도로 위 장애물 인지 영상) | Apache-2.0 / GPL-3.0 |
| 한국 도로 모델 | `ftv_kr_road_landmark.onnx` | YOLOX-Tiny (`v3`, 640×640) | 어린이보호구역·속도제한·진로변경제한선·유턴 노면표시 | AI Hub **654**(도로 로드마크 인식 주행 영상) | Apache-2.0 / GPL-3.0 |
| 한국 도로 모델 | `ftv_kr_cargo_hazard.onnx` | YOLOX-Tiny (`v3`, 640×640) | 화물 적재불량·과적 차량 감지 | AI Hub **530**(과적차량 도로 위험 데이터) | Apache-2.0 / GPL-3.0 |

- 한국 도로 모델 5종은 정성·리콜 확인 시 AI Hub **71944**(교통법규 위반 상황 업사이클링) 검증 이미지를 함께 활용해 평가했으며, 필요 시 `FTV_KR_*` 환경변수 또는 `%LOCALAPPDATA%\FreedomToVideo\Models\` 경로로 사용자 모델을 우선 적용할 수 있습니다.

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
- **64비트(x64) Windows 11** 또는 .NET 10 지원 목록에 있는 64비트 Windows 10 LTSC/Enterprise 에디션. [Microsoft 지원 OS 목록](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
- 설치 프로그램의 최소 빌드는 1607(Build 14393)이며 64비트 OS 전용입니다. 1803과 20H2에서 수정된 .NET 10 배포본의 실기 검증이 남아 있습니다. 1903 미만에서는 AI 기능이
  GPU/NPU 가속 없이 CPU로 동작합니다. 자세한 내용과 탐색 진단: [docs/WINDOWS10.md](docs/WINDOWS10.md)
- .NET 10 런타임 (앱에 포함, 별도 설치 불필요)
- VC++ 2015-2022 재배포 패키지 x64 (없거나 오래됐으면 설치 파일이 자동 설치)
- 빌드 PC는 `global.json`에 고정된 .NET SDK 10.0.402와 Inno Setup 6이 필요합니다. Inno Setup은 설치 파일 생성에 사용합니다.

### 의존성 파일 받기 (저장소를 처음 받은 뒤 1회)

이 저장소에는 **소스코드, 빌드 스크립트, 공개 테스트 자료**가 들어 있습니다. FFmpeg, LibVLC, MediaInfo DLL과 AI 모델(ONNX),
VC++ 재배포 패키지 같은 외부 바이너리는 용량과 라이선스 문제로 Git에 넣지 않고,
아래 스크립트가 각 원 배포처에서 직접 받아 `third_party/`에 넣습니다.

```powershell
git clone <저장소 주소>
cd <저장소 폴더>

# 빌드·실행에 필요한 DLL/모델/설치 구성요소 받기 (약 340MB)
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1

# (선택) 인터넷이 없는 PC에서 빌드할 때 필요한 NuGet 패키지까지 받기 (추가 약 570MB)
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1 -IncludeNuGet

# 이미 받아 둔 파일만 검사 (다운로드 없음)
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1 -VerifyOnly
```

| 받는 파일 | 위치 | 배포처 | 라이선스 |
|---|---|---|---|
| FFmpeg n9.0.2 (x64) GPL shared | `third_party/native/x64/ffmpeg` | BtbN FFmpeg-Builds (GitHub, 날짜 고정 빌드) | GPL-3.0 |
| LibVLC 3.0.24 + 경량 플러그인 | `third_party/native/x64/libvlc` | nuget.org `VideoLAN.LibVLC.Windows` | LGPL-2.1 |
| MediaInfoLib 26.10 | `third_party/native/x64/mediainfo` | nuget.org `MediaInfo.Core.Native` | BSD-2-Clause |
| AI 모델 11개 파일 (공개 6개 + 한국 교통위반 내장 5개) | `third_party/native/models` | GitHub / Hugging Face 원 저자 배포본 · 본 저장소 릴리스(`models-v6`) | MIT / Apache-2.0 / BSD-3 / GPL-3.0 |
| VC++ 재배포 패키지 (x64) | `third_party/installer` | Microsoft (aka.ms) | Microsoft 재배포 라이선스 |
| NuGet 패키지 42개 (`-IncludeNuGet`, .NET 10 대상·x64 런타임 팩 포함) | `third_party/nuget` | nuget.org | 각 패키지 라이선스 |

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
# 전체 릴리스 (64비트 x64 앱 + SBOM + PDF + 오프라인 설치 파일)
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
├─ sbom/sbom.json                CycloneDX 1.5 JSON
├─ sbom/sbom.xml                 CycloneDX 1.5 XML
├─ sbom/SBOM_Report_영상에자유를.pdf
├─ installer/FreedomToVideo_Setup.exe
├─ installer/FreedomToVideo_Test_x64.exe
└─ SHA256SUMS.txt
```

### 오프라인 설치 파일 (64비트 x64)
`FreedomToVideo_Setup.exe` 하나로:
- **64비트 Windows** → x64 앱 + x64 FFmpeg/LibVLC/MediaInfo
- VC++ (x64) 및 Self-contained .NET 10 오프라인 런타임 내장 (필요 시 VC++ 자동 설치)
- 설치 중 외부 다운로드 없음
- 설치 경로: `C:\Program Files\FreedomToVideo` (영문 고정)
  - 기존 한글 경로 설치본이 있으면 새 영문 경로로 설치됩니다.
- **Windows 기본 앱 연결**: 설치 시 `.mp4`, `.mkv`, `.avi`, `.mov`, `.wmv`,
  `.webm`, `.ts`, `.h264`, `.hevc`, `.tat`, `.jdr`, `.dav`, `.sdv`, `.drv`,
  `.sec`, `.bvf` 등을 **Open with / Default Apps**에 등록합니다.
  - Windows 10/11은 기본 앱을 자동으로 독점 지정하지 않으므로,
    **설정 → 앱 → 기본 앱**에서 `Freedom to Video`를 선택하면 됩니다.
  - 등록은 설치 마법사의 `파일 연결` 작업을 체크한 경우에만 적용됩니다.

> 설치 파일(`FreedomToVideo_Setup.exe` 및 `FreedomToVideo_Test_x64.exe`)은 **약 200MB**(209,693,000바이트)이며, 64비트 Self-contained .NET 10 앱과 경량 LibVLC 플러그인, x64 FFmpeg·MediaInfo, 오프라인 AI 모델 11개(FP16 가중치 패킹을 적용한 한국 도로 모델 포함), VC++ x64 오프라인 설치 파일을 모두 포함합니다.

---

## 4. 키보드 단축키

| 기능 | 단축키 |
|---|---|
| 열기 / 가장 최근 영상 열기 | `Ctrl+O` / `Ctrl+Shift+O` |
| 재생·일시정지 / 정지 | `Space` 또는 `K` / `S` |
| 느리게 / 빠르게 / 1배속 초기화 | `J` / `L` / `Ctrl+0` |
| 음소거 / 음량 ±5% | `M` / `↑`·`↓` |
| 이전/다음 프레임 | `,` 또는 `E` / `.` 또는 `F` |
| 이전/다음 키프레임 | `Shift+←` / `Shift+→` |
| ±1~5초 / 기본 단위 이동 | `1`~`5` · `Shift+1`~`5` 또는 `Alt+1`~`5` / `←`·`→` |
| 10초 이동 / 처음·끝 / 폴더 이전·다음 영상 | `PageUp`·`PageDown` / `Home`·`End` / `Alt+PageUp`·`Alt+PageDown` |
| 시간·프레임 직접 이동 | `Ctrl+G` |
| 북마크 추가 / 이전·다음 북마크 | `T` 또는 `Ctrl+B` / `Alt+←`·`Alt+→` |
| 다음/이전 큰 소리 지점 | `N` / `Shift+N` |
| 타임라인 확대·축소 / 전체 보기 | `Ctrl+휠` 또는 `+`·`-` / `Z` |
| 타임라인 휠 이동 / 화면 줌 초기화 | 타임라인 위에서 마우스 휠 / `0` |
| A–B 지점 설정 / A–B 반복 / 타임라인 드래그 | `A` 또는 `[` · `B` 또는 `]` / `R` 또는 `\` / `Shift+드래그` |
| 프레임 캡처 저장 / 클립보드 복사 / 구간 저장 | `C` 또는 `Ctrl+S` / `Ctrl+C` / `Ctrl+Shift+S` |
| 번호판 AI 읽기 / 전문 분석 워크벤치 | `Ctrl+L` / `Ctrl+F` |
| 영상 보정 팝업 / 90° 회전 / 회전·반전 초기화 | `Ctrl+K` / `Ctrl+R` / `Ctrl+Shift+R` |
| 좌우 반전 / 상하 반전 | `H` / `V` |
| 채널 선택 / 채널 순환 | `Ctrl+1`~`Ctrl+4` / `Ctrl+←`·`Ctrl+→` |
| 메타데이터 창 / 엔진 전환(전문가 모드) | `Ctrl+M` / `Ctrl+E` |
| 전체 화면 / 라이트·다크 모드 | `F11` (`Esc` 종료) / `Ctrl+D` |
| 단축키 도움말 | `F1` |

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
    AI/                             번호판 탐지/OCR/초해상도, 얼굴(YuNet), 한국 도로 5종 모델 로더, NPU/DirectML 가속
    Assets/Fonts/                   Pretendard GOV OTF (오프라인 임베드)
    Controls/                       TimelineTracksControl(멀티트랙), ZoomPanVideoContainer(줌/팬)
    Engines/                        IMediaPlayerEngine, Flyleaf/VLC 엔진, 라우터
    Forensics/                      12대 중과실 자동 스캔/보조, 호모그래피 속도 계측, 음향·위변조 점검, 비식별화, PDF 반출
    Media/                          NAL 카빙, FFmpeg/FFprobe, 해시, 썸네일, 큰 소리 분석, 손상 복구
    Models/                         메타데이터, 색상 보정, 캡처, 북마크·마커 모델
    Resources/                      Strings.ko-KR.xaml, Strings.en-US.xaml
    Services/                       언어/설정/토스트/PDF/진단 신고/네이티브 부트스트랩/학술 근거
    Themes/                         KrdsTheme.xaml, KrdsDarkColors.xaml, KrdsIcons.xaml
    ViewModels/                     MainViewModel(AutoViolation 포함), ChannelView, MetadataViewModel
    Views/                          MainWindow, TimelineAnalysisPromptWindow, ForensicWorkbenchWindow,
                                    PlateInspectorWindow, RedactionExportWindow, AutomaticPersonRedactionWindow,
                                    DiagnosticReportWindow, MetadataWindow, RepairVideoWindow, AboutWindow 등
    licenses/                       오픈소스 라이선스 및 THIRD-PARTY-NOTICES.md
  FreedomToVideo.SbomTool/          CycloneDX 1.5 JSON/XML + PDF 생성기
build/
  Build-Release.ps1                 원클릭 릴리스
  Get-Dependencies.ps1              외부 DLL/모델/NuGet 다운로드 + SHA-256 검증 (클론 후 1회)
  dependencies.lock.json            의존성 파일 해시 목록
  Prepare-Native.ps1                네이티브 페이로드 다운로드·정리 (Get-Dependencies가 호출)
  Installer.iss                     Inno Setup 6 64비트(x64) 설치 스크립트
  Test-ForensicSuite.ps1            포렌식·12대 중과실 회귀 테스트
  Test-KoreanPlates.ps1             한국 번호판 인식 벤치마크
  Test-SeekAutomation.ps1           UI Automation 기반 탐색/A-B 회귀 테스트
  Test-DashcamProfile.ps1           블랙박스 프로파일링 테스트
  native-dependencies.json          네이티브 SBOM 구성요소
  NuGet.Offline.config              오프라인 NuGet 소스
tests/                              autoscan(실앱 스냅샷/UI 감사/회귀), forensics, korean_plates, profiling
third_party/                        (Git 제외 — Get-Dependencies.ps1로 받음, 로컬 한국 도로 모델 포함)
  native/x64/                       FFmpeg, LibVLC, MediaInfo
  native/models/                    AI 모델 11개 (ONNX + 사전)
  installer/                        VC++ x64 재배포 설치 파일
  nuget/                            오프라인 NuGet 패키지 (-IncludeNuGet)
artifacts/                          빌드 산출물
.tools/                             (선택) 오프라인 Inno Setup 6 / CycloneDX CLI
docs/                               아키텍처, 가이드 이미지(readme-images/), 인터페이스 및 Windows 호환성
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
  ├─ Stage 1: 사전 타임라인 AI 분석 선택 (예상 시간 안내)
  │    └─ 12대 중과실 11개 항목(직접 10종 + 사행 주행 참고) · 충격 · 음량 스캔
  │
  ├─ Stage 2 Router
  │    ├─ Engine A (Flyleaf/FFmpeg, GPU 디코딩)
  │    └─ Engine B (LibVLC, 손상 복구) ← 실패 시 자동 폴백 / 호환 전환
  │
  ├─ Main Workspace
  │    ├─ ChannelGrid + ZoomPanVideoContainer (다채널 + 1.0x~15.0x 줌/팬)
  │    ├─ TimelineTracksControl (마커 · AI 의심 다중 레인 · 속도 · 번호판 · 썸네일 · 소리)
  │    └─ Navigator (큰 소리 · 북마크 · 검토할 구간) + 번호판/영상보정 패널
  │
  └─ Forensic Workbench (Ctrl+F) & Export
       ├─ 12대 중과실 보조 · 4점 호모그래피 · 음향 · 위변조 참고 · 얼굴/번호판 모자이크 MP4
       └─ SBOM PDF + 메타데이터 PDF + 참고자료 PDF (오프라인 폰트)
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
- 오류 안내 또는 **도움말 → 진단 및 오류 신고**에서 수신자, 이용 목적, 포함 항목, 보관 안내를 확인할 수 있습니다. 진단 정보에는 앱·Windows 버전, 오류 시각, 예외 코드와 관련 메서드가 포함됩니다. 영상, 파일 경로, 원본 로그는 제외합니다.
- 고지 내용을 확인하면 **메일 초안 열기**를 사용할 수 있습니다. 발신 이메일 주소는 발송 시 수신자에게 전달됩니다. 내용 확인과 발송은 메일 앱에서 진행합니다. 메일 앱을 열 수 없으면 **진단 정보 복사**를 사용할 수 있습니다. 신고를 건너뛰어도 앱 기능을 계속 이용할 수 있습니다.
- 개발자는 수신한 오류 신고 메일과 진단 정보를 오류 처리 완료 후 최대 30일 보관한 뒤 삭제합니다. 앱은 최근 진단 기록 1건을 사용자 PC의 로그 폴더에 보관하고 새 진단으로 덮어씁니다.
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
- `v1.2.3` 형식의 버전 태그를 푸시하면 같은 테스트를 통과한 뒤 64비트(x64) 정식 EXE, x64 테스트 EXE, x64 SBOM과 SHA-256 체크섬을 GitHub Releases 초안에 첨부합니다. 초안을 게시하면 README의 다운로드 링크에서 받을 수 있습니다.

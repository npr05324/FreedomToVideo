# 제3자 오픈소스 및 구성요소 고지 (Third-Party Notices)

본 소프트웨어 **영상에 자유를 - 교통 관련 영상을 위한 영상 시청툴 (Freedom to Video)**
은 **GNU General Public License v3.0 (GPL-3.0-only)**으로 배포됩니다.
전체 라이선스 전문은 같은 폴더의 `GPL-3.0.txt`에서 확인할 수 있습니다.

## 1. 번들·연동 구성요소 목록

| 구성요소 | 버전 | 라이선스 | 원저작권자 / 출처 | 용도 |
|---|---|---|---|---|
| FFmpeg (GPL shared build) | n9.0.2 (x64) | GPL-3.0-or-later | FFmpeg developers (https://ffmpeg.org) | 정밀 디코딩, 리먹싱, NAL 카빙, 키프레임 인덱싱 |
| FlyleafLib | 3.11.13 | LGPL-3.0-or-later | SuRGeoNix (https://github.com/SuRGeoNix/Flyleaf) | Engine A (정밀 프레임 엔진) |
| Flyleaf.FFmpeg.ABI | 9.0.0 | MIT | SuRGeoNix | FFmpeg P/Invoke 바인딩 |
| LibVLCSharp / LibVLCSharp.WPF | 3.10.2 | LGPL-2.1-or-later | VideoLAN (https://code.videolan.org/videolan/LibVLCSharp) | Engine B (.NET VLC 바인딩) |
| LibVLC (VideoLAN.LibVLC.Windows) | 3.0.24 | LGPL-2.1-or-later (플러그인 일부 GPL) | VideoLAN | Engine B 코어 및 오프라인 플러그인 |
| MediaInfo.Wrapper.Core | 26.10.0 | BSD-2-Clause | Yaroslav Tatarenko (https://github.com/yartat/MP-MediaInfo) | 미디어 메타데이터 래퍼 |
| MediaInfoLib (MediaInfo.Core.Native) | 26.10.0 | BSD-2-Clause | MediaArea.net SARL (https://mediaarea.net/MediaInfo) | 네이티브 MediaInfo 분석 라이브러리 |
| OpenSSL (`libcrypto-4`) | 4.0.3 | Apache-2.0 | OpenSSL Software Foundation | MediaInfoLib 동봉 암호 라이브러리 |
| Brotli | 1.1.0 | MIT | Google Inc. / Brotli Authors | `libcrypto-4` 압축 종속 라이브러리 |
| MaterialDesignThemes / Colors | 5.4.0 | MIT | James Willock / Mulholland Software Ltd | UI 테마 및 컴포넌트 |
| Vortice.Windows / SharpGen.Runtime | 3.8.3 / 2.4.2-beta | MIT | Amer Koleci / Alexandre Mutel | Direct3D11 / DirectComposition interop |
| Microsoft.Xaml.Behaviors.Wpf | 1.1.142 | MIT | Microsoft Corporation | WPF XAML 동작 유틸리티 |
| PDFsharp | 6.2.4 | MIT | empira Software GmbH | 메타데이터·참고자료·SBOM PDF 생성 |
| Microsoft .NET 10 Runtime (Self-Contained) | 10.0.13 | MIT | Microsoft Corporation / .NET Foundation | 오프라인 .NET 실행 환경 |
| ONNX Runtime DirectML | 1.20.1 | MIT | Microsoft Corporation (세부 고지: `ONNXRUNTIME-THIRD-PARTY-NOTICES.txt`) | 오프라인 GPU/NPU/CPU AI 추론 엔진 |
| open-image-models (YOLOv9t-LP) | 0.6.0 | MIT | ankandrew (https://github.com/ankandrew/open-image-models) | 경량 번호판 객체 감지 모델 (공개 번호판 데이터셋 가중치) |
| Real-ESRGAN Compact (`realesr-general-x4v3`) | x4v3 | BSD-3-Clause | Xintao Wang / Tencent ARC (https://github.com/xinntao/Real-ESRGAN) | 번호판 AI 4x 초해상도 보정 모델 (DF2K/OST 배포 가중치) |
| PaddleOCR (`korean_PP-OCRv5_mobile_rec`) | PP-OCRv5 | Apache-2.0 | PaddlePaddle Authors / monkt (https://github.com/PaddlePaddle/PaddleOCR) | 오프라인 한국어 번호판·OSD OCR 모델 (한국어 문자 데이터셋 가중치) |
| YOLOX-Nano | 0.1.1rc0 | Apache-2.0 | Megvii Inc. (https://github.com/Megvii-BaseDetection/YOLOX) | 오프라인 보행자·차량 도로 객체 감지 모델 (MS COCO 2017 가중치) |
| YuNet (`face_detection_yunet_2023mar`) | 2023mar | MIT | OpenCV Zoo / Shiqi Yu (https://github.com/opencv/opencv_zoo) | 비식별화 전용 초경량 얼굴 감지 모델 (WIDER FACE 가중치) |
| 한국 도로 신호·객체 모델 (`ftv_kr_road.onnx`) | v3 (960) | Apache-2.0 / GPL-3.0 | YOLOX 기반(Megvii) · 학습 데이터셋: 한국지능정보사회진흥원 AI Hub 188 (검증 187) | 신호등·차량·보행자·속도표지 감지 |
| 한국 도로 차선·횡단보도 모델 (`ftv_kr_road_scene.onnx`) | v6 (512x288, MobileNetV3) | GPL-3.0 | 자체 경량 CNN (MobileNetV3 U-Net, ResNet-50·ConvNeXt-T 교사 증류) · 학습 데이터셋: 한국지능정보사회진흥원 AI Hub 196·197 | 차선 색상·실선/점선·정지선·횡단보도 분할 |
| 도로 장애물·낙하물 모델 (`ftv_kr_road_debris.onnx`) | v3 (640) | Apache-2.0 / GPL-3.0 | YOLOX 기반(Megvii) · 학습 데이터셋: 한국지능정보사회진흥원 AI Hub 178·179 | 도로 위 정적 장애물·낙하물 감지 |
| 도로 로드마크·보호구역 모델 (`ftv_kr_road_landmark.onnx`) | v3 (640) | Apache-2.0 / GPL-3.0 | YOLOX 기반(Megvii) · 학습 데이터셋: 한국지능정보사회진흥원 AI Hub 654 | 어린이보호구역·속도제한·진로변경제한선·유턴 노면표시 감지 |
| 화물 적재불량·과적 모델 (`ftv_kr_cargo_hazard.onnx`) | v3 (640) | Apache-2.0 / GPL-3.0 | YOLOX 기반(Megvii) · 학습 데이터셋: 한국지능정보사회진흥원 AI Hub 530 | 적재불량·과적 화물차 감지 |
| Pretendard GOV | 1.3.9 | SIL Open Font License 1.1 | Kil Hyung-jin / Orioncactus (https://github.com/orioncactus/pretendard) | KRDS 공식 UI 서체 (단독 OFL-1.1 적용) |
| Microsoft Visual C++ Redistributable | 14.44 | Microsoft Visual C++ Redistributable License | Microsoft Corporation | 설치 시 별도 실행되는 독점 C/C++ 런타임 (Aggregate) |

## 2. 라이선스 호환성 및 독립 라이선스 경계

- **FFmpeg / Flyleaf / LibVLC**: FFmpeg은 GPL-3.0-or-later(`--enable-nonfree` 미포함), FlyleafLib은 LGPL-3.0-or-later, LibVLC는 LGPL-2.1-or-later 동적 링크(DLL)로 제공되며 본 프로그램 전체는 GPL-3.0-only로 배포됩니다.
- **DirectML 하드웨어 가속 (OS 시스템 라이브러리)**: 본 프로그램은 독점 `DirectML.dll`을 번들·재배포하지 않으며, Windows 10(Build 18362+) 및 Windows 11 운영체제에 기본 내장된 `System32\DirectML.dll`을 GPL-3.0 제1조 System Library 예외 범위 내에서 동적 호출합니다. 미지원 환경에서는 내장 CPU 추론으로 자동 전환됩니다.
- **Pretendard GOV (SIL OFL-1.1)**: 내장 OTF 서체는 GPL-3.0이 아닌 **SIL Open Font License 1.1** 단독 조건(`PretendardGOV-LICENSE.txt`)으로 배포되며, 예약 폰트명(`Pretendard GOV`)이 그대로 유지됩니다.
- **Microsoft VC++ 재배포 패키지**: 설치 파일에 포함된 `VC_redist.x64.exe`는 본 프로그램과 독립된 별도 실행 패키지로 묶인 집합물(GPL-3.0 제5조 Aggregate)이며 Microsoft 독점 사용권이 적용됩니다.
- **Apache-2.0 / MIT / BSD 계열**: OpenSSL 4.0.3, PaddleOCR, YOLOX-Nano(Apache-2.0), ONNX Runtime(MIT — 세부 제3자 고지는 `ONNXRUNTIME-THIRD-PARTY-NOTICES.txt` 참조), MediaInfoLib(BSD-2-Clause), Real-ESRGAN(BSD-3-Clause — 원저작권 고지·무보증·홍보 금지 조항 유지) 모두 GPL-3.0과 호환됩니다.

- **AI Hub 데이터셋 학습 모델 5종 (내장 `.onnx` 가중치)**:
  > **본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.**
  - 앱과 설치 파일에는 원본 학습 데이터셋(영상·이미지·라벨)이 일절 포함되지 않으며, 학습된 추론용 `.onnx` 모델 가중치(`ftv_kr_road.onnx`, `ftv_kr_road_scene.onnx`, `ftv_kr_road_debris.onnx`, `ftv_kr_road_landmark.onnx`, `ftv_kr_cargo_hazard.onnx`)만 포함됩니다.
  - 사용 데이터셋: AI Hub **188**(신호등-도로표지판 인지 영상 수도권 학습, **187** 비수도권 벤치마크 검증), **196·197**(차선·횡단보도·정지선 인지 영상 주·야간), **178·179**(이상물체/도로 위 장애물 인지 영상 수도권·비수도권), **654**(도로 로드마크 인식 주행 영상), **530**(과적차량 도로 위험 데이터), **71944**(교통법규 위반 상황 업사이클링 — 정성·리콜 검증 전용).

## 3. 소스코드 공개, 특허(SEP) 및 상표 안내

- **소스코드 제공 (GPL-3.0 제6조)**: GPL-3.0 **제6조**(Conveying Non-Source Forms)에 따라 본 프로그램의 전체 소스코드, 빌드 스크립트(`Build-Release.ps1`), 설치 스크립트(`Installer.iss`), `FreedomToVideo.SbomTool` 및 프로젝트 설정 파일을 함께 제공합니다.
- **번들 바이너리의 대응 소스 (Corresponding Source)**: 아래 바이너리는 수정 없이 그대로 포함되었으며, 해당 버전의 소스코드는 다음 위치에서 받을 수 있습니다. 요청하시면 배포일로부터 3년간 같은 소스를 직접 제공해 드립니다 (문의처는 4절 참조).
  - FFmpeg x64 `n9.0.2-39-g7adfbe40dc-20261031` (BtbN FFmpeg-Builds `autobuild-2026-10-31-12-59`, GPL shared): https://github.com/FFmpeg/FFmpeg/tree/7adfbe40dc , 빌드 스크립트 https://github.com/BtbN/FFmpeg-Builds
  - LibVLC 3.0.24 (LGPL-2.1-or-later): https://download.videolan.org/pub/videolan/vlc/3.0.24/ (vlc-3.0.24.tar.xz)
- **비디오 코덱 표준필수특허(SEP) 안내**: FFmpeg 및 LibVLC에는 H.264/AVC, H.265/HEVC, AAC 등의 코덱 구현이 포함되어 있습니다. 상업적 대규모 재배포 시 해당 지역 특허 풀의 별도 라이선스 여부를 확인하시기 바랍니다.
- **제3자 상표 및 명칭 면책**: 코드·UI·문서에 언급된 제3자 제품·규격·서비스명(SynthID, Google Veo, OpenAI Sora, Runway, Adobe, C2PA 등)은 각 권리자의 상표이며, 본 프로그램에서는 메타데이터 문자열 식별 및 기술적 한계(예: Google SynthID는 비공개 키 기반 서비스로 오프라인 복호화 불가) 안내를 위한 지명적 설명 목적으로만 사용되었습니다.

## 4. 저작권

Copyright (c) 2026 김현우 (개인 프로젝트, 소속 기관과 무관)
문의: npr05324@police.go.kr

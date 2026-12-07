# third_party (외부 바이너리 — Git에 포함하지 않음)

이 폴더의 DLL, EXE, ONNX 모델, NuGet 패키지는 **저장소에 들어 있지 않습니다**.
저장소를 받은 뒤 한 번 아래 스크립트를 실행하면 각 원 배포처에서 받아 채워집니다.

```powershell
# 빌드·실행에 필요한 파일
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1

# 인터넷 없는 PC에서 빌드할 때 필요한 NuGet 패키지까지
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1 -IncludeNuGet

# 받아 둔 파일 검사만
powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1 -VerifyOnly
```

받은 파일은 `build/dependencies.lock.json`의 SHA-256 값과 대조됩니다.

```
third_party/
├─ native/
│  ├─ x64/
│  │  ├─ ffmpeg/      FFmpeg n9.0.2 GPL shared (ffmpeg.exe, ffprobe.exe, av*.dll)
│  │  ├─ libvlc/      LibVLC 3.0.24 x64 + 재생용 플러그인
│  │  └─ mediainfo/   MediaInfoLib 26.10 x64 (libmediainfo.dll + deps)
│  ├─ x86/
│  │  ├─ ffmpeg/      FFmpeg n6.0 GPL shared (x86 리먹싱/ffprobe용)
│  │  ├─ libvlc/      LibVLC 3.0.24 x86 + 재생용 플러그인
│  │  └─ mediainfo/   MediaInfoLib 26.10 x86
│  └─ models/         AI 모델 (번호판, OCR, 초해상도, 도로 객체, 얼굴)
├─ installer/         VC_redist.x64/x86 (설치 파일에 내장)
└─ nuget/             오프라인 NuGet 패키지 (-IncludeNuGet일 때만)
```

## 왜 x86 FFmpeg가 6.0인가?

FlyleafLib 3.11.13은 FFmpeg 9 ABI(`avcodec-63`)를 요구합니다. 공개된 Windows
32비트 FFmpeg 9 shared 빌드가 없어, x86에서는 정밀 엔진을 끄고 VLC 엔진으로
재생합니다. x86 FFmpeg 6은 리먹싱, 카빙, FFprobe에만 씁니다.

## 버전 고정

- x64 FFmpeg는 BtbN의 월말 자동 빌드(`autobuild-2026-10-31-12-59`)로 고정합니다.
  `latest`는 새 FFmpeg 버전으로 바뀌어 ABI가 깨질 수 있기 때문입니다.
- 각 구성요소의 라이선스와 버전은 `build/native-dependencies.json`과
  `src/FreedomToVideo.App/licenses/THIRD-PARTY-NOTICES.md`에 기록되어 있습니다.

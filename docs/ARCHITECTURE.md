# 아키텍처 (Architecture)

## 1. 목표

교통 영상은 다음과 같이 매우 이질적입니다.

- 표준 MP4/MKV/MOV
- 2~4채널이 한 파일에 인터리브된 블랙박스 AVI/MP4/TAT
- 인덱스가 손상된 사고 충격 AVI
- Dahua DHAV, Hikvision raw H.264/HEVC, 확장자만 `.dav`/`.sec`인 CCTV 백업
- 이벤트 전후 수십 초만 담긴 파일, 수 GB의 장시간 파일

본 애플리케이션은 **원본을 절대 수정하지 않고**, 포맷 특성에 따라 세 단계로
처리 경로를 분기합니다.

---

## 2. 처리 파이프라인

```
[Open]
  │
  ▼
ProprietaryFormatProcessor.ProbeAsync
  ├─ 확장자 + 첫 32바이트 Magic Bytes
  ├─ Raw Annex-B / DHAV / TAT / JDR / 표준 컨테이너 판별
  └─ FormatProbeResult
        │
        ├─ 표준 → 바로 Router
        │
        └─ 전용/손상
              ├─ Raw/DHAV: ffmpeg -f <demuxer> -c copy → temp.mp4 (1~2초)
              └─ TAT/JDR/미지원: NalUnitCarver
                    ├─ 00 00 01 / 00 00 00 01 스캔
                    ├─ SPS/PPS/IDR/VCL 보존
                    ├─ SPS 해시별 채널 분리(최대 4)
                    └─ ffmpeg -f h264|hevc -i chN ... -c copy → temp.mp4
  │
  ▼
MediaEngineRouter.OpenAsync
  ├─ Engine A: FFmpegPrecisionEngine (FlyleafLib)
  └─ 실패/손상 → Engine B: VlcCompatibilityEngine (LibVLC)
  │
  ▼
MainViewModel
  ├─ FFprobe 메타데이터 + MediaInfo raw text
  ├─ MD5/SHA-256 (single-pass, async)
  ├─ 키프레임 인덱스(ffprobe packet flags, 백그라운드)
  └─ ChannelGrid
        ├─ Primary engine (선택된 트랙)
        ├─ CreateSecondaryAsync(track 2..N)
        └─ 600ms 동기화 타이머
```

---

## 3. Stage 0: 전용 포맷 처리

### `ProprietaryFormatProcessor`
- `ProbeAsync`: 동기 32바이트 읽기(취소 토큰 확인), Magic/Extension 분류.
- `ProcessAsync`: 임시 캐시 디렉터리에만 출력. 원본은 `FileShare.Read`.
- `RemuxAsync`: `-fflags +genpts+discardcorrupt -err_detect ignore_err -c copy`.
- `ConvertToStandardAsync`: 사용자가 지정한 경로로 표준 MP4 저장.
- `ExportSegmentAsync`: A-B 구간 저장. `-i` 뒤에 `-ss`/`-t`를 두어 정확한 시작점을
  사용하고, 스트림 복사 실패 시 NVENC → QSV → libx264 순으로 재인코딩.
- `ComputeHashesAsync`: MD5/SHA-256 동시 계산.

### `NalUnitCarver`
- 4MB `ArrayPool` 버퍼와 4바이트 경계 캐리를 사용하는 스트리밍 스캐너.
- `MemoryStream`에 현재 NAL을 누적하고 다음 시작 코드에서 확정/기록.
- H.264 NAL type 1/5/6/7/8/9, HEVC 0..9/19..24/32..35/39 보존.
- SPS SHA-256 앞 16자리를 채널 키로 사용해 인터리브 채널을 분리.
- 결과는 `channel_N.h264|hevc`; 상위 단계에서 하나의 MP4로 멀티 트랙 결합.

### 파일 해시
`IncrementalHash`로 MD5/SHA-256을 한 번의 읽기로 계산합니다. 진행률은 1MB 단위,
원본은 `FileAccess.Read/FileShare.Read`로만 열립니다.

---

## 4. Stage 1: 엔진 추상화

`IMediaPlayerEngine`은 UI가 Flyleaf/VLC 타입을 전혀 알지 못하게 합니다.

```csharp
Task<bool> OpenAsync(string path, CancellationToken ct);
void Play/Pause/Stop();
void StepForwardFrame/StepBackwardFrame();
void SeekKeyframe(bool forward);
void SeekRelativeSeconds(int seconds);
void SetPlaybackRate(double rate);      // 0.1x ~ 4.0x
void SelectVideoTrack(int trackId);
void SetColorAdjustments(ColorAdjustments adjustments);
Task<BitmapSource?> GrabFrameAsync();
Task<string> CaptureFrameAsync(string dir, CaptureImageFormat fmt, bool zoomed);
```

추가로 `VideoSurface`, `VideoTracks`, `CurrentFrame`, `IsCurrentFrameKeyframe`,
`HardwareAccelerationInfo`, `SupportsWpfZoom`을 노출합니다.

### Engine A: `FFmpegPrecisionEngine`
- Flyleaf `Engine.Start`는 최초 1회, `EngineConfig.FFmpegPath`에 번들 FFmpeg 9 지정.
- `Config.Video.VideoAcceleration = true` → D3D11VA/DXVA2 디코딩 + D3D11 렌더러.
- 시간 단위: Flyleaf `CurTime`/`Duration`은 100ns tick이므로 `/10_000`하여 ms로 변환.
- 프레임 이동은 `SeekAccurate` 기반(디스패처 비차단)으로 4K에서도 UI가 멈추지 않습니다.
- 확대/이동은 자식 HWND 표면 특성상 WPF 변환이 불가능하므로 Flyleaf
  `VideoConfig.SetZoomAndCenter`/`ResetViewport`로 GPU 뷰포트를 제어하고,
  캡처는 현재 줌 중심을 기준으로 원본 프레임을 크롭합니다.

### Engine B: `VlcCompatibilityEngine`
- 프로세스 전역 `VlcRuntime`이 LibVLC를 1회 생성하고 백그라운드로 예열합니다.
- 필수 옵션: `--avi-index=2`, `--avcodec-hw=any`, `--no-osd`,
  `--no-plugins-cache`(오프라인 PC의 플러그인 캐시 교착 방지), `--ignore-config`.
- `SetVideoFormatCallbacks` + `SetVideoCallbacks`로 **RV32 프레임을 WriteableBitmap에 직접**
  렌더링합니다. 따라서 WPF `ScaleTransform`/`TranslateTransform`과
  `RenderTargetBitmap`이 실제로 동작합니다.
- 프레임 이동은 `SeekTo(Time ± 1000/FPS)` 후 일시정지.
- 색상은 `VideoAdjustOption` (Brightness/Contrast/Saturation/Hue/Gamma).

### `MediaEngineRouter`
- 후보 순서: 선호 엔진 → 다른 엔진.
- 파일 열기 실패 시 다음 후보로 자동 폴백.
- 수동 전환 시 위치/트랙/배속/재생 상태를 보존하고 새 엔진에 적용.
- `CreateSecondaryAsync`로 채널별 독립 엔진을 생성(모두 동일 파일/트랙).

---

## 5. 다채널 동시 보기

```
MainViewModel.Channels : ObservableCollection<ChannelView>
ChannelView { Track, Engine, Surface, IsActive, Badge }
```

- `MainWindow`의 `ItemsControl` + `UniformGrid`가 `Channels`를 바인딩합니다.
- 각 타일은 `ZoomPanVideoContainer`를 포함하며 `Engine` DP로 해당 엔진과 연결됩니다.
- 타일 수에 따라 열 수: 1→1, 2→2, 3~4→2, 5~9→3, 10+→4.
- `SyncChannels` 타이머(600ms)가 재생 상태/위치를 동기화합니다.
- `ActiveChannel`은 캡처/색상/키프레임의 기준 채널입니다.

---

## 6. 줌/팬

`ZoomPanVideoContainer`:
- `PreviewMouseWheel`로 1.0x~15.0x, 커서 위치를 고정하는 행렬 연산.
- 좌클릭 드래그로 팬, 경계 클램프.
- 우클릭/더블클릭/`1.0x` 버튼으로 초기화.
- WPF 표면(VLC): `ScaleTransform` + `TranslateTransform`.
- 네이티브 표면(Flyleaf): 동일 제스처를 `Engine.SetZoom/PanBy`로 전달.
- 캡처 시 엔진의 `ZoomFactor/Center`를 이용해 원본 해상도에서 크롭하므로
  번호판 확대 캡처가 저해상도가 되지 않습니다.

---

## 7. UI / 테마 / 로컬라이제이션

- MaterialDesignInXAML 5.4 + KRDS 토큰 브리지 `KrdsTheme.xaml`.
- KRDS 표준형 스타일: Government Blue `#256EF4`, Pretendard GOV, 6/8px radius,
  40/44px 조작 영역, WCAG 2.1 AA 지향. 상세 매핑은 `docs/KRDS.md`.
- 색상: KRDS Government Blue `#256EF4`, Gray `#F4F5F6`/`#CDD1D5`, Text `#1E2124`,
  Danger `#DE3412`, Success `#228738`.
- `BundledTheme(BaseTheme=Light)` + MaterialDesign2 기본 스타일 + KRDS 브러시 오버라이드.
- 서체: Pretendard GOV OTF 4종을 앱 리소스로 임베드 (오프라인 동작).
- 언어: `Strings.ko-KR.xaml` / `Strings.en-US.xaml`을 `LanguageManager`가 병합
  딕셔너리에서 교체. 모든 UI 문자열은 `DynamicResource`.
- 토스트: 별도 `ToastWindow`(Topmost, 비활성화)로 Direct3D 비디오 위에도 표시.
- `WindowState=Maximized`, `UniformGrid`, `ScrollViewer` 툴바로 FHD/QHD/UHD 대응.

---

## 8. SBOM / 패키징

```
Build-Release.ps1
  ├─ Prepare-Native.ps1 (오프라인 페이로드 검증)
  ├─ dotnet restore -p:Platform=x64
  ├─ dotnet publish x64 (self-contained win-x64)
  ├─ CycloneDX CLI (로컬 도구) → bom.json
  ├─ SbomTool: NuGet assets + native manifest 병합
  │     ├─ sbom.json (CycloneDX 1.5)
  │     ├─ sbom.xml
  │     └─ SBOM_Report_영상에자유를.pdf (PDFsharp, 오프라인 폰트 임베드)
  └─ ISCC Installer.iss
        ├─ x64 전용 설치 (64비트 Windows)
        ├─ VC_redist.x64 / .NET Desktop Runtime 오프라인 자동 설치
        └─ FreedomToVideo_Setup.exe
```

- `native-dependencies.json`이 FFmpeg/LibVLC/MediaInfo/.NET/VC++/Inno/CycloneDX를
  SBOM에 명시합니다.
- CycloneDX CLI를 사용할 수 없으면 내장 생성기가 동일 규격을 생성합니다.
- 설치 파일은 `ArchitecturesAllowed=x64os`,
  `ArchitecturesInstallIn64BitMode=x64os`로 64비트 Windows 전용 오프라인 설치 파일만 생성합니다.

---

## 9. 오프라인 / 무결성 원칙

1. 런타임 네트워크 호출 없음(이메일 링크 제외).
2. 원본 파일 읽기 전용.
3. 임시 산출물은 `%LOCALAPPDATA%\FreedomToVideo\Cache`.
4. 로그는 기본적으로 설치 폴더의 `logs\freedomtovideo.log`.
   설치 폴더가 쓰기 불가면 `%LOCALAPPDATA%\FreedomToVideo\Logs`로 폴백.
5. 설정은 `%APPDATA%\FreedomToVideo\settings.json`.
6. 해시/메타데이터는 원본을 변경하지 않음.
7. 빌드 오프라인 모드는 모든 외부 다운로드를 금지.

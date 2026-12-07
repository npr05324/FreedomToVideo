# Windows 10 호환성 안내

## 지원 범위

- **Windows 10 1607 (Build 14393) 이상** / Windows 11
- .NET 8 Desktop Runtime의 최소 지원 OS에 맞춰 설치 프로그램의 `MinVersion`을
  `10.0.17134` → `10.0.14393`으로 낮췄습니다.
- 32비트 Windows 10은 x86 빌드로 설치됩니다.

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
